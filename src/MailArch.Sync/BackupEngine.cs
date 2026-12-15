using System.Net.Sockets;
using MailArch.Core;
using MailArch.Core.Storage;
using MailKit;

namespace MailArch.Sync;

/// <summary>
/// Runs a backup of every enabled account, a few at a time, with retries, and records the run.
/// Only one run happens at a time; asking again while one is running returns the same run.
/// </summary>
public sealed class BackupEngine(MailArchive archive, ICredentialSource credentials, Func<AppSettings> settings)
{
    private readonly object _lock = new();
    private Task<BackupRun>? _running;
    private CancellationTokenSource? _cts;

    public PauseGate Pause { get; } = new();
    public RunProgress? Current { get; private set; }
    public bool IsRunning => _running is { IsCompleted: false };

    /// <summary>Delays between attempts when a server is unreachable or the connection drops.</summary>
    public TimeSpan[] RetryDelays { get; set; } = [TimeSpan.FromSeconds(20), TimeSpan.FromMinutes(2), TimeSpan.FromMinutes(10)];

    /// <summary>HTTP client for the forward receiver (tests swap in a fake). Null uses a shared one.</summary>
    public HttpClient? ReceiverHttp { get; init; }

    public event Action<RunProgress>? Started;
    public event Action<BackupRun>? Completed;

    public Task<BackupRun> RunAsync(RunTrigger trigger, IReadOnlyCollection<long>? onlyAccounts = null)
    {
        lock (_lock)
        {
            if (IsRunning) return _running!;
            _cts = new CancellationTokenSource();
            Pause.Resume();
            _running = Task.Run(() => RunCoreAsync(trigger, onlyAccounts, _cts.Token));
            return _running;
        }
    }

    public void Cancel()
    {
        lock (_lock) _cts?.Cancel();
        Pause.Resume();
    }

    private async Task<BackupRun> RunCoreAsync(RunTrigger trigger, IReadOnlyCollection<long>? only, CancellationToken ct)
    {
        var s = settings();
        archive.Level = s.Compression;
        var accounts = archive.GetAccounts().Where(a => a.Enabled && (only == null || only.Contains(a.Id))).ToList();
        var run = new BackupRun { Id = archive.BeginRun(trigger), Started = DateTimeOffset.UtcNow, Trigger = trigger, Status = RunStatus.Running };
        var progress = new RunProgress
        {
            RunId = run.Id, Trigger = trigger, Started = run.Started,
            Accounts = accounts.Select(a => new AccountProgress { AccountId = a.Id, Name = a.Name, Provider = a.Provider, State = AccountState.Queued }).ToList(),
        };
        Current = progress;
        progress.Log($"Run started ({trigger.ToString().ToLowerInvariant()}), {accounts.Count} account{(accounts.Count == 1 ? "" : "s")}");
        Started?.Invoke(progress);

        var options = new SyncOptions { MaxMessageBytes = s.MaxMessageBytes, Pause = Pause };
        using var gate = new SemaphoreSlim(Math.Clamp(s.ParallelAccounts, 1, 8));
        var tasks = accounts.Select((a, i) => Task.Run(async () =>
        {
            await gate.WaitAsync(ct).ConfigureAwait(false);
            try { await SyncAccountAsync(a, progress.Accounts[i], progress, options, run.Id, ct); }
            finally { gate.Release(); }
        }, CancellationToken.None)).ToList();

        try { await Task.WhenAll(tasks); }
        catch (OperationCanceledException) { }

        archive.Checkpoint();
        var ps = progress.Accounts;
        run.Finished = DateTimeOffset.UtcNow;
        run.NewMessages = progress.NewMessages;
        run.UpdatedMessages = ps.Sum(a => a.FlagChanges + a.Linked);
        run.DeletedOnServer = ps.Sum(a => a.DeletedOnServer);
        run.Errors = ps.Count(a => a.State is AccountState.Failed);
        run.BytesDownloaded = progress.BytesDownloaded;
        run.BytesWritten = progress.BytesWritten;
        run.Status = ct.IsCancellationRequested ? RunStatus.Cancelled
            : ps.Count > 0 && ps.All(a => a.State == AccountState.Failed) ? RunStatus.Failed
            : ps.Any(a => a.State is AccountState.Failed or AccountState.Warning) ? RunStatus.Warning
            : RunStatus.Done;
        progress.Log($"Run finished: {run.NewMessages:N0} new, {run.DeletedOnServer:N0} deleted on server, {run.Errors} failed");
        run.Log = string.Join("\n", progress.LogLines());
        archive.SaveRun(run);
        Completed?.Invoke(run);
        return run;
    }

