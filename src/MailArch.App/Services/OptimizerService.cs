using System.Windows;
using MailArch.Core.Storage;

namespace MailArch.App.Services;

/// <summary>
/// Runs <see cref="MailArchive.Optimize"/> in the background (after each backup, or when asked) and
/// keeps its progress for the History page. Stopping is always safe; the next run carries on.
/// </summary>
public sealed class OptimizerService(MailArchive archive)
{
    private CancellationTokenSource? _cts;
    private Task? _task;

    /// <summary>Raised on the UI thread whenever <see cref="Current"/> or <see cref="Running"/> changes.</summary>
    public event Action? Changed;

    public bool Running => _task is { IsCompleted: false };
    public OptimizeProgress? Current { get; private set; }
    public string LastSummary { get; private set; } = "";

    public void Start(bool automatic)
    {
        if (Running || archive.IsOptimizing) return;
        _cts = new CancellationTokenSource();
        var ct = _cts.Token;
        Current = new OptimizeProgress { Step = OptimizeStep.Learning };
        var progress = new Progress<OptimizeProgress>(p => { Current = p; Changed?.Invoke(); }); // made on the UI thread
        _task = Task.Factory.StartNew(() =>
        {
            Thread.CurrentThread.Priority = ThreadPriority.BelowNormal; // never in the way of using the PC
            var started = DateTime.Now;
            try
            {
                var r = archive.Optimize(progress, ct);
                if (r == null) return;
                LastSummary = r.Blocks == 0 && r.Photos == 0 && r.PacksRewritten == 0 && r.PagesSplit == 0
                    ? $"Checked {Format.RunTime(started)}: nothing to improve yet."
                    : $"Optimized {Format.RunTime(started)}: {r.Messages:N0} messages packed together" +
                      (r.Pages > 0 ? $", {r.Pages:N0} saved web pages packed together" : "") +
                      (r.PagesSplit > 0 ? $", {r.PagesSplit:N0} older saved pages split into shared pictures" : "") +
                      (r.Photos > 0 ? $", {r.Photos:N0} photos shrunk" : "") + $", {Format.Bytes(r.Saved)} freed.";
            }
            catch (OperationCanceledException)
            {
                LastSummary = automatic ? "" : "Stopped. Everything done so far is kept; it carries on next time.";
            }
            catch (Exception e)
            {
                LastSummary = "Optimizing stopped: " + e.Message + " Nothing was lost.";
            }
            finally
            {
                Current = null;
                Application.Current?.Dispatcher.BeginInvoke(() =>
                {
                    if (LastSummary.StartsWith("Optimized") || LastSummary.StartsWith("Checked"))
                    {
                        AppHost.Settings.LastOptimize = LastSummary; // saved on the UI thread, like every other setting
                        AppHost.Settings.Save();
                    }
                    Changed?.Invoke();
                    AppHost.RaiseArchiveChanged();
                });
            }
        }, ct, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        Changed?.Invoke();
    }

    public void Stop() => _cts?.Cancel();

    /// <summary>Stops and waits (on exit, before the archive is closed).</summary>
    public void StopAndWait(TimeSpan timeout)
    {
        _cts?.Cancel();
        try { _task?.Wait(timeout); } catch { }
    }

    public string Describe(OptimizeProgress p) => p.Step switch
    {
        OptimizeStep.Learning => "Learning what your mail has in common",
        OptimizeStep.Batching => $"Packing emails together: {p.Done:N0} of {p.Total:N0}" + (p.Saved > 0 ? $", {Format.Bytes(p.Saved)} saved so far" : ""),
        OptimizeStep.Photos => $"Shrinking photos without changing them: {p.Done:N0} of {p.Total:N0}" + (p.Saved > 0 ? $", {Format.Bytes(p.Saved)} saved so far" : ""),
        OptimizeStep.FreeingSpace => $"Giving the space back to Windows: {Format.Bytes(p.Done)} of {Format.Bytes(p.Total)} moved",
        _ => "Finishing",
    };
}
