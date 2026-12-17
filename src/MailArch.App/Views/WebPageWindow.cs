using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using MailArch.App.Services;
using MailArch.Core.Storage;
using MailArch.Core.Web;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;

namespace MailArch.App.Views;

/// <summary>What happens when a link in an email (or in a saved page) is clicked.</summary>
public static class Links
{
    /// <summary>Offers the saved copy, if there is one, or the live page.</summary>
    public static void Open(string url, Window? owner)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var u) || u.Scheme is not ("http" or "https" or "mailto")) return;
        var saved = u.Scheme == "mailto" ? null : AppHost.Archive.GetWebByUrl(u.AbsoluteUri);
        if (saved is not { Status: WebStatus.Saved, Kind: WebKind.Page, BlobHash: not null })
        {
            OpenLive(u);
            return;
        }
        var choice = new LinkChoiceWindow(u, saved) { Owner = owner };
        if (choice.ShowDialog() != true) return;
        if (choice.Saved) new WebPageWindow(saved) { Owner = owner }.Show();
        else OpenLive(u);
    }

    public static void OpenLive(Uri u) => Process.Start(new ProcessStartInfo(u.AbsoluteUri) { UseShellExecute = true });
}

/// <summary>"Saved copy or live page?"</summary>
public sealed class LinkChoiceWindow : Window
{
    public bool Saved { get; private set; }

    public LinkChoiceWindow(Uri url, WebEntry saved)
    {
        Title = "MailArch: open link";
        Icon = AppIcon.WindowIcon;
        SizeToContent = SizeToContent.WidthAndHeight;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        var when = saved.Captured?.LocalDateTime.ToString("d MMMM yyyy") ?? "earlier";
        var panel = new StackPanel { Margin = new Thickness(20), MaxWidth = 520 };
        panel.Children.Add(new TextBlock { Text = saved.Title ?? url.Host, FontSize = 16, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap });
        panel.Children.Add(new TextBlock { Text = url.AbsoluteUri, Opacity = 0.7, Margin = new Thickness(0, 4, 0, 14), TextTrimming = TextTrimming.CharacterEllipsis });
        panel.Children.Add(new TextBlock { Text = $"A copy of this page was saved on {when}. Open the saved copy as it was then, or the page as it is now?", TextWrapping = TextWrapping.Wrap });
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 18, 0, 0) };
        var savedButton = new Button { Content = $"Saved copy ({when})", IsDefault = true, Style = (Style)Application.Current.FindResource("AccentButtonStyle") };
        savedButton.Click += (_, _) => { Saved = true; DialogResult = true; };
        var live = new Button { Content = "Live page", Margin = new Thickness(8, 0, 0, 0) };
        live.Click += (_, _) => { Saved = false; DialogResult = true; };
        var cancel = new Button { Content = "Cancel", IsCancel = true, Margin = new Thickness(8, 0, 0, 0) };
        buttons.Children.Add(savedButton);
        buttons.Children.Add(live);
        buttons.Children.Add(cancel);
        panel.Children.Add(buttons);
        Content = panel;
    }
}

/// <summary>
/// Shows a saved page. It was cleaned when it was saved (no scripts, nothing that loads from
/// anywhere); this window locks it down again: scripts off, a strict security policy, every
/// request answered here (anything not part of the page is refused), no navigation, downloads,
/// pop-ups or permissions. Links offer the saved copy or live page, like links in an email.
/// </summary>
public sealed class WebPageWindow : Window
{
    private const string Origin = "https://mailarch.saved";
    private const string Csp = "default-src 'none'; img-src data: " + Origin + "; font-src data:; style-src 'unsafe-inline'; form-action 'none'; base-uri 'none'";
    private readonly WebEntry _entry;
    private readonly WebView2 _web = new();
    private bool _picture;

