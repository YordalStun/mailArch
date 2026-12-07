using System.Windows.Forms;
using MailArch.Core;
using MailArch.Sync;

namespace MailArch.App.Services;

/// <summary>The notification-area icon: shows backup progress and offers quick actions.</summary>
public sealed class TrayIcon : IDisposable
{
    private readonly NotifyIcon _icon;
    private readonly ToolStripMenuItem _status = new("Idle") { Enabled = false };
    private readonly ToolStripMenuItem _pause = new("Pause backup") { Visible = false };
    private readonly System.Windows.Threading.DispatcherTimer _timer;
    private bool _toldAboutTray;

    public TrayIcon(Action open, Action exit)
    {
        var menu = new ContextMenuStrip();
        menu.Items.Add(_status);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Open MailArch", null, (_, _) => open());
        menu.Items.Add("Back up now", null, (_, _) => _ = AppHost.Engine.RunAsync(RunTrigger.Manual));
        menu.Items.Add(_pause);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Exit", null, (_, _) => exit());
        _pause.Click += (_, _) =>
        {
            if (AppHost.Engine.Pause.IsPaused) AppHost.Engine.Pause.Resume();
            else AppHost.Engine.Pause.Pause();
        };

        _icon = new NotifyIcon { Icon = AppIcon.Tray, Text = "MailArch", ContextMenuStrip = menu, Visible = true };
        _icon.MouseClick += (_, e) => { if (e.Button == MouseButtons.Left) open(); };

        AppHost.Engine.Completed += OnCompleted;
        _timer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _timer.Tick += (_, _) => Refresh();
        _timer.Start();
    }

    private void Refresh()
    {
        var e = AppHost.Engine;
        string text;
        if (e.IsRunning && e.Current is { } run)
        {
            var pct = (int)(run.Fraction * 100);
            var active = run.Accounts.FirstOrDefault(a => a.State == AccountState.Syncing);
            text = e.Pause.IsPaused ? $"Backup paused at {pct}%" : $"Backing up {pct}%" + (active != null ? $": {active.Name}" : "");
            _pause.Visible = true;
            _pause.Text = e.Pause.IsPaused ? "Resume backup" : "Pause backup";
        }
        else
        {
            var next = AppHost.Scheduler.NextRun;
            text = next == null ? "Backups run when you click" : $"Next backup {Format.When(next.Value)}";
            _pause.Visible = false;
        }
        _status.Text = text;
        var tip = "MailArch: " + text;
        _icon.Text = tip.Length > 63 ? tip[..63] : tip;
    }

    private void OnCompleted(BackupRun run)
    {
        var mode = AppHost.Settings.Notify;
        if (mode == NotifyMode.Never) return;
        if (mode == NotifyMode.ErrorsOnly && run.Status is RunStatus.Done or RunStatus.Cancelled) return;
        var (title, icon) = run.Status switch
        {
            RunStatus.Done => ("Backup finished", ToolTipIcon.Info),
            RunStatus.Warning => ("Backup finished with problems", ToolTipIcon.Warning),
            RunStatus.Failed => ("Backup failed", ToolTipIcon.Error),
            _ => ("Backup stopped", ToolTipIcon.Info),
        };
        var text = $"{run.NewMessages:N0} new messages saved." + (run.Errors > 0 ? $" {run.Errors} account(s) failed; open MailArch for details." : "");
        System.Windows.Application.Current.Dispatcher.BeginInvoke(() => _icon.ShowBalloonTip(5000, title, text, icon));
    }

    /// <summary>Shown the first time the window is closed, so people know backups keep running.</summary>
    public void TellAboutTray()
    {
        if (_toldAboutTray) return;
        _toldAboutTray = true;
        _icon.ShowBalloonTip(4000, "MailArch is still running", "Backups continue in the background. Right-click the tray icon to exit.", ToolTipIcon.Info);
    }

    public void Dispose()
    {
        _timer.Stop();
        AppHost.Engine.Completed -= OnCompleted;
        _icon.Visible = false;
        _icon.Dispose();
    }
}
