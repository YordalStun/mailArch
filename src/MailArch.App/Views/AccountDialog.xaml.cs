using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Navigation;
using MailArch.App.Services;
using MailArch.Core;
using MailArch.Sync;

namespace MailArch.App.Views;

public partial class AccountDialog : Window
{
    private readonly ProviderPreset _preset;
    private readonly Account? _existing;
    private readonly List<AuthKind> _auths;
    private string? _refreshToken;
    private string? _signedInClientId;
    private string? _accessToken;
    private string _autoName = "";

    public Account? Saved { get; private set; }

    private const string GoogleHelp =
        "1. Open console.cloud.google.com and create a project.\n" +
        "2. Under APIs & Services, enable the Gmail API.\n" +
        "3. OAuth consent screen: choose External, fill in the app name and your email.\n" +
        "   Set Publishing status to In production. While it is in Testing, Google ends the sign-in after 7 days.\n" +
        "   Google will show an \"unverified app\" warning when you sign in; that is expected for your own app.\n" +
        "4. Credentials > Create credentials > OAuth client ID > Desktop app.\n" +
        "5. Paste the client ID and client secret below.\n\n" +
        "Simpler alternative: choose App password above.";

    private const string MicrosoftHelp =
        "1. Open portal.azure.com > Microsoft Entra ID > App registrations > New registration.\n" +
        "2. Supported account types: accounts in any organizational directory and personal Microsoft accounts.\n" +
        "3. Redirect URI: platform \"Public client/native (mobile & desktop)\", value http://localhost\n" +
        "4. API permissions > Add > APIs my organization uses > Office 365 Exchange Online > Delegated:\n" +
        "   IMAP.AccessAsUser.All and POP.AccessAsUser.All.\n" +
        "5. Authentication: turn on \"Allow public client flows\".\n" +
        "6. Paste the Application (client) ID below. No secret is needed.";

    public AccountDialog(ProviderPreset preset, Account? existing)
    {
        InitializeComponent();
        Icon = AppIcon.WindowIcon;
        _preset = preset;
        _existing = existing;
        Title = existing == null ? $"Add {preset.DisplayName}" : $"Edit {existing.Name}";
        Heading.Text = existing == null ? $"Add {preset.DisplayName}" : existing.Name;
        Help.Text = preset.Help;
        if (preset.AppPasswordUrl != null)
        {
            HelpLink.NavigateUri = new Uri(preset.AppPasswordUrl);
            HelpLinkText.Text = preset.Kind == ProviderKind.ProtonBridge ? "Get Proton Mail Bridge" : "Create an app password";
        }
        else HelpLinkLine.Visibility = Visibility.Collapsed;

        _auths = preset.AuthOptions.ToList();
        if (existing != null && !_auths.Contains(existing.Auth)) _auths.Insert(0, existing.Auth);
        AuthChoice.ItemsSource = _auths.Select(AuthText).ToList();
        AuthChoice.SelectedIndex = existing != null ? _auths.IndexOf(existing.Auth) : 0;
        AuthLabel.Visibility = AuthChoice.Visibility = _auths.Count > 1 ? Visibility.Visible : Visibility.Collapsed;

        Host.Text = existing?.Host ?? preset.Host;
        Port.Text = (existing?.Port ?? preset.Port).ToString();
        SecurityChoice.SelectedIndex = (int)(existing?.Security ?? preset.Security);
        ServerExpander.IsExpanded = string.IsNullOrEmpty(Host.Text);

        if (existing != null)
        {
            Email.Text = existing.Email;
            AccountName.Text = existing.Name;
            UserName.Text = existing.UserName;
            ClientId.Text = existing.OAuthClientId ?? "";
            ClientSecret.Text = existing.OAuthClientSecret ?? "";
            KeepPassword.Visibility = Visibility.Visible;
            SignInStatus.Text = existing.ProtectedSecret != null ? "Signed in. Sign in again only if backups say the sign-in expired." : "";
        }
        if (preset.Kind == ProviderKind.ProtonBridge)
            PasswordLabel.Text = "Bridge password (shown in Proton Mail Bridge)";
        UpdateAuthPanels();
    }

    private string AuthText(AuthKind k) => k switch
    {
        AuthKind.OAuthGoogle => "Sign in with Google",
        AuthKind.OAuthMicrosoft => "Sign in with Microsoft",
        _ => _preset.Kind == ProviderKind.ProtonBridge ? "Bridge password" : "App password",
    };

    private AuthKind SelectedAuth => AuthChoice.SelectedIndex >= 0 ? _auths[AuthChoice.SelectedIndex] : AuthKind.Password;

