using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using MailArch.App.Services;
using MailArch.Core;
using MailArch.Sync;

namespace MailArch.App.Views;

public sealed class AccountRow : Observable
{
    private string _status = "";
    private bool _enabled;
    public required Account Account { get; init; }
    public string Name => Account.Name;
    public string Letter => Format.ProviderLetter(Account.Provider);
    public Brush BadgeColor => (Brush)new BrushConverter().ConvertFromString(Format.ProviderColor(Account.Provider))!;
    public string Line1 => $"{Account.Email}. " + Account.Auth switch
    {
        AuthKind.OAuthGoogle => "Google sign-in",
        AuthKind.OAuthMicrosoft => "Microsoft sign-in",
        _ when Account.Provider == ProviderKind.ProtonBridge => $"Bridge on {Account.Host}:{Account.Port}",
        _ when Account.Provider == ProviderKind.Thunderbird => "Through Thunderbird",
        _ when Account.Provider == ProviderKind.ForwardReceiver => (Account.Receiver?.AllSources().Count ?? 0) switch
        {
            0 => "Forwarded, collected from Cloudflare",
            1 => $"Forwarded from {Account.Receiver!.AllSources()[0].DisplayName}, collected from Cloudflare",
            var n => $"Forwarded from {n} mailboxes, collected from Cloudflare",
        },
        _ when Account.Provider == ProviderKind.LocalFolder => "Imported from " + Account.Local?.Path,
        _ => "App password",
    };
    public string Line2 { get; init; } = "";
    public bool Enabled { get => _enabled; set => Set(ref _enabled, value); }
    public string Status { get => _status; set => Set(ref _status, value); }
}

public sealed class PresetItem
{
    public required ProviderPreset Preset { get; init; }
    public string DisplayName => Preset.DisplayName;
    public string Summary => Preset.Kind == ProviderKind.ForwardReceiver ? "Any provider that can forward"
        : Preset.Kind == ProviderKind.Thunderbird ? "Any account Thunderbird has"
        : Preset.Kind == ProviderKind.LocalFolder ? "Import from disk"
        : Preset.AuthOptions.Contains(AuthKind.OAuthGoogle) ? "Google sign-in or app password"
        : Preset.AuthOptions.Contains(AuthKind.OAuthMicrosoft) ? "Microsoft sign-in"
        : Preset.Kind == ProviderKind.ProtonBridge ? "Through Proton Mail Bridge"
        : Preset.IsPop3 ? "Inbox only servers"
        : Preset.Kind == ProviderKind.Imap ? "Any server"
        : "App password";
}

public partial class AccountsView : UserControl, IActivatable
{
    private readonly MainWindow _main;

    public AccountsView(MainWindow main)
    {
        _main = main;
        InitializeComponent();
        Providers.ItemsSource = ProviderPresets.All.Select(p => new PresetItem { Preset = p }).ToList();
        AppHost.ArchiveChanged += () => { if (IsVisible) Load(); };
        Load();
    }

    public void Activated() => Load();

    private void Load()
    {
        var folders = AppHost.Archive.GetFolders();
        var rows = AppHost.Archive.GetAccounts().Select(a =>
        {
            var f = folders.Where(x => x.AccountId == a.Id).ToList();
            var last = a.LastSuccess is { } t ? $"Last backup {Format.RunTime(t)}" : "Not backed up yet";
            return new AccountRow
            {
                Account = a,
                Enabled = a.Enabled,
                Line2 = $"{f.Count} folder{(f.Count == 1 ? "" : "s")}, {f.Sum(x => x.MessageCount):N0} messages. {last}.",
            };
        }).ToList();
        List.ItemsSource = rows;
        Empty.Visibility = rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void Provider_Click(object sender, RoutedEventArgs e)
    {
        var preset = ((PresetItem)((FrameworkElement)sender).Tag).Preset;
        var (ok, saved) = OpenEditor(preset, null);
        if (ok)
        {
            Load();
            AppHost.RaiseArchiveChanged();
            if (MessageBox.Show($"{saved!.Name} was added. Back it up now?", "MailArch", MessageBoxButton.YesNo, MessageBoxImage.Question) == MessageBoxResult.Yes)
            {
                _ = AppHost.Engine.RunAsync(RunTrigger.Manual, [saved.Id]);
                _main.Show("backups");
            }
        }
    }

    private void Edit_Click(object sender, RoutedEventArgs e)
    {
        var row = (AccountRow)((FrameworkElement)sender).Tag;
        var preset = ProviderPresets.All.FirstOrDefault(p => p.Kind == row.Account.Provider && p.Host == row.Account.Host)
                     ?? ProviderPresets.For(row.Account.Provider);
        if (OpenEditor(preset, row.Account).ok)
        {
            AppHost.Credentials.Forget(row.Account.Id);
            Load();
            AppHost.RaiseArchiveChanged();
        }
    }

    private (bool ok, Account? saved) OpenEditor(ProviderPreset preset, Account? existing)
    {
        var owner = Window.GetWindow(this);
        if (preset.Kind == ProviderKind.ForwardReceiver)
        {
            var recv = new ReceiverDialog(existing) { Owner = owner };
            return (recv.ShowDialog() == true, recv.Saved);
        }
        if (preset.Kind.IsLocal())
        {
            var local = new LocalSourceDialog(preset.Kind, existing) { Owner = owner };
            return (local.ShowDialog() == true, local.Saved);
        }
        var dlg = new AccountDialog(preset, existing) { Owner = owner };
        return (dlg.ShowDialog() == true, dlg.Saved);
    }

    private async void Test_Click(object sender, RoutedEventArgs e)
    {
        var row = (AccountRow)((FrameworkElement)sender).Tag;
        row.Status = "Testing…";
        row.Status = await AccountDialog.TestAsync(row.Account);
    }

    private void Backup_Click(object sender, RoutedEventArgs e)
    {
        var row = (AccountRow)((FrameworkElement)sender).Tag;
        if (AppHost.Engine.IsRunning)
        {
            row.Status = "A backup is already running; this account is included if it is turned on.";
            return;
        }
        _ = AppHost.Engine.RunAsync(RunTrigger.Manual, [row.Account.Id]);
        _main.Show("backups");
    }

    private void Enabled_Click(object sender, RoutedEventArgs e)
    {
        var row = (AccountRow)((FrameworkElement)sender).Tag;
        AppHost.Archive.SetAccountEnabled(row.Account.Id, row.Enabled);
        row.Account.Enabled = row.Enabled;
        row.Status = row.Enabled ? "Included in backups." : "Not backed up any more. Its mail stays in the archive.";
    }
}