    public WebPageWindow(WebEntry entry)
    {
        _entry = entry;
        Title = "Saved copy: " + (entry.Title ?? entry.Url);
        Icon = AppIcon.WindowIcon;
        Width = 1100;
        Height = 800;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;

        var bar = new DockPanel { Margin = new Thickness(12, 8, 12, 8) };
        var live = new Button { Content = "Open live page", Margin = new Thickness(8, 0, 0, 0) };
        live.Click += (_, _) => { if (Uri.TryCreate(entry.Url, UriKind.Absolute, out var u)) Links.OpenLive(u); };
        var toggle = new Button { Content = "Picture of the page", IsEnabled = entry.ShotHash != null };
        toggle.Click += (_, _) =>
        {
            _picture = !_picture;
            toggle.Content = _picture ? "Saved page" : "Picture of the page";
            _web.CoreWebView2?.Navigate(Origin + (_picture ? "/picture" : "/page"));
        };
        DockPanel.SetDock(live, Dock.Right);
        DockPanel.SetDock(toggle, Dock.Right);
        bar.Children.Add(live);
        bar.Children.Add(toggle);
        bar.Children.Add(new TextBlock
        {
            Text = $"Saved {entry.Captured?.LocalDateTime:f} from {entry.Url}",
            VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis, Opacity = 0.8,
        });
        var root = new DockPanel();
        DockPanel.SetDock(bar, Dock.Top);
        root.Children.Add(bar);
        root.Children.Add(_web);
        Content = root;
        Loaded += async (_, _) => await InitAsync();
    }

    private async Task InitAsync()
    {
        try
        {
            var dataDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MailArch", "WebView2");
            var env = await CoreWebView2Environment.CreateAsync(null, dataDir);
            await _web.EnsureCoreWebView2Async(env);
        }
        catch (Exception)
        {
            Content = new TextBlock { Text = "Saved pages need the Microsoft Edge WebView2 Runtime.", Margin = new Thickness(20) };
            return;
        }
        var core = _web.CoreWebView2;
        core.Settings.IsScriptEnabled = false;
        core.Settings.AreDevToolsEnabled = false;
        core.Settings.AreDefaultScriptDialogsEnabled = false;
        core.Settings.IsWebMessageEnabled = false;
        core.Settings.IsPasswordAutosaveEnabled = false;
        core.Settings.IsGeneralAutofillEnabled = false;
        core.Settings.AreDefaultContextMenusEnabled = false;
        core.AddWebResourceRequestedFilter("*", CoreWebView2WebResourceContext.All); // every request, from anywhere, is answered here
        core.WebResourceRequested += OnRequest;
        core.NavigationStarting += (_, a) =>
        {
            if (a.Uri.StartsWith(Origin + "/", StringComparison.OrdinalIgnoreCase)) return;
            a.Cancel = true;
            Links.Open(a.Uri, this);
        };
        core.NewWindowRequested += (_, a) => { a.Handled = true; Links.Open(a.Uri, this); };
        core.DownloadStarting += (_, a) => a.Cancel = true;
        core.PermissionRequested += (_, a) => a.State = CoreWebView2PermissionState.Deny;
        core.Navigate(Origin + "/page");
    }

    private void OnRequest(object? sender, CoreWebView2WebResourceRequestedEventArgs e)
    {
        var env = _web.CoreWebView2.Environment;
        var headers = $"Content-Security-Policy: {Csp}\r\nX-Content-Type-Options: nosniff\r\nReferrer-Policy: no-referrer";
        try
        {
            var uri = new Uri(e.Request.Uri);
            if (uri.GetLeftPart(UriPartial.Authority).Equals(Origin, StringComparison.OrdinalIgnoreCase))
            {
                if (uri.AbsolutePath == "/page" && _entry.BlobHash != null)
                {
                    var html = AppHost.Archive.ReadWebContent(_entry.BlobHash);
                    e.Response = env.CreateWebResourceResponse(new MemoryStream(html), 200, "OK", "Content-Type: text/html; charset=utf-8\r\n" + headers);
                    return;
                }
                if (uri.AbsolutePath == "/picture" && _entry.ShotHash != null)
                {
                    var page = "<!DOCTYPE html><html><head><meta charset=utf-8><style>body{margin:0;background:#888}img{display:block;margin:0 auto;max-width:100%}</style></head><body><img src=\"/shot\"></body></html>";
                    e.Response = env.CreateWebResourceResponse(new MemoryStream(System.Text.Encoding.UTF8.GetBytes(page)), 200, "OK", "Content-Type: text/html; charset=utf-8\r\n" + headers);
                    return;
                }
                if (uri.AbsolutePath == "/shot" && _entry.ShotHash != null)
                {
                    var shot = AppHost.Archive.ReadWebContent(_entry.ShotHash);
                    var type = Sniff.Image(shot)?.mime;
                    if (type is "image/jpeg" or "image/png")
                    {
                        e.Response = env.CreateWebResourceResponse(new MemoryStream(shot), 200, "OK", $"Content-Type: {type}\r\n" + headers);
                        return;
                    }
                }
            }
        }
        catch (Exception) { /* fall through to a refusal */ }
        e.Response = env.CreateWebResourceResponse(null, 403, "Forbidden", headers);
    }
}
