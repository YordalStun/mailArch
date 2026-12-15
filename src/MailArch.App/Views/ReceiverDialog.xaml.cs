using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using MailArch.App.Services;
using MailArch.Core;
using MailArch.Sync.Receiver;
using MimeKit;

namespace MailArch.App.Views;

/// <summary>Adds or edits an account that collects one address from the Cloudflare forward receiver.</summary>
public partial class ReceiverDialog : Window
{
    private const string HowToForward =
        "Gmail: Settings > See all settings > Forwarding and POP/IMAP > Add a forwarding address. Gmail sends a confirmation " +
        "code to the new address first: click Show the latest message above to read it, and enter it in Gmail. Then choose " +
        "Forward a copy. Gmail does not forward spam.\n\n" +
        "Outlook.com: Settings > Mail > Rules > Add new rule. Condition: Apply to all messages. Action: Forward as attachment " +
        "(best: MailArch unwraps the original) or Redirect to. Avoid plain Forward to, which only sends a quoted copy. " +
        "Settings > Mail > Forwarding also works and keeps the original.\n\n" +
        "iCloud: icloud.com > Mail > Settings > Forward my email to.\n\n" +
        "Yahoo: automatic forwarding needs a paid Yahoo Mail Plus plan.\n\n" +
        "Work accounts (Microsoft 365, Google Workspace): your administrator may block forwarding outside the company.\n\n" +
        "Forwarding only sends new incoming mail from the day you turn it on, not older mail, sent mail or folders.";

    private readonly Account? _existing;
    private readonly ObservableCollection<SourceRow> _sources = new();
    private string _autoName = "";
    private DispatcherTimer? _setupWatch;

    public Account? Saved { get; private set; }

    public ReceiverDialog(Account? existing)
    {
        InitializeComponent();
        Icon = AppIcon.WindowIcon;
        _existing = existing;
        Title = existing == null ? "Add a forwarded address" : $"Edit {existing.Name}";
        HowToText.Text = HowToForward;
        HowTo.IsExpanded = existing == null;

        var o = existing?.Receiver ?? new ReceiverOptions();
        UnwrapChoice.SelectedIndex = (int)o.Unwrap;
        KeepOnReceiver.IsChecked = o.KeepOnReceiver;
        FolderPerSource.IsChecked = o.FolderPerSource;
        AddNewSources.IsChecked = o.AddNewSources;
        foreach (var src in o.AllSources()) _sources.Add(new SourceRow(src));
        SourcesGrid.ItemsSource = _sources;

        // Reuse the receiver of this or another receiver account, so a second address needs no setup.
        var source = existing ?? AppHost.Archive.GetAccounts().LastOrDefault(a => a.Provider == ProviderKind.ForwardReceiver);
        if (source != null)
        {
            Url.Text = source.Host;
            if (source.ProtectedSecret != null)
                try { Token.Password = AppHost.Protector.Unprotect(source.ProtectedSecret); } catch { /* another Windows user's secret */ }
            SetupHint.Text = "Your receiver is set up. Run the setup again only to repair it; it makes a new token, which MailArch gives to all your receiver accounts.";
        }
        Address.Text = existing?.Email ?? "";
        AccountName.Text = existing?.Name ?? "";
        _autoName = AccountName.Text;
        Closed += (_, _) => _setupWatch?.Stop();
    }

    private void Address_TextChanged(object sender, TextChangedEventArgs e)
    {
        var a = Address.Text.Trim();
        if (AccountName.Text.Length == 0 || AccountName.Text == _autoName)
            AccountName.Text = _autoName = a.Length == 0 ? "" : $"Forwarded to {a}";
    }

    private ReceiverClient? Client(out string error)
    {
        error = "";
        if (Url.Text.Trim().Length == 0 || Token.Password.Trim().Length == 0)
        {
            error = "Enter the receiver address and token, or click Set up on Cloudflare.";
            return null;
        }
        try { return new ReceiverClient(Url.Text, Token.Password, AppHost.Http); }
        catch (Exception ex) { error = ex.Message; return null; }
    }

    // ───────────────────────── setup ─────────────────────────

    private static string SetupDir => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MailArch", "cloudflare-receiver");
    private static string ResultFile => Path.Combine(SetupDir, "result.json");

