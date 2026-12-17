using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using MailArch.App.Services;
using MailArch.Core;
using MailArch.Core.Web;
using Microsoft.Win32;

namespace MailArch.App.Views;

public partial class SettingsView : UserControl, IActivatable
{
    private static readonly (string label, ScheduleKind kind, int hours)[] Schedules =
    [
        ("Every hour", ScheduleKind.EveryHours, 1),
        ("Every 3 hours", ScheduleKind.EveryHours, 3),
        ("Every 6 hours", ScheduleKind.EveryHours, 6),
        ("Every 12 hours", ScheduleKind.EveryHours, 12),
        ("Once a day at", ScheduleKind.DailyAt, 24),
        ("Only when I click", ScheduleKind.Manual, 0),
    ];
    private static readonly (string label, CompressionLevel level)[] Levels =
        [("Maximum", CompressionLevel.Maximum), ("Balanced", CompressionLevel.Balanced), ("Fast", CompressionLevel.Fast)];
    private static readonly int[] ParallelOptions = [1, 2, 3, 5];
    private static readonly (string label, long bytes)[] Sizes =
        [("No limit", 0), ("25 MB", 25L << 20), ("50 MB", 50L << 20), ("100 MB", 100L << 20)];
    private static readonly (string label, NotifyMode mode)[] Notifies =
        [("Only on errors", NotifyMode.ErrorsOnly), ("After every backup", NotifyMode.Always), ("Never", NotifyMode.Never)];

    private static readonly (string label, CaptureConnection value)[] Connections =
        [("Through Tor", CaptureConnection.Tor), ("Normal connection", CaptureConnection.Direct)];
    private static readonly int[] Budgets = [5, 10, 20, 50, 100];

    private bool _loading;

    public SettingsView()
    {
        InitializeComponent();
        Schedule.ItemsSource = Schedules.Select(s => s.label).ToList();
        Compression.ItemsSource = Levels.Select(l => l.label).ToList();
        Parallel.ItemsSource = ParallelOptions.Select(p => p.ToString()).ToList();
        MaxSize.ItemsSource = Sizes.Select(s => s.label).ToList();
        Notify.ItemsSource = Notifies.Select(n => n.label).ToList();
        WebConnectionBox.ItemsSource = Connections.Select(c => c.label).ToList();
        WebBudget.ItemsSource = Budgets.Select(b => $"{b} GB").ToList();
        AppHost.WebCapture.Changed += ShowWebSetup;
        Load();
    }

    public void Activated() => Load();

    private void Load()
    {
        _loading = true;
        var s = AppHost.Settings;
        var idx = Array.FindIndex(Schedules, x => x.kind == s.Schedule && (x.kind != ScheduleKind.EveryHours || x.hours == s.EveryHours));
        Schedule.SelectedIndex = idx >= 0 ? idx : 2;
        DailyTime.Text = s.DailyAt;
        Compression.SelectedIndex = Math.Max(0, Array.FindIndex(Levels, l => l.level == s.Compression));
        Parallel.SelectedIndex = Math.Max(0, Array.IndexOf(ParallelOptions, s.ParallelAccounts));
        MaxSize.SelectedIndex = Math.Max(0, Array.FindIndex(Sizes, x => x.bytes == s.MaxMessageBytes));
        Notify.SelectedIndex = Math.Max(0, Array.FindIndex(Notifies, n => n.mode == s.Notify));
        RunOnStartup.IsChecked = s.RunOnStartup;
        AutoOptimize.IsChecked = s.AutoOptimize;
        StartWithWindows.IsChecked = s.StartWithWindows;
        RemoteImages.IsChecked = s.LoadRemoteImages;
        WebCaptureOn.IsChecked = s.WebCapture;
        WebConnectionBox.SelectedIndex = Math.Max(0, Array.FindIndex(Connections, c => c.value == s.WebConnection));
        WebBudget.SelectedIndex = Math.Max(0, Array.IndexOf(Budgets, s.WebPageBudgetGB) is var b && b >= 0 ? b : 2);
        WebRetryDirect.IsChecked = s.WebRetryDirect;
        WebShowPages.IsChecked = s.WebShowPages;
        ArchivePath.Text = s.ArchivePath;
        _loading = false;
        UpdateNext();
        ShowWebSetup();
    }

    private void UpdateNext()
    {
        DailyTime.Visibility = AppHost.Settings.Schedule == ScheduleKind.DailyAt ? Visibility.Visible : Visibility.Collapsed;
        var next = AppHost.Scheduler.NextRun;
        NextRun.Text = next == null ? "Backups run only when you click Back up now." : $"Next backup {Format.When(next.Value)}.";
    }

    private void Changed(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        var s = AppHost.Settings;
        if (Schedule.SelectedIndex >= 0)
        {
            var sc = Schedules[Schedule.SelectedIndex];
            s.Schedule = sc.kind;
            if (sc.kind == ScheduleKind.EveryHours) s.EveryHours = sc.hours;
        }
        if (Compression.SelectedIndex >= 0) s.Compression = Levels[Compression.SelectedIndex].level;
        if (Parallel.SelectedIndex >= 0) s.ParallelAccounts = ParallelOptions[Parallel.SelectedIndex];
        if (MaxSize.SelectedIndex >= 0) s.MaxMessageBytes = Sizes[MaxSize.SelectedIndex].bytes;
        if (Notify.SelectedIndex >= 0) s.Notify = Notifies[Notify.SelectedIndex].mode;
        s.RunOnStartup = RunOnStartup.IsChecked == true;
        s.AutoOptimize = AutoOptimize.IsChecked == true;
        s.StartWithWindows = StartWithWindows.IsChecked == true;
        s.LoadRemoteImages = RemoteImages.IsChecked == true;
        s.WebCapture = WebCaptureOn.IsChecked == true;
        if (WebConnectionBox.SelectedIndex >= 0) s.WebConnection = Connections[WebConnectionBox.SelectedIndex].value;
        if (WebBudget.SelectedIndex >= 0) s.WebPageBudgetGB = Budgets[WebBudget.SelectedIndex];
        s.WebRetryDirect = WebRetryDirect.IsChecked == true;
        s.WebShowPages = WebShowPages.IsChecked == true;
        AppHost.SaveSettings();
        UpdateNext();
        ShowWebSetup();
    }

