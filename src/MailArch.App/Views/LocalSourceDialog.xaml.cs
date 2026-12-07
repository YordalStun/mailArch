using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using MailArch.App.Services;
using MailArch.Core;
using MailArch.Sync.Local;
using Microsoft.Win32;

namespace MailArch.App.Views;

/// <summary>Adds or edits a Thunderbird account or an MBOX / mail folder import.</summary>
public partial class LocalSourceDialog : Window
{
    private sealed record Choice<T>(string Label, T Value);

    private static readonly int[] WaitOptions = [0, 2, 5, 10, 20, 30, 60];
    private readonly ProviderKind _kind;
    private readonly Account? _existing;
    private string _autoName = "";

    public Account? Saved { get; private set; }

    public LocalSourceDialog(ProviderKind kind, Account? existing)
    {
        InitializeComponent();
        Icon = AppIcon.WindowIcon;
        _kind = kind;
        _existing = existing;
        var tb = kind == ProviderKind.Thunderbird;
        var what = tb ? "a Thunderbird account" : "an MBOX file or mail folder";
        Title = existing == null ? (tb ? "Add a Thunderbird account" : "Import MBOX or mail folder") : $"Edit {existing.Name}";
        Heading.Text = existing?.Name ?? Title;
        Help.Text = tb
            ? "MailArch backs up the mail Thunderbird keeps on this PC, and can start Thunderbird and make it download new mail first. " +
              "Use this for accounts MailArch cannot sign in to itself, such as Outlook.com."
            : $"MailArch reads {what} and keeps importing what is added to it.";
        ThunderbirdPanel.Visibility = tb ? Visibility.Visible : Visibility.Collapsed;
        FolderPanel.Visibility = tb ? Visibility.Collapsed : Visibility.Visible;
        WaitChoice.ItemsSource = WaitOptions.Select(m => m == 0 ? "No wait" : $"{m} min").ToList();

        var o = existing?.Local ?? new LocalSourceOptions();
        StartApp.IsChecked = o.StartApp;
        ManageSettings.IsChecked = o.ManageSettings;
        RestartToSync.IsChecked = o.RestartToSync;
        WaitChoice.SelectedIndex = Math.Max(0, Array.IndexOf(WaitOptions, o.WaitMinutes) is var i and >= 0 ? i : 3);
        PathBox.Text = tb ? "" : o.Path;
        Email.Text = existing?.Email ?? "";
        AccountName.Text = existing?.Name ?? "";
        _autoName = AccountName.Text;
        StepExpander.IsExpanded = existing == null;

        if (tb) LoadProfiles();
    }

    // ───────────────────────── Thunderbird ─────────────────────────

    private void LoadProfiles()
    {
        var profiles = ThunderbirdProfiles.Find();
        NoThunderbird.Visibility = profiles.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        PickPanel.Visibility = profiles.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        var items = profiles.Select(p => new Choice<ThunderbirdProfile>(p.IsDefault ? $"{p.Name} (default)" : p.Name, p)).ToList();
        ProfileChoice.ItemsSource = items;
        var want = _existing?.Local?.ProfilePath;
        var idx = want == null ? 0 : items.FindIndex(c => string.Equals(c.Value.Path, want, StringComparison.OrdinalIgnoreCase));
        ProfileChoice.SelectedIndex = items.Count == 0 ? -1 : Math.Max(0, idx);
    }

    private ThunderbirdProfile? Profile => (ProfileChoice.SelectedItem as Choice<ThunderbirdProfile>)?.Value;
    private ThunderbirdAccount? TbAccount => (AccountChoice.SelectedItem as Choice<ThunderbirdAccount>)?.Value;

