using MailArch.Core;

namespace MailArch.Sync;

/// <summary>
/// Wakes every 30 seconds and starts a backup when the schedule says one is due. Polling (rather than
/// one long timer) copes with sleep, hibernation and clock changes.
/// </summary>
public sealed class Scheduler : IDisposable
{
    private readonly BackupEngine _engine;
    private readonly Func<AppSettings> _settings;
    private readonly Func<DateTime?> _lastRunStart;
    private readonly CancellationTokenSource _cts = new();
    private Task? _loop;

    public Scheduler(BackupEngine engine, Func<AppSettings> settings, Func<DateTime?> lastRunStart)
    {
        _engine = engine;
        _settings = settings;
        _lastRunStart = lastRunStart;
    }

    public DateTime? NextRun => _settings().NextRun(_lastRunStart(), DateTime.Now);

    public void Start(bool atStartup)
    {
        _loop = Task.Run(async () =>
        {
            if (atStartup && _settings().RunOnStartup)
            {
                try { await Task.Delay(TimeSpan.FromSeconds(45), _cts.Token); } // let Windows finish starting
                catch (OperationCanceledException) { return; }
                await SafeRun(RunTrigger.Startup);
            }
            while (!_cts.IsCancellationRequested)
            {
                try { await Task.Delay(TimeSpan.FromSeconds(30), _cts.Token); }
                catch (OperationCanceledException) { return; }
                var next = NextRun;
                if (next != null && DateTime.Now >= next && !_engine.IsRunning)
                    await SafeRun(RunTrigger.Scheduled);
            }
        });
    }

    private async Task SafeRun(RunTrigger trigger)
    {
        try { await _engine.RunAsync(trigger); }
        catch (Exception) { /* the run records its own errors */ }
    }

    public void Dispose()
    {
        _cts.Cancel();
        try { _loop?.Wait(TimeSpan.FromSeconds(2)); } catch { }
        _cts.Dispose();
    }
}