    private void UpdateAuthPanels()
    {
        var oauth = SelectedAuth != AuthKind.Password;
        PasswordPanel.Visibility = oauth ? Visibility.Collapsed : Visibility.Visible;
        OAuthPanel.Visibility = oauth ? Visibility.Visible : Visibility.Collapsed;
        if (!oauth) return;
        var google = SelectedAuth == AuthKind.OAuthGoogle;
        SignInButton.Content = google ? "Sign in with Google" : "Sign in with Microsoft";
        var builtIn = !google && BuiltInOAuth.MicrosoftClientId != null;
        OAuthHelp.Text = builtIn
            ? "Optional. MailArch has its own Microsoft client ID, so you can just sign in. Only fill this in to use an app registration of your own (steps below).\n\n" + MicrosoftHelp
            : google ? GoogleHelp : MicrosoftHelp;
        ClientExpander.Header = builtIn ? "Advanced: use your own client ID" : "Your OAuth client ID (one-time setup)";
        ClientSecretLabel.Visibility = ClientSecret.Visibility = google ? Visibility.Visible : Visibility.Collapsed;
        if (ClientId.Text.Length == 0)
        {
            ClientId.Text = (google ? AppHost.Settings.GoogleClientId : AppHost.Settings.MicrosoftClientId) ?? "";
            if (google) ClientSecret.Text = AppHost.Settings.GoogleClientSecret ?? "";
        }
        // An account signed in with the built-in ID shows an empty box, not the ID.
        if (builtIn && ClientId.Text == BuiltInOAuth.MicrosoftClientId) ClientId.Text = "";
        ClientExpander.IsExpanded = ClientId.Text.Length == 0 && !builtIn;
    }