    private void Profile_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        var p = Profile;
        var accounts = p == null ? [] : ThunderbirdProfiles.ReadAccounts(p.Path);
        var items = accounts.Select(a => new Choice<ThunderbirdAccount>(a.Describe, a)).ToList();
        AccountChoice.ItemsSource = items;
        var want = _existing?.Local?.ServerKey;
        var idx = want == null ? items.FindIndex(c => !c.Value.IsLocalFolders) : items.FindIndex(c => c.Value.ServerKey == want);
        AccountChoice.SelectedIndex = items.Count == 0 ? -1 : Math.Max(0, idx);
        if (p != null && items.Count == 0) TestResult.Text = "This profile has no mail accounts yet. Add your account in Thunderbird first.";
    }

    private void Account_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        var a = TbAccount;
        if (a == null) return;
        // POP and Local Folders already keep everything on this PC; only IMAP needs Thunderbird's sync settings.
        ManageSettings.IsEnabled = a.IsImap;
        StepExpander.Visibility = a.IsImap ? Visibility.Visible : Visibility.Collapsed;
        if (_existing == null || Email.Text.Length == 0) Email.Text = a.IsLocalFolders ? "" : a.Email;
        if (AccountName.Text.Length == 0 || AccountName.Text == _autoName)
            AccountName.Text = _autoName = a.IsLocalFolders ? "Thunderbird Local Folders" : $"{a.Email} (Thunderbird)";
    }

    private void GetThunderbird_Click(object sender, RoutedEventArgs e) =>
        Process.Start(new ProcessStartInfo("https://www.thunderbird.net/") { UseShellExecute = true });

    private void Refresh_Click(object sender, RoutedEventArgs e) => LoadProfiles();

    // ───────────────────────── MBOX / folder ─────────────────────────

    private void BrowseFolder_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFolderDialog { Title = "Choose a mail folder to import" };
        if (dlg.ShowDialog(this) == true) PathBox.Text = dlg.FolderName;
    }

    private void BrowseFile_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog { Title = "Choose an MBOX file", Filter = "Mail files|*.mbox;*.mbx;*.eml;*.*|All files|*.*" };
        if (dlg.ShowDialog(this) == true) PathBox.Text = dlg.FileName;
    }

    private void Path_TextChanged(object sender, TextChangedEventArgs e)
    {
        var name = PathBox.Text.Length == 0 ? "" : Path.GetFileNameWithoutExtension(PathBox.Text.TrimEnd('\\', '/'));
        if (AccountName.Text.Length == 0 || AccountName.Text == _autoName)
            AccountName.Text = _autoName = name.Length == 0 ? "" : $"Imported: {name}";
    }

    // ───────────────────────── save / check ─────────────────────────

    private Account? Build(out string error)
    {
        error = "";
        var o = new LocalSourceOptions
        {
            StartApp = StartApp.IsChecked == true,
            ManageSettings = ManageSettings.IsChecked == true && ManageSettings.IsEnabled,
            RestartToSync = RestartToSync.IsChecked == true,
            WaitMinutes = WaitOptions[Math.Max(0, WaitChoice.SelectedIndex)],
        };
        if (_kind == ProviderKind.Thunderbird)
        {
            if (Profile is not { } p || TbAccount is not { } a)
            {
                error = "Choose the Thunderbird account to back up.";
                return null;
            }
            o.ProfilePath = p.Path;
            o.ServerKey = a.ServerKey;
            o.Path = a.MailPath;
        }
        else
        {
            o.Path = PathBox.Text.Trim().Trim('"');
            if (!File.Exists(o.Path) && !Directory.Exists(o.Path))
            {
                error = "Choose a file or folder that exists.";
                return null;
            }
        }

        var acct = _existing == null ? new Account() : Clone(_existing);
        acct.Provider = _kind;
        acct.Auth = AuthKind.Password;
        acct.Email = Email.Text.Trim();
        acct.Name = AccountName.Text.Trim().Length > 0 ? AccountName.Text.Trim() : (acct.Email.Length > 0 ? acct.Email : "Imported mail");
        acct.Host = "";
        acct.UserName = "";
        acct.ProtectedSecret = null;
        acct.Local = o;
        return acct;
    }

    private static Account Clone(Account x) => new()
    {
        Id = x.Id, Name = x.Name, Email = x.Email, Provider = x.Provider, Auth = x.Auth, Enabled = x.Enabled,
        ExcludedFolders = x.ExcludedFolders.ToList(), Created = x.Created, LastSuccess = x.LastSuccess, Local = x.Local,
    };

    private async void Test_Click(object sender, RoutedEventArgs e)
    {
        var a = Build(out var error);
        if (a == null) { TestResult.Text = error; return; }
        TestButton.IsEnabled = false;
        TestResult.Text = "Looking…";
        try { TestResult.Text = await Task.Run(() => Describe(a)); }
        finally { TestButton.IsEnabled = true; }
    }

    /// <summary>What a backup of this source would find, in one or two sentences.</summary>
    public static string Describe(Account a)
    {
        var o = a.Local;
        if (o == null) return "This account has no folder to read.";
        if (!File.Exists(o.Path) && !Directory.Exists(o.Path)) return $"{o.Path} was not found.";
        try
        {
            var folders = LocalStore.FindFolders(o.Path);
            var bytes = folders.Sum(f => Math.Max(0, f.Signature().size));
            var empty = folders.Where(f => f.Signature().size <= 0).Select(f => f.Name).ToList();
            var text = $"Found {folders.Count:N0} folder{(folders.Count == 1 ? "" : "s")} with {Format.Bytes(bytes)} of mail.";
            if (a.Provider == ProviderKind.Thunderbird)
            {
                text += o.ProfilePath != null && ThunderbirdControl.IsRunning(o.ProfilePath) ? " Thunderbird is open." : " Thunderbird is closed.";
                if (ThunderbirdControl.FindExe() == null) text += " Thunderbird's program was not found, so MailArch cannot start it.";
                if (empty.Count > 0) text += $" Nothing saved yet for: {string.Join(", ", empty.Take(8))}{(empty.Count > 8 ? "…" : "")}.";
            }
            return text;
        }
        catch (Exception ex)
        {
            return ex.Message;
        }
    }

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        var a = Build(out var error);
        if (a == null) { TestResult.Text = error; return; }
        // Switching accounts or turning management off: take MailArch's settings back out of Thunderbird.
        var old = _existing?.Local;
        if (old?.ProfilePath != null && old.ServerKey != null && (!a.Local!.ManageSettings || old.ServerKey != a.Local.ServerKey || old.ProfilePath != a.Local.ProfilePath))
        {
            try { ThunderbirdControl.RemoveSettings(old.ProfilePath, old.ServerKey); } catch (IOException) { }
        }
        AppHost.Archive.SaveAccount(a);
        Saved = a;
        DialogResult = true;
    }
}