    private bool _settingUp;

    private void ShowWebSetup()
    {
        var w = AppHost.WebCapture;
        var state = w.State();
        WebRetryDirect.IsEnabled = AppHost.Settings.WebConnection == CaptureConnection.Tor;
        WebSetupButton.Visibility = state is WebSetupState.SandboxOff or WebSetupState.ToolsMissing ? Visibility.Visible : Visibility.Collapsed;
        WebSetupButton.IsEnabled = !_settingUp;
        WebTestButton.Visibility = state == WebSetupState.Ready ? Visibility.Visible : Visibility.Collapsed;
        WebTestButton.IsEnabled = !w.Running;
        WebLogsButton.Visibility = Directory.Exists(WebCaptureService.LogsDir) ? Visibility.Visible : Visibility.Collapsed;
        if (_settingUp) return;
        WebSetupText.Text = w.Running ? w.Status
            : state == WebSetupState.Ready
                ? "Set up." + (AppHost.Settings.LastWebCheck.Length > 0 ? " Last check: " + AppHost.Settings.LastWebCheck : " Check the connection to see the sandbox prove its lock-down.")
                : WebCaptureService.Describe(state);
        if (!w.Running && w.LastSummary.StartsWith("Check")) WebSetupText.Text = w.LastSummary;
    }

    private async void WebSetup_Click(object sender, RoutedEventArgs e)
    {
        _settingUp = true;
        ShowWebSetup();
        var progress = new Progress<string>(t => WebSetupText.Text = t);
        try
        {
            await AppHost.WebCapture.SetUpAsync(progress);
        }
        catch (Exception ex)
        {
            WebSetupText.Text = ex.Message;
            _settingUp = false;
            ShowWebSetup();
            WebSetupText.Text = ex.Message;
            return;
        }
        _settingUp = false;
        ShowWebSetup();
    }

    private void WebTest_Click(object sender, RoutedEventArgs e) => AppHost.WebCapture.Start(automatic: false, checkOnly: true);

    /// <summary>Shows the newest capture log selected in Explorer (one log per sandbox run).</summary>
    private void WebLogs_Click(object sender, RoutedEventArgs e)
    {
        Directory.CreateDirectory(WebCaptureService.LogsDir);
        var latest = WebCaptureService.LatestLog();
        Process.Start(new ProcessStartInfo("explorer.exe", latest != null ? $"/select,\"{latest}\"" : $"\"{WebCaptureService.LogsDir}\"") { UseShellExecute = true });
    }

    private void DailyTime_LostFocus(object sender, RoutedEventArgs e)
    {
        if (TimeOnly.TryParse(DailyTime.Text, out var t))
        {
            AppHost.Settings.DailyAt = t.ToString("HH:mm");
            DailyTime.Text = AppHost.Settings.DailyAt;
            AppHost.SaveSettings();
            UpdateNext();
        }
        else DailyTime.Text = AppHost.Settings.DailyAt;
    }

    private void OpenFolder_Click(object sender, RoutedEventArgs e) =>
        Process.Start(new ProcessStartInfo("explorer.exe", $"\"{AppHost.Settings.ArchivePath}\"") { UseShellExecute = true });

    private void ChangeFolder_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFolderDialog { Title = "Choose where the archive is kept" };
        if (dlg.ShowDialog() != true) return;
        var target = dlg.FolderName;
        var hasArchive = File.Exists(Path.Combine(target, "archive.db"));
        var msg = hasArchive
            ? $"Use the existing archive in\n{target}?\n\nMailArch will restart."
            : $"Start a new, empty archive in\n{target}?\n\nYour current archive stays where it is; move its files there first if you want to keep using it. MailArch will restart.";
        if (MessageBox.Show(msg, "MailArch", MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK) return;
        AppHost.Settings.ArchivePath = target;
        AppHost.SaveSettings();
        var exe = Environment.ProcessPath;
        if (((App)Application.Current).ExitApp() && exe != null) Process.Start(exe);
    }

    private async void Verify_Click(object sender, RoutedEventArgs e)
    {
        VerifyButton.IsEnabled = false;
        VerifyProgress.Visibility = Visibility.Visible;
        VerifyResult.Text = "Checking every message…";
        var progress = new Progress<(int done, int total)>(p =>
        {
            VerifyProgress.Value = p.total == 0 ? 1 : (double)p.done / p.total;
            VerifyResult.Text = $"Checked {p.done:N0} of {p.total:N0}…";
        });
        try
        {
            var bad = await Task.Run(() => AppHost.Archive.Verify(progress));
            VerifyResult.Text = bad.Count == 0
                ? "Every message is intact."
                : $"{bad.Count:N0} message(s) failed the check. Run a backup: messages still on the server are downloaded again.";
        }
        catch (Exception ex)
        {
            VerifyResult.Text = "Verify failed: " + ex.Message;
        }
        finally
        {
            VerifyButton.IsEnabled = true;
            VerifyProgress.Visibility = Visibility.Collapsed;
        }
    }
}
