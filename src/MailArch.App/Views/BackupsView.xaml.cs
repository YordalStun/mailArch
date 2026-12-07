using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using MailArch.App.Services;
using MailArch.Core;
using MailArch.Sync;

namespace MailArch.App.Views;

public sealed class JobRow : Observable
{
    private string _stateText = "", _detail = "", _count = "", _rate = "";
    private double _fraction;
    private Brush _stateBrush = Brushes.Gray;

    public long AccountId { get; init; }
    public string Name { get; init; } = "";
    public string Letter { get; init; } = "";
    public Brush BadgeColor { get; init; } = Brushes.Gray;
    public string StateText { get => _stateText; set => Set(ref _stateText, value); }
    public Brush StateBrush { get => _stateBrush; set => Set(ref _stateBrush, value); }
    public string Detail { get => _detail; set => Set(ref _detail, value); }
    public double Fraction { get => _fraction; set => Set(ref _fraction, value); }
    public string Count { get => _count; set => Set(ref _count, value); }
    public string Rate { get => _rate; set => Set(ref _rate, value); }
}

public partial class BackupsView : UserControl, IActivatable
{
    private readonly ObservableCollection<JobRow> _rows = new();
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(500) };
    private long _shownRun = -1;
    private int _shownLogLines;

    public BackupsView()
    {
        InitializeComponent();
        Jobs.ItemsSource = _rows;
        _timer.Tick += (_, _) => Refresh();
        Loaded += (_, _) => { _timer.Start(); Refresh(); };
        Unloaded += (_, _) => _timer.Stop();
    }

    public void Activated() => Refresh();

    private static Brush Res(string key, Brush fallback) =>
        Application.Current.TryFindResource(key) as Brush ?? fallback;

    private void Refresh()
    {
        var engine = AppHost.Engine;
        var run = engine.Current;
        var running = engine.IsRunning;
        RunButton.IsEnabled = !running;
        PauseButton.Visibility = CancelButton.Visibility = running ? Visibility.Visible : Visibility.Collapsed;
        PauseText.Text = engine.Pause.IsPaused ? "Resume" : "Pause";
        PauseGlyph.Text = engine.Pause.IsPaused ? "" : "";

        var next = AppHost.Scheduler.NextRun;
        var nextText = next == null ? "Backups only run when you click Back up now." : $"Next scheduled backup {Format.When(next.Value)}.";

        if (run == null)
        {
            // Nothing has run since MailArch started: show the last recorded run.
            var last = AppHost.Archive.GetRuns(1).FirstOrDefault();
            if (last == null)
            {
                Title.Text = "No backup has run yet";
                Lede.Text = AppHost.Archive.GetAccounts().Count == 0 ? "Add an account first, then back it up here." : nextText;
            }
            else
            {
                Title.Text = "Last backup: " + last.Status.ToString().ToLowerInvariant();
                Lede.Text = $"Ran {Format.RunTime(last.Started)}. {nextText}";
                FNew.Text = last.NewMessages.ToString("N0");
                FDown.Text = Format.Bytes(last.BytesDownloaded);
                FWritten.Text = Format.Bytes(last.BytesWritten);
                if (_shownRun != last.Id)
                {
                    _shownRun = last.Id;
                    Log.Text = last.Log;
                    Log.ScrollToEnd();
                }
            }
            Overall.Value = last == null ? 0 : 1;
            return;
        }

        Title.Text = running ? (engine.Pause.IsPaused ? "Backup paused" : "Backup running") : "Last backup";
        var started = run.Started.LocalDateTime;
        Lede.Text = running
            ? $"Started {started:t} ({run.Trigger.ToString().ToLowerInvariant()}). {nextText}"
            : $"Ran {Format.RunTime(run.Started)}. {nextText}";
        Overall.Value = run.Fraction;
        FNew.Text = run.NewMessages.ToString("N0");
        FDown.Text = Format.Bytes(run.BytesDownloaded);
        FWritten.Text = Format.Bytes(run.BytesWritten);
        FAccounts.Text = $"{run.Finished} of {run.Accounts.Count}";

        if (_shownRun != run.RunId)
        {
            _shownRun = run.RunId;
            _shownLogLines = 0;
            Log.Clear();
            _rows.Clear();
            foreach (var a in run.Accounts)
                _rows.Add(new JobRow
                {
                    AccountId = a.AccountId,
                    Name = a.Name,
                    Letter = Format.ProviderLetter(a.Provider),
                    BadgeColor = (Brush)new BrushConverter().ConvertFromString(Format.ProviderColor(a.Provider))!,
                });
        }

        for (var i = 0; i < run.Accounts.Count && i < _rows.Count; i++)
            Update(_rows[i], run.Accounts[i]);

        var lines = run.LogLines();
        if (lines.Length != _shownLogLines)
        {
            for (var i = Math.Min(_shownLogLines, lines.Length); i < lines.Length; i++)
                Log.AppendText(lines[i] + Environment.NewLine);
            _shownLogLines = lines.Length;
            Log.ScrollToEnd();
        }
    }

    private static void Update(JobRow row, AccountProgress p)
    {
        var ok = Res("SystemFillColorSuccessBrush", Brushes.Green);
        var warn = Res("SystemFillColorCautionBrush", Brushes.DarkOrange);
        var bad = Res("SystemFillColorCriticalBrush", Brushes.Firebrick);
        var accent = Res("AccentTextFillColorPrimaryBrush", Brushes.RoyalBlue);
        var mute = Res("TextFillColorSecondaryBrush", Brushes.Gray);
        (row.StateText, row.StateBrush) = p.State switch
        {
            AccountState.Queued => ("Queued", mute),
            AccountState.Connecting => ("Connecting", accent),
            AccountState.Syncing => ("Backing up", accent),
            AccountState.Waiting => (p.Error ?? "Waiting", warn),
            AccountState.Done => ("Done", ok),
            AccountState.Warning => ("Done with warnings", warn),
            AccountState.Failed => ("Failed", bad),
            _ => ("Cancelled", mute),
        };
        row.Detail = p.State switch
        {
            AccountState.Queued => "Waiting for a free slot",
            AccountState.Waiting when p.RetryAt is { } at => $"Retrying at {at.LocalDateTime:t}",
            AccountState.Failed => p.Error ?? "",
            AccountState.Done => $"All {p.FolderCount} folder{(p.FolderCount == 1 ? "" : "s")}",
            AccountState.Syncing => $"{p.Folder} ({p.FolderIndex + 1} of {p.FolderCount}): {p.Detail}",
            _ => p.Detail,
        };
        row.Fraction = p.Fraction;
        row.Count = p.State switch
        {
            AccountState.Syncing when p.Total > 0 => $"{p.Done:N0} / {p.Total:N0}",
            AccountState.Done or AccountState.Failed or AccountState.Cancelled => $"+{p.NewMessages:N0} new",
            _ => "",
        };
        if (p.State == AccountState.Syncing && p.Started is { } s)
        {
            var minutes = Math.Max((DateTimeOffset.UtcNow - s).TotalMinutes, 1.0 / 60);
            row.Rate = $"{(p.NewMessages + p.Linked) / minutes:N0} msg/min";
        }
        else if (p.Started is { } st && p.Finished is { } fin)
            row.Rate = Format.Duration(fin - st);
        else row.Rate = "";
    }

    private void Run_Click(object sender, RoutedEventArgs e) => _ = AppHost.Engine.RunAsync(RunTrigger.Manual);

    private void Pause_Click(object sender, RoutedEventArgs e)
    {
        if (AppHost.Engine.Pause.IsPaused) AppHost.Engine.Pause.Resume();
        else AppHost.Engine.Pause.Pause();
        Refresh();
    }

    private void Cancel_Click(object sender, RoutedEventArgs e) => AppHost.Engine.Cancel();
}