    /// <summary>Writes the receiver's files (bundled in MailArch) out and runs setup.ps1 in its own window.</summary>
    private void Setup_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Directory.CreateDirectory(SetupDir);
            var asm = typeof(ReceiverDialog).Assembly;
            foreach (var name in new[] { "worker.js", "wrangler.toml", "setup.ps1", "package.json" })
            {
                using var s = asm.GetManifestResourceStream("receiver/" + name)
                              ?? throw new FileNotFoundException("Missing bundled file " + name);
                using var f = File.Create(Path.Combine(SetupDir, name));
                s.CopyTo(f);
            }
            if (File.Exists(ResultFile)) File.Delete(ResultFile);

            var psi = new ProcessStartInfo("powershell.exe") { UseShellExecute = true, WorkingDirectory = SetupDir };
            psi.ArgumentList.Add("-NoProfile");
            psi.ArgumentList.Add("-ExecutionPolicy");
            psi.ArgumentList.Add("Bypass");
            psi.ArgumentList.Add("-File");
            psi.ArgumentList.Add(Path.Combine(SetupDir, "setup.ps1"));
            psi.ArgumentList.Add("-OutFile");
            psi.ArgumentList.Add(ResultFile);
            Process.Start(psi);
        }
        catch (Exception ex)
        {
            SetupStatus.Text = "Could not start the setup: " + ex.Message;
            return;
        }

        SetupButton.IsEnabled = false;
        SetupStatus.Text = "Follow the setup window. This fills in by itself when it is done.";
        var started = DateTime.UtcNow;
        _setupWatch = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        _setupWatch.Tick += (_, _) =>
        {
            if (File.Exists(ResultFile) && TryReadResult(out var url, out var token))
            {
                _setupWatch.Stop();
                Url.Text = url;
                Token.Password = token;
                try { File.Delete(ResultFile); } catch (IOException) { } // it holds the token; MailArch keeps it encrypted instead
                SetupButton.IsEnabled = true;
                SetupStatus.Text = "Receiver ready. Finish the Email Routing step the setup window describes, then enter an address below.";
                Connect_Click(this, new RoutedEventArgs());
            }
            else if (DateTime.UtcNow - started > TimeSpan.FromMinutes(30))
            {
                _setupWatch.Stop();
                SetupButton.IsEnabled = true;
                SetupStatus.Text = "The setup did not finish. Run it again, or enter the address and token it showed.";
            }
        };
        _setupWatch.Start();
    }

    private static bool TryReadResult(out string url, out string token)
    {
        url = token = "";
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(ResultFile));
            url = doc.RootElement.GetProperty("url").GetString() ?? "";
            token = doc.RootElement.GetProperty("token").GetString() ?? "";
            return url.Length > 0 && token.Length > 0;
        }
        catch (Exception) { return false; } // still being written
    }

    // ───────────────────────── checking ─────────────────────────

    private async void Connect_Click(object sender, RoutedEventArgs e)
    {
        var c = Client(out var error);
        if (c == null) { ConnectResult.Text = error; return; }
        ConnectResult.Text = "Connecting…";
        Seen.Children.Clear();
        try
        {
            var info = await c.InfoAsync(CancellationToken.None);
            ConnectResult.Text = info.Addresses.Count == 0
                ? "Connected. No mail has arrived yet. Send a test email to any address at your domain."
                : "Connected. Mail is waiting for these addresses (click one to use it):";
            foreach (var a in info.Addresses)
            {
                var b = new Button { Content = $"{a.Address} ({a.Count:N0})", Margin = new Thickness(0, 4, 6, 0), Padding = new Thickness(8, 2, 8, 2), Tag = a.Address };
                b.Click += (_, _) => Address.Text = (string)b.Tag;
                Seen.Children.Add(b);
            }
        }
        catch (Exception ex)
        {
            ConnectResult.Text = ex.Message;
        }
    }

    private void OpenPage_Click(object sender, RoutedEventArgs e)
    {
        try { Process.Start(new ProcessStartInfo(ReceiverClient.Normalize(Url.Text).AbsoluteUri) { UseShellExecute = true }); }
        catch (Exception ex) { ConnectResult.Text = ex.Message; }
    }

    /// <summary>Shows the newest message for the address, decoded, to read a forwarding confirmation code.</summary>
    private async void Latest_Click(object sender, RoutedEventArgs e)
    {
        var c = Client(out var error);
        if (c == null) { TestResult.Text = error; return; }
        var address = Address.Text.Trim();
        try
        {
            var items = await c.ListAsync(address.Length > 0 ? address : null, CancellationToken.None);
            var last = items.LastOrDefault();
            if (last == null)
            {
                TestResult.Text = address.Length > 0 ? $"Nothing has arrived for {address} yet." : "Nothing has arrived yet.";
                return;
            }
            var raw = await c.GetRawAsync(last.Key, CancellationToken.None);
            if (raw == null)
            {
                TestResult.Text = "That message was removed a moment ago; try again in a minute.";
                return;
            }
            var m = MimeMessage.Load(new MemoryStream(raw));
            var text = $"To: {last.To}\nFrom: {m.From}\nDate: {m.Date:f}\nSubject: {m.Subject}\n\n{m.TextBody ?? Core.Storage.MessageText.HtmlToText(m.HtmlBody ?? "")}";
            new TextWindow("Latest message for " + (last.To ?? "the receiver"), text) { Owner = this }.Show();
        }
        catch (Exception ex)
        {
            TestResult.Text = ex.Message;
        }
    }

    private async void Test_Click(object sender, RoutedEventArgs e)
    {
        var a = Build(out var error);
        if (a == null) { TestResult.Text = error; return; }
        TestButton.IsEnabled = false;
        TestResult.Text = "Testing…";
        try { TestResult.Text = await AccountDialog.TestAsync(a); }
        finally { TestButton.IsEnabled = true; }
    }

    // ───────────────────────── mailboxes ─────────────────────────

    /// <summary>Reads the mail waiting for this address and lists the mailboxes it came through, with a suggested way to handle each.</summary>
    private async void FindSources_Click(object sender, RoutedEventArgs e)
    {
        var c = Client(out var error);
        if (c == null) { SourcesResult.Text = error; return; }
        var address = Address.Text.Trim().ToLowerInvariant();
        if (address.Length == 0) { SourcesResult.Text = "Enter the address this account collects first (step 2)."; return; }
        SourcesResult.Text = "Looking at the waiting mail…";
        try
        {
            var items = await c.ListAsync(address, CancellationToken.None);
            var found = new Dictionary<string, (int count, int wrapped)>();
            var known = new ReceiverOptions { Sources = _sources.Select(r => r.ToSource()).ToList() };
            foreach (var item in items.TakeLast(40)) // newest 40 are plenty, and keep Cloudflare's free reads low
            {
                var raw = await c.GetRawAsync(item.Key, CancellationToken.None);
                if (raw == null) continue;
                var r = ForwardClassifier.Classify(raw, known, item.From, address);
                var mailbox = r.Mailbox ?? (r.Kind != ForwardKind.Original ? r.ForwardedBy : null);
                if (mailbox == null) continue;
                var (n, w) = found.GetValueOrDefault(mailbox);
                found[mailbox] = (n + 1, w + (r.Kind == ForwardKind.Unwrapped ? 1 : 0));
            }
            var added = 0;
            foreach (var (mailbox, (count, wrapped)) in found)
            {
                if (_sources.Any(s => string.Equals(s.Address.Trim(), mailbox, StringComparison.OrdinalIgnoreCase))) continue;
                _sources.Add(new SourceRow(new ForwardSource { Address = mailbox, Style = ForwardStyle.Auto }));
                added++;
            }
            SourcesResult.Text = items.Count == 0
                ? "No mail is waiting for this address yet. Set up forwarding (step 4), send yourself a test email, then try again."
                : found.Count == 0
                    ? $"Looked at {Math.Min(items.Count, 40)} message(s) but none says which mailbox forwarded it. Add your mailboxes with Add."
                    : $"Found {found.Count} mailbox(es), {added} new: " + string.Join(", ", found.Select(f =>
                        $"{f.Key} ({f.Value.count} message{(f.Value.count == 1 ? "" : "s")}{(f.Value.wrapped > 0 ? $", {f.Value.wrapped} forwarded as attachment" : "")})")) + ".";
        }
        catch (Exception ex)
        {
            SourcesResult.Text = ex.Message;
        }
    }

    private void AddSource_Click(object sender, RoutedEventArgs e)
    {
        var row = new SourceRow(new ForwardSource());
        _sources.Add(row);
        SourcesGrid.SelectedItem = row;
        SourcesGrid.CurrentCell = new DataGridCellInfo(row, SourcesGrid.Columns[0]);
        SourcesGrid.Focus();
        SourcesGrid.BeginEdit();
    }

    private void RemoveSource_Click(object sender, RoutedEventArgs e)
    {
        if (SourcesGrid.SelectedItem is SourceRow row) _sources.Remove(row);
    }

    /// <summary>An editable row of the mailbox list.</summary>
    public sealed class SourceRow : INotifyPropertyChanged
    {
        private string _address, _name;
        private int _style;

        public SourceRow(ForwardSource s)
        {
            _address = s.Address;
            _name = s.Name;
            _style = (int)s.Style;
        }

        public string Address { get => _address; set { _address = value; Changed(nameof(Address)); } }
        public string Name { get => _name; set { _name = value; Changed(nameof(Name)); } }
        public int StyleIndex { get => _style; set { _style = value; Changed(nameof(StyleIndex)); } }

        public ForwardSource ToSource() => new() { Address = Address.Trim().ToLowerInvariant(), Name = Name.Trim(), Style = (ForwardStyle)Math.Max(0, StyleIndex) };

        public event PropertyChangedEventHandler? PropertyChanged;
        private void Changed(string p) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(p));
    }

    // ───────────────────────── saving ─────────────────────────

    private Account? Build(out string error)
    {
        error = "";
        if (Client(out error) == null) return null;
        var address = Address.Text.Trim().ToLowerInvariant();
        if (!MailboxAddress.TryParse(address, out var parsed) || !parsed.Address.Contains('@'))
        {
            error = "Enter the address at your domain that this account collects, like gmail@yourdomain.com.";
            return null;
        }
        var acct = _existing == null ? new Account() : new Account
        {
            Id = _existing.Id, Created = _existing.Created, LastSuccess = _existing.LastSuccess, Enabled = _existing.Enabled,
            ExcludedFolders = _existing.ExcludedFolders.ToList(),
        };
        acct.Provider = ProviderKind.ForwardReceiver;
        acct.Auth = AuthKind.Password;
        acct.Email = address;
        acct.Name = AccountName.Text.Trim().Length > 0 ? AccountName.Text.Trim() : address;
        acct.Host = ReceiverClient.Normalize(Url.Text).AbsoluteUri.TrimEnd('/');
        acct.UserName = address;
        acct.ProtectedSecret = AppHost.Protector.Protect(Token.Password.Trim());
        SourcesGrid.CommitEdit(DataGridEditingUnit.Row, true);
        var sources = new List<ForwardSource>();
        foreach (var row in _sources)
        {
            var addr = row.Address.Trim().ToLowerInvariant();
            if (addr.Length == 0) continue;
            if (!MailboxAddress.TryParse(addr, out var pa) || !pa.Address.Contains('@'))
            {
                error = $"\"{row.Address}\" in the mailbox list is not an email address.";
                return null;
            }
            if (addr == address)
            {
                error = "The mailbox list holds the mailboxes that forward here, not this address itself.";
                return null;
            }
            if (sources.Any(x => x.Address == addr)) continue;
            sources.Add(new ForwardSource { Address = addr, Name = row.Name.Trim(), Style = (ForwardStyle)Math.Max(0, row.StyleIndex) });
        }
        acct.Receiver = new ReceiverOptions
        {
            Sources = sources,
            Unwrap = (UnwrapMode)Math.Max(0, UnwrapChoice.SelectedIndex),
            FolderPerSource = FolderPerSource.IsChecked == true,
            AddNewSources = AddNewSources.IsChecked == true,
            KeepOnReceiver = KeepOnReceiver.IsChecked == true,
        };
        return acct;
    }

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        var a = Build(out var error);
        if (a == null) { TestResult.Text = error; return; }
        var others = AppHost.Archive.GetAccounts().Where(x => x.Provider == ProviderKind.ForwardReceiver && x.Id != a.Id).ToList();
        if (others.Any(x => string.Equals(x.Email, a.Email, StringComparison.OrdinalIgnoreCase)))
        {
            TestResult.Text = $"Another account already collects {a.Email}.";
            return;
        }
        AppHost.Archive.SaveAccount(a);
        // The receiver has one token: a new one (after running setup again) goes to every account using it.
        foreach (var o in others.Where(x => string.Equals(x.Host, a.Host, StringComparison.OrdinalIgnoreCase)))
        {
            o.ProtectedSecret = a.ProtectedSecret;
            AppHost.Archive.SaveAccount(o);
            AppHost.Credentials.Forget(o.Id);
        }
        Saved = a;
        DialogResult = true;
    }
}
