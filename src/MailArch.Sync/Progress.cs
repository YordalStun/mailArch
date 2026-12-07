using MailArch.Core;

namespace MailArch.Sync;

public enum AccountState { Queued, Connecting, Syncing, Waiting, Done, Warning, Failed, Cancelled }

/// <summary>Live state of one account during a run. Mutated by the sync worker, read by the UI.</summary>
public sealed class AccountProgress
{
    public long AccountId { get; init; }
    public string Name { get; init; } = "";
    public ProviderKind Provider { get; init; }
    public volatile AccountState State;
    public string Detail = "";
    public string Folder = "";
    public int FolderIndex;
    public int FolderCount;
    public long Done;
    public long Total;
    public long NewMessages;
    public long Linked;
    public long FlagChanges;
    public long DeletedOnServer;
    public long BytesDownloaded;
    public long BytesWritten;
    public string? Error;
    public DateTimeOffset? Started;
    public DateTimeOffset? Finished;
    public DateTimeOffset? RetryAt;

    /// <summary>0..1 across all folders, weighting each folder equally until totals are known.</summary>
    public double Fraction
    {
        get
        {
            if (State is AccountState.Done or AccountState.Warning) return 1;
            if (FolderCount == 0) return 0;
            var inFolder = Total > 0 ? (double)Done / Total : 0;
            return Math.Clamp((FolderIndex + inFolder) / FolderCount, 0, 1);
        }
    }
}

public sealed class RunProgress
{
    public long RunId { get; init; }
    public RunTrigger Trigger { get; init; }
    public DateTimeOffset Started { get; init; }
    public List<AccountProgress> Accounts { get; init; } = new();
    private readonly List<string> _log = new();

    public long NewMessages => Accounts.Sum(a => Interlocked.Read(ref a.NewMessages));
    public long BytesDownloaded => Accounts.Sum(a => Interlocked.Read(ref a.BytesDownloaded));
    public long BytesWritten => Accounts.Sum(a => Interlocked.Read(ref a.BytesWritten));
    public int Finished => Accounts.Count(a => a.State is AccountState.Done or AccountState.Warning or AccountState.Failed or AccountState.Cancelled);
    public double Fraction => Accounts.Count == 0 ? 1 : Accounts.Average(a => a.Fraction);

    public void Log(string line)
    {
        lock (_log)
        {
            _log.Add($"{DateTime.Now:HH:mm:ss}  {line}");
            if (_log.Count > 2000) _log.RemoveRange(0, 500);
        }
    }

    public string[] LogLines()
    {
        lock (_log) return _log.ToArray();
    }
}

/// <summary>Lets a running backup be paused between messages.</summary>
public sealed class PauseGate
{
    private TaskCompletionSource _tcs = Completed();
    public bool IsPaused => !_tcs.Task.IsCompleted;

    public void Pause()
    {
        lock (this)
            if (_tcs.Task.IsCompleted) _tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    public void Resume()
    {
        lock (this) _tcs.TrySetResult();
    }

    public Task WaitAsync(CancellationToken ct) => _tcs.Task.IsCompleted ? Task.CompletedTask : _tcs.Task.WaitAsync(ct);

    private static TaskCompletionSource Completed()
    {
        var t = new TaskCompletionSource();
        t.SetResult();
        return t;
    }
}

public sealed class SyncOptions
{
    public long MaxMessageBytes { get; init; }
    public int CheckpointEveryMessages { get; init; } = 100;
    public long CheckpointEveryBytes { get; init; } = 32L * 1024 * 1024;
    public PauseGate Pause { get; init; } = new();
}
