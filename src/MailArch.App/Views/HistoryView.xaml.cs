using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using MailArch.App.Services;
using MailArch.Core;
using MailArch.Core.Storage;

namespace MailArch.App.Views;

public sealed class BarItem
{
    public string Label { get; init; } = "";
    public string Value { get; init; } = "";
    public double Share { get; init; }
    public GridLength Filled => new(Math.Max(Share, 0.002), GridUnitType.Star);
    public GridLength Rest => new(Math.Max(1 - Share, 0.0001), GridUnitType.Star);
}

public sealed class RunRow
{
    public required BackupRun Run { get; init; }
    public string Started => Format.RunTime(Run.Started);
    public string Trigger => Run.Trigger.ToString();
    public string Duration => Run.Finished is { } f ? Format.Duration(f - Run.Started) : "running";
    public string New => Run.NewMessages.ToString("N0");
    public string Deleted => Run.DeletedOnServer.ToString("N0");
    public string Errors => Run.Errors.ToString("N0");
    public string Added => Format.Bytes(Run.BytesWritten);
    public string Status => Run.Status.ToString();
    public Brush StatusBrush => (Application.Current.TryFindResource(Run.Status switch
    {
        RunStatus.Done => "SystemFillColorSuccessBrush",
        RunStatus.Warning => "SystemFillColorCautionBrush",
        RunStatus.Failed => "SystemFillColorCriticalBrush",
        RunStatus.Running => "AccentTextFillColorPrimaryBrush",
        _ => "TextFillColorSecondaryBrush",
    }) as Brush) ?? Brushes.Gray;
}

public partial class HistoryView : UserControl, IActivatable
{
    public HistoryView()
    {
        InitializeComponent();
        AppHost.ArchiveChanged += () => { if (IsVisible) _ = LoadAsync(); };
        AppHost.Optimizer.Changed += ShowOptimizer;
        Loaded += (_, _) => ShowOptimizer();
        Loaded += (_, _) => _ = LoadAsync();
    }

    public void Activated() => _ = LoadAsync();

    private void Refresh_Click(object sender, RoutedEventArgs e) => _ = LoadAsync();

    private async Task LoadAsync()
    {
        var archive = AppHost.Archive;
        var (stats, daily, byAccount, accounts, runs) = await Task.Run(() =>
            (archive.GetStats(), archive.GetDailyArchived(14), archive.GetStoredBytesByAccount(), archive.GetAccounts(), archive.GetRuns(200)));

        var ratio = stats.Ratio;
        Headline.Text = stats.Messages == 0
            ? "Your archive is empty"
            : ratio >= 1.05
                ? $"Your archive is {Format.Bytes(stats.StoredBytes)}, {ratio:0.0}× smaller than the original mail"
                : $"Your archive is {Format.Bytes(stats.StoredBytes)}";
        var lastOk = runs.FirstOrDefault(r => r.Status == RunStatus.Done);
        Lede.Text = $"{stats.Messages:N0} messages from {accounts.Count} account{(accounts.Count == 1 ? "" : "s")}, " +
                    $"{stats.Attachments:N0} attachments ({stats.UniqueAttachments:N0} unique)." +
                    (lastOk != null ? $" Last complete backup {Format.RunTime(lastOk.Started)}." : "");
        FStored.Text = Format.Bytes(stats.StoredBytes);
        FOriginal.Text = Format.Bytes(stats.OriginalBytes);
        FRatio.Text = ratio > 0 ? $"{ratio:0.0}×" : "–";
        FDupes.Text = stats.Duplicates.ToString("N0");
        CompressionText.Text = stats.Messages == 0 ? "Nothing archived yet." :
            $"Your mailboxes hold {Format.Bytes(stats.OriginalBytes)} counting every copy in every folder, " +
            $"{Format.Bytes(stats.UniqueBytes)} counting each message once. Copies are stored once, and the mail itself is compressed " +
            $"{stats.CompressionRatio:0.0}× (this includes the search index). Optimizing packs similar emails together, which typically " +
            "stores them about 40% smaller, shrinks JPEG photos losslessly, and checks everything comes back exactly before letting the old copy go.";

        var maxDay = Math.Max(1, daily.Max(d => d.count));
        Daily.ItemsSource = daily.Select(d => new BarItem
        {
            Label = d.day.ToString("d MMM"),
            Value = d.count.ToString("N0"),
            Share = (double)d.count / maxDay,
        }).ToList();

        var maxAcc = Math.Max(1, byAccount.Values.DefaultIfEmpty(0).Max());
        ByAccount.ItemsSource = accounts.Select(a => new BarItem
        {
            Label = a.Name,
            Value = Format.Bytes(byAccount.GetValueOrDefault(a.Id)),
            Share = (double)byAccount.GetValueOrDefault(a.Id) / maxAcc,
        }).ToList();

        Runs.ItemsSource = runs.Select(r => new RunRow { Run = r }).ToList();
        NoRuns.Visibility = runs.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        Runs.Visibility = runs.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
    }

    private void ShowOptimizer()
    {
        var o = AppHost.Optimizer;
        var running = o.Running;
        OptimizeButton.Visibility = running ? Visibility.Collapsed : Visibility.Visible;
        StopOptimize.Visibility = running ? Visibility.Visible : Visibility.Collapsed;
        OptimizePanel.Visibility = running ? Visibility.Visible : Visibility.Collapsed;
        if (running && o.Current is { } p)
        {
            OptimizeStatus.Text = o.Describe(p);
            OptimizeBar.IsIndeterminate = p.Total <= 0 || p.Step == OptimizeStep.Learning;
            OptimizeBar.Value = p.Total > 0 ? Math.Clamp((double)p.Done / p.Total, 0, 1) : 0;
        }
        var last = o.LastSummary.Length > 0 ? o.LastSummary : AppHost.Settings.LastOptimize;
        OptimizeLast.Text = running ? "You can keep using MailArch, and stop at any time: what is done is kept." : last;
    }

    private void Optimize_Click(object sender, RoutedEventArgs e) => AppHost.Optimizer.Start(automatic: false);

    private void StopOptimize_Click(object sender, RoutedEventArgs e) => AppHost.Optimizer.Stop();

    private void Runs_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (Runs.SelectedItem is RunRow r)
            RunLog.Text = string.IsNullOrEmpty(r.Run.Log) ? "This run is still going. Its log is on the Backups page." : r.Run.Log;
    }
}