    private async Task SyncAccountAsync(Account a, AccountProgress p, RunProgress run, SyncOptions options, long runId, CancellationToken ct)
    {
        p.Started = DateTimeOffset.UtcNow;
        archive.SaveRunAccount(runId, a.Id, RunStatus.Running, 0, null, p.Started, null);
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                ct.ThrowIfCancellationRequested();
                p.RetryAt = null;
                p.Error = null;
                if (a.Provider.IsLocal())
                    await new Local.LocalSync(archive, options).SyncAsync(a, p, run, ct);
                else if (a.Provider == ProviderKind.ForwardReceiver)
                    await new Receiver.ReceiverSync(archive, options, ReceiverHttp).SyncAsync(a, await credentials.GetAsync(a, ct), p, run, ct);
                else if (a.Provider == ProviderKind.Pop3)
                    await new Pop3Sync(archive, options).SyncAsync(a, await credentials.GetAsync(a, ct), p, run, ct);
                else
                    await new ImapSync(archive, options).SyncAsync(a, await credentials.GetAsync(a, ct), p, run, ct);

                p.State = AccountState.Done;
                p.Detail = "Done";
                a.LastSuccess = DateTimeOffset.UtcNow;
                archive.SaveAccount(a);
                run.Log($"{a.Name}: {p.NewMessages:N0} new, {p.Linked:N0} linked, {p.FlagChanges:N0} flag changes, {p.DeletedOnServer:N0} deleted on server (kept)");
                break;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                p.State = AccountState.Cancelled;
                p.Detail = "Cancelled";
                break;
            }
            catch (Exception e) when (IsTransient(e) && attempt < RetryDelays.Length)
            {
                archive.Checkpoint(); // keep everything downloaded before the failure
                var wait = RetryDelays[attempt];
                p.State = AccountState.Waiting;
                p.RetryAt = DateTimeOffset.UtcNow + wait;
                p.Error = Describe(a, e);
                p.Detail = p.Error;
                run.Log($"{a.Name}: {p.Error} Retrying in {Human(wait)}.");
                try { await Task.Delay(wait, ct); }
                catch (OperationCanceledException) { p.State = AccountState.Cancelled; break; }
            }
            catch (Exception e)
            {
                archive.Checkpoint();
                p.State = AccountState.Failed;
                p.Error = Describe(a, e);
                p.Detail = p.Error;
                run.Log($"{a.Name}: failed. {p.Error}");
                break;
            }
        }
        p.Finished = DateTimeOffset.UtcNow;
        var status = p.State switch
        {
            AccountState.Done => RunStatus.Done,
            AccountState.Cancelled => RunStatus.Cancelled,
            _ => RunStatus.Failed,
        };
        archive.SaveRunAccount(runId, a.Id, status, p.NewMessages, p.Error, null, p.Finished);
    }

    public static bool IsTransient(Exception e) => e switch
    {
        AuthenticationFailedException => false,
        Local.LocalSourceException => false,
        Receiver.ReceiverException => false,
        NotSupportedException => false,
        SocketException => true,
        IOException => true,
        TimeoutException => true,
        ServiceNotConnectedException => true,
        ProtocolException => true,
        MailKit.Net.Imap.ImapCommandException => true,
        HttpRequestException => true,
        _ => e.InnerException != null && IsTransient(e.InnerException),
    };

    private static string Describe(Account a, Exception e)
    {
        if (a.Provider == ProviderKind.ProtonBridge && e is SocketException { SocketErrorCode: SocketError.ConnectionRefused })
            return "Proton Mail Bridge is not running.";
        return e switch
        {
            AuthenticationFailedException => e.Message,
            SocketException se => $"Could not reach {a.Host} ({se.SocketErrorCode}).",
            _ => e.Message,
        };
    }

    private static string Human(TimeSpan t) => t.TotalMinutes >= 1 ? $"{t.TotalMinutes:0} min" : $"{t.TotalSeconds:0} s";
}