    private void AuthChoice_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (IsLoaded || PasswordPanel != null) UpdateAuthPanels();
    }

    private void Email_TextChanged(object sender, TextChangedEventArgs e)
    {
        var email = Email.Text.Trim();
        if (AccountName.Text.Length == 0 || AccountName.Text == _autoName)
        {
            _autoName = email.Length > 0 ? $"{_preset.DisplayName.Split(' ')[0]} ({email})" : "";
            AccountName.Text = _autoName;
        }
        if (_existing == null && (UserName.Text.Length == 0 || email.StartsWith(UserName.Text, StringComparison.OrdinalIgnoreCase)))
            UserName.Text = email;
    }

    private void HelpLink_RequestNavigate(object sender, RequestNavigateEventArgs e)
    {
        Process.Start(new ProcessStartInfo(e.Uri.AbsoluteUri) { UseShellExecute = true });
        e.Handled = true;
    }

    private Account? Build(out string? error)
    {
        error = null;
        var email = Email.Text.Trim();
        if (!email.Contains('@')) { error = "Enter the full email address."; return null; }
        if (string.IsNullOrWhiteSpace(Host.Text)) { error = "Enter the server name under Server settings."; ServerExpander.IsExpanded = true; return null; }
        if (!int.TryParse(Port.Text, out var port) || port is < 1 or > 65535) { error = "The port must be a number like 993."; ServerExpander.IsExpanded = true; return null; }
        var security = (Security)Math.Max(0, SecurityChoice.SelectedIndex);
        if (security == Security.None && !Connect.IsLoopback(Host.Text.Trim()))
        {
            error = "Unencrypted connections are only allowed to this PC (Proton Mail Bridge). Choose SSL/TLS or STARTTLS.";
            return null;
        }

        var a = _existing != null ? Clone(_existing) : new Account { Provider = _preset.Kind };
        a.Email = email;
        a.Name = string.IsNullOrWhiteSpace(AccountName.Text) ? email : AccountName.Text.Trim();
        a.Host = Host.Text.Trim();
        a.Port = port;
        a.Security = security;
        a.Auth = SelectedAuth;
        if (a.Auth == AuthKind.Password)
        {
            a.UserName = string.IsNullOrWhiteSpace(UserName.Text) ? email : UserName.Text.Trim();
            if (Password.Password.Length > 0) a.ProtectedSecret = AppHost.Protector.Protect(Password.Password);
            else if (_existing?.Auth != AuthKind.Password) a.ProtectedSecret = null;
            a.OAuthClientId = a.OAuthClientSecret = null;
        }
        else
        {
            a.UserName = email;
            // A refresh token only works with the client ID it was issued to.
            a.OAuthClientId = _refreshToken != null ? _signedInClientId
                : _existing?.Auth == a.Auth && !string.IsNullOrEmpty(_existing.OAuthClientId) ? _existing.OAuthClientId
                : EffectiveClientId();
            a.OAuthClientSecret = ClientSecret.Visibility == Visibility.Visible && ClientSecret.Text.Trim().Length > 0 ? ClientSecret.Text.Trim() : null;
            if (_refreshToken != null) a.ProtectedSecret = AppHost.Protector.Protect(_refreshToken);
            else if (_existing?.Auth != a.Auth) a.ProtectedSecret = null;
        }
        if (a.ProtectedSecret == null)
        {
            error = a.Auth == AuthKind.Password ? "Enter the password." : "Click the sign-in button first.";
            return null;
        }
        return a;
    }

    private static Account Clone(Account x) => new()
    {
        Id = x.Id, Name = x.Name, Email = x.Email, Provider = x.Provider, Auth = x.Auth, Host = x.Host, Port = x.Port,
        Security = x.Security, UserName = x.UserName, ProtectedSecret = x.ProtectedSecret, OAuthClientId = x.OAuthClientId,
        OAuthClientSecret = x.OAuthClientSecret, Enabled = x.Enabled, ExcludedFolders = x.ExcludedFolders.ToList(),
        Created = x.Created, LastSuccess = x.LastSuccess,
    };

    /// <summary>The client ID typed in, else the built-in Microsoft one for Microsoft sign-in.</summary>
    private string EffectiveClientId()
    {
        var typed = ClientId.Text.Trim();
        if (typed.Length > 0) return typed;
        return SelectedAuth == AuthKind.OAuthMicrosoft ? BuiltInOAuth.MicrosoftClientId ?? "" : "";
    }

    private async void SignIn_Click(object sender, RoutedEventArgs e)
    {
        var clientId = EffectiveClientId();
        if (clientId.Length == 0)
        {
            ClientExpander.IsExpanded = true;
            SignInStatus.Text = "Paste your client ID first (steps above).";
            return;
        }
        SignInButton.IsEnabled = false;
        SignInStatus.Text = "Finish signing in in your browser…";
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(5));
            var google = SelectedAuth == AuthKind.OAuthGoogle;
            var secret = google && ClientSecret.Text.Trim().Length > 0 ? ClientSecret.Text.Trim() : null;
            var tokens = await AppHost.OAuth.SignInAsync(OAuthEndpoints.For(SelectedAuth), clientId, secret, Email.Text.Trim(),
                uri => { Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true }); return Task.CompletedTask; }, cts.Token);
            if (string.IsNullOrEmpty(tokens.RefreshToken))
                throw new InvalidOperationException("The provider did not return a long-lived sign-in. Remove MailArch's access in your account settings and try again.");
            _refreshToken = tokens.RefreshToken;
            _signedInClientId = clientId;
            _accessToken = tokens.AccessToken;
            SignInStatus.Text = "Signed in. Click Save.";
            if (google) { AppHost.Settings.GoogleClientId = clientId; AppHost.Settings.GoogleClientSecret = secret; }
            else AppHost.Settings.MicrosoftClientId = ClientId.Text.Trim().Length > 0 ? clientId : null;
            AppHost.SaveSettings();
            Activate();
        }
        catch (OperationCanceledException)
        {
            SignInStatus.Text = "Sign-in timed out. Try again.";
        }
        catch (Exception ex)
        {
            SignInStatus.Text = "Sign-in failed: " + ex.Message;
        }
        finally
        {
            SignInButton.IsEnabled = true;
        }
    }

    private async void Test_Click(object sender, RoutedEventArgs e)
    {
        var a = Build(out var error);
        if (a == null) { TestResult.Text = error; return; }
        TestButton.IsEnabled = false;
        TestResult.Text = "Connecting…";
        try
        {
            MailCredentials creds = a.Auth == AuthKind.Password
                ? new MailCredentials(a.UserName, Password.Password.Length > 0 ? Password.Password : AppHost.Protector.Unprotect(a.ProtectedSecret!), false)
                : _accessToken != null ? new MailCredentials(a.Email, _accessToken, true)
                : await AppHost.Credentials.GetAsync(a, CancellationToken.None);
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(45));
            TestResult.Text = await Connect.TestAsync(a, creds, cts.Token);
        }
        catch (Exception ex)
        {
            TestResult.Text = Explain(a, ex);
        }
        finally
        {
            TestButton.IsEnabled = true;
        }
    }

    public static async Task<string> TestAsync(Account a)
    {
        if (a.Provider.IsLocal()) return await Task.Run(() => LocalSourceDialog.Describe(a));
        try
        {
            var creds = await AppHost.Credentials.GetAsync(a, CancellationToken.None);
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(45));
            return await Connect.TestAsync(a, creds, cts.Token);
        }
        catch (Exception ex)
        {
            return Explain(a, ex);
        }
    }

    private static string Explain(Account a, Exception ex) => ex switch
    {
        System.Net.Sockets.SocketException when a.Provider == ProviderKind.ProtonBridge => "Could not reach Proton Mail Bridge. Make sure it is running.",
        System.Net.Sockets.SocketException => $"Could not reach {a.Host}:{a.Port}. Check the server name, port and your internet connection.",
        OperationCanceledException => "The server did not answer in time.",
        _ => ex.Message,
    };

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        var a = Build(out var error);
        if (a == null) { TestResult.Text = error; return; }
        AppHost.Archive.SaveAccount(a);
        Saved = a;
        DialogResult = true;
    }
}
