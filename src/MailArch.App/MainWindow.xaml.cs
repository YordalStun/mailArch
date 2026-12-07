using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using MailArch.App.Services;
using MailArch.App.Views;

namespace MailArch.App;

public sealed class NavEntry : Observable
{
    private Visibility _badge = Visibility.Collapsed;
    public required string Key { get; init; }
    public required string Label { get; init; }
    public required string Glyph { get; init; }
    public Visibility BadgeVisibility { get => _badge; set => Set(ref _badge, value); }
}

public partial class MainWindow : Window
{
    private readonly Dictionary<string, Func<FrameworkElement>> _factories;
    private readonly Dictionary<string, FrameworkElement> _views = new();
    private readonly NavEntry _backups;
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(1) };
    private bool _switching;

    public MainWindow()
    {
        InitializeComponent();
        Icon = AppIcon.WindowIcon;
        _backups = new NavEntry { Key = "backups", Label = "Backups", Glyph = "" };
        Nav.ItemsSource = new[]
        {
            new NavEntry { Key = "mail", Label = "Mail", Glyph = "" },
            _backups,
            new NavEntry { Key = "history", Label = "History", Glyph = "" },
            new NavEntry { Key = "accounts", Label = "Accounts", Glyph = "" },
        };
        Settings.ItemsSource = new[] { new NavEntry { Key = "settings", Label = "Settings", Glyph = "" } };
        _factories = new()
        {
            ["mail"] = () => new MailView(),
            ["backups"] = () => new BackupsView(),
            ["history"] = () => new HistoryView(),
            ["accounts"] = () => new AccountsView(this),
            ["settings"] = () => new SettingsView(),
        };
        _timer.Tick += (_, _) => _backups.BadgeVisibility = AppHost.Engine.IsRunning ? Visibility.Visible : Visibility.Collapsed;
        _timer.Start();

        // First launch with no accounts: start on Accounts.
        var start = AppHost.Archive.GetAccounts().Count == 0 ? "accounts" : "mail";
        Show(start);
    }

    public void Show(string key)
    {
        if (!_views.TryGetValue(key, out var view))
            _views[key] = view = _factories[key]();
        Host.Content = view;
        _switching = true;
        Nav.SelectedItem = ((IEnumerable<NavEntry>)Nav.ItemsSource).FirstOrDefault(n => n.Key == key);
        Settings.SelectedItem = ((IEnumerable<NavEntry>)Settings.ItemsSource).FirstOrDefault(n => n.Key == key);
        _switching = false;
        if (view is IActivatable a) a.Activated();
    }

    private void Nav_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_switching || e.AddedItems.Count == 0 || e.AddedItems[0] is not NavEntry n) return;
        Show(n.Key);
    }
}

/// <summary>Views that refresh when they are shown.</summary>
public interface IActivatable
{
    void Activated();
}
