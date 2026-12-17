using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using MailArch.App.Services;
using MailArch.Core;
using MailArch.Core.Export;
using MailArch.Core.Storage;
using MailArch.Core.Viewer;
using MailArch.Core.Web;
using Microsoft.Web.WebView2.Core;
using Microsoft.Win32;
using MimeKit;

namespace MailArch.App.Views;

public sealed class AccountNode
{
    public string Name { get; init; } = "";
    public long? AccountId { get; init; }
    public List<FolderNode> Folders { get; init; } = new();
}

public sealed class FolderNode
{
    public long? AccountId { get; init; }
    public long? FolderId { get; init; }
    public string Name { get; init; } = "";
    public string Glyph { get; init; } = "";
    public int Count { get; init; }
    public string CountText => Count > 0 ? Count.ToString("N0") : "";

    public static string GlyphFor(FolderRole r) => r switch
    {
        FolderRole.Inbox => "",
        FolderRole.Sent => "",
        FolderRole.Drafts => "",
        FolderRole.Junk => "",
        FolderRole.Trash => "",
        FolderRole.Archive => "",
        FolderRole.All => "",
        FolderRole.Flagged => "",
        FolderRole.Important => "",
        _ => "",
    };
}

public sealed class MessageItem(MessageSummary m) : Observable
{
    private bool _checked;
    public MessageSummary Summary { get; } = m;
    public bool IsChecked { get => _checked; set => Set(ref _checked, value); }
    public string Who => string.IsNullOrEmpty(Summary.FromName) ? Summary.FromAddress : Summary.FromName;
    public string When => Format.ListDate(Summary.Date);
    public string Subject => string.IsNullOrWhiteSpace(Summary.Subject) ? "(no subject)" : Summary.Subject;
    public string Snippet => Summary.Snippet;
    public bool HasAttachments => Summary.AttachmentCount > 0;
    public bool DeletedOnServer => Summary.DeletedOnServer;
    public string ArchiveText => Summary.FullyArchived ? "Fully archived" : "Just mail";
    public string ArchiveTip => Summary.FullyArchived
        ? "The email and every picture and linked page in it are saved."
        : "The email is saved. Its pictures and linked pages are not all saved yet.";
    public bool FullyArchived => Summary.FullyArchived;
    public FontWeight Weight => Summary.Flags.HasFlag(MailFlags.Seen) ? FontWeights.Normal : FontWeights.SemiBold;
}

public sealed class AttachmentItem
{
    public required AttachmentInfo Info { get; init; }
    public string Name => Info.FileName;
    public string SizeText => Format.Bytes(Info.Size);
    public string Ext
    {
        get
        {
            var e = Path.GetExtension(Info.FileName).TrimStart('.').ToUpperInvariant();
            return e.Length is > 0 and <= 4 ? e : "FILE";
        }
    }
    public Brush Color => Ext switch
    {
        "PDF" => Brush("#C42B1C"),
        "JPG" or "JPEG" or "PNG" or "GIF" or "HEIC" or "WEBP" => Brush("#0F7B0F"),
        "DOC" or "DOCX" => Brush("#185ABD"),
        "XLS" or "XLSX" or "CSV" => Brush("#107C41"),
        "PPT" or "PPTX" => Brush("#C43E1C"),
        "ZIP" or "7Z" or "RAR" => Brush("#8E562E"),
        "ICS" => Brush("#0F6CBD"),
        _ => Brush("#5F6368"),
    };
    private static Brush Brush(string hex) => (Brush)new BrushConverter().ConvertFromString(hex)!;
}

public partial class MailView : UserControl, IActivatable
{
    private const int PageSize = 500;
    private readonly ObservableCollection<MessageItem> _items = new();
    private readonly DispatcherTimer _searchDelay = new() { Interval = TimeSpan.FromMilliseconds(300) };
    private FolderNode? _folder;
    private bool _allSelected;
    private bool _loading;
    private bool _hasMore;
    private int _loadVersion;
    private MessageItem? _current;
    private MimeMessage? _currentMime;
    private PreviewDocument? _currentDoc;
    private Dictionary<string, WebEntry> _currentWeb = [];
    private bool _allowImages;
    private Task? _webReady;

    public MailView()
    {
        InitializeComponent();
        Messages.ItemsSource = _items;
        _searchDelay.Tick += (_, _) => { _searchDelay.Stop(); _ = LoadAsync(reset: true); };
        AppHost.ArchiveChanged += OnArchiveChanged;
        LoadTree();
    }

    public void Activated() => LoadTree();

    private void OnArchiveChanged()
    {
        LoadTree();
        if (_items.Count <= PageSize && !_allSelected) _ = LoadAsync(reset: true, keepSelection: true);
    }

    // ───────────── folders ─────────────

    private void LoadTree()
    {
        var accounts = AppHost.Archive.GetAccounts();
        var folders = AppHost.Archive.GetFolders();
        var total = folders.Sum(f => f.MessageCount);
        var nodes = new List<object>
        {
            new FolderNode { Name = "All mail", Glyph = "", Count = 0 },
        };
        foreach (var a in accounts)
        {
            nodes.Add(new AccountNode
            {
                Name = a.Name,
                AccountId = a.Id,
                Folders = folders.Where(f => f.AccountId == a.Id)
                    .Select(f => new FolderNode { AccountId = a.Id, FolderId = f.Id, Name = f.Path.Replace("/", " / "), Glyph = FolderNode.GlyphFor(f.Role), Count = f.MessageCount })
                    .ToList(),
            });
        }
        var keep = _folder;
        Folders.ItemsSource = nodes;
        if (keep == null)
        {
            _folder = (FolderNode)nodes[0];
            _ = LoadAsync(reset: true);
        }
        else
        {
            _folder = nodes.OfType<AccountNode>().SelectMany(a => a.Folders).FirstOrDefault(f => f.FolderId == keep.FolderId) ?? (FolderNode)nodes[0];
        }
        if (accounts.Count == 0)
        {
            ListEmpty.Text = "No accounts yet.\nAdd one under Accounts and run a backup.";
            ListEmpty.Visibility = Visibility.Visible;
        }
    }

    private void Folders_SelectedItemChanged(object sender, RoutedPropertyChangedEventArgs<object> e)
    {
        switch (e.NewValue)
        {
            case FolderNode f:
                _folder = f;
                break;
            case AccountNode a:
                _folder = new FolderNode { AccountId = a.AccountId, Name = a.Name };
                break;
            default:
                return;
        }
        _allSelected = false;
        _ = LoadAsync(reset: true);
    }

    // ───────────── list ─────────────

    private MessageQuery CurrentQuery(int offset, int limit) => new()
    {
        AccountId = _folder?.FolderId == null ? _folder?.AccountId : null,
        FolderId = _folder?.FolderId,
        Search = SearchBox.Text,
        Offset = offset,
        Limit = limit,
    };

    private async Task LoadAsync(bool reset, bool keepSelection = false)
    {
        if (_loading && !reset) return;
        _loading = true;
        var version = ++_loadVersion;
        var offset = reset ? 0 : _items.Count;
        var q = CurrentQuery(offset, PageSize + 1);
        var keepId = keepSelection ? _current?.Summary.Id : null;
        List<MessageSummary> page;
        try
        {
            page = await Task.Run(() => AppHost.Archive.Query(q));
        }
        catch (Exception ex)
        {
            ListStatus.Text = "Search failed: " + ex.Message;
            _loading = false;
            return;
        }
        if (version != _loadVersion) return; // a newer search started
        _hasMore = page.Count > PageSize;
        if (_hasMore) page.RemoveAt(page.Count - 1);
        if (reset)
        {
            var checkedIds = keepSelection ? _items.Where(i => i.IsChecked).Select(i => i.Summary.Id).ToHashSet() : new HashSet<long>();
            _items.Clear();
            foreach (var m in page) _items.Add(new MessageItem(m) { IsChecked = _allSelected || checkedIds.Contains(m.Id) });
            if (keepId != null) Messages.SelectedItem = _items.FirstOrDefault(i => i.Summary.Id == keepId);
        }
        else
        {
            foreach (var m in page) _items.Add(new MessageItem(m) { IsChecked = _allSelected });
        }
        _loading = false;
        ListEmpty.Visibility = _items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        if (_items.Count == 0)
            ListEmpty.Text = string.IsNullOrWhiteSpace(SearchBox.Text) ? "This folder is empty." : "Nothing matches your search.";
        ListStatus.Text = _hasMore ? $"Showing the newest {_items.Count:N0}. Scroll for more." : $"{_items.Count:N0} messages";
        UpdateSelectionBar();
    }

    private void Messages_ScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        if (_hasMore && !_loading && e.VerticalOffset + e.ViewportHeight >= e.ExtentHeight - 20)
            _ = LoadAsync(reset: false);
    }

    private void SearchBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        SearchHint.Visibility = SearchBox.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        _allSelected = false;
        _searchDelay.Stop();
        _searchDelay.Start();
    }

    private void Messages_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Space && Messages.SelectedItem is MessageItem m)
        {
            m.IsChecked = !m.IsChecked;
            _allSelected = false;
            UpdateSelectionBar();
            e.Handled = true;
        }
    }

    private void Check_Click(object sender, RoutedEventArgs e)
    {
        _allSelected = _allSelected && _items.All(i => i.IsChecked);
        UpdateSelectionBar();
    }

    private void SelectAll_Click(object sender, RoutedEventArgs e)
    {
        _allSelected = true;
        foreach (var i in _items) i.IsChecked = true;
        UpdateSelectionBar();
    }

    private void ClearSelection_Click(object sender, RoutedEventArgs e)
    {
        _allSelected = false;
        foreach (var i in _items) i.IsChecked = false;
        UpdateSelectionBar();
    }

    private void UpdateSelectionBar()
    {
        var n = _items.Count(i => i.IsChecked);
        SelectionBar.Visibility = n > 0 ? Visibility.Visible : Visibility.Collapsed;
        SelectionText.Text = _allSelected && _hasMore ? "All matching messages selected" : $"{n:N0} selected";
    }

    /// <summary>What an export applies to: the checked messages, every match when all are selected, or the open message.</summary>
    private async Task<List<MessageSummary>> ExportTargetsAsync()
    {
        if (_allSelected && _hasMore)
        {
            var q = CurrentQuery(0, int.MaxValue);
            return await Task.Run(() => AppHost.Archive.Query(q));
        }
        var picked = _items.Where(i => i.IsChecked).Select(i => i.Summary).ToList();
        if (picked.Count == 0 && _current != null) picked.Add(_current.Summary);
        return picked;
    }

    // ───────────── export ─────────────

    private void ExportButton_Click(object sender, RoutedEventArgs e)
    {
        ExportButton.ContextMenu.PlacementTarget = ExportButton;
        ExportButton.ContextMenu.IsOpen = true;
    }

    private void ExportZip_Click(object sender, RoutedEventArgs e) => _ = ExportAsync(ExportFormat.Zip);
    private void ExportMbox_Click(object sender, RoutedEventArgs e) => _ = ExportAsync(ExportFormat.Mbox);
    private void ExportEml_Click(object sender, RoutedEventArgs e) => _ = ExportAsync(ExportFormat.EmlFiles);
    private void ExportAttachments_Click(object sender, RoutedEventArgs e) => _ = ExportAsync(ExportFormat.AttachmentsOnly);

    private async Task ExportAsync(ExportFormat format)
    {
        var targets = await ExportTargetsAsync();
        if (targets.Count == 0)
        {
            ListStatus.Text = "Tick some messages first, or open one.";
            return;
        }
        var stamp = DateTime.Now.ToString("yyyy-MM-dd");
        string? target;
        if (format is ExportFormat.Zip or ExportFormat.Mbox)
        {
            var ext = format == ExportFormat.Zip ? "zip" : "mbox";
            var dlg = new SaveFileDialog
            {
                FileName = $"MailArch export {stamp}.{ext}",
                Filter = format == ExportFormat.Zip ? "ZIP archive|*.zip" : "MBOX mailbox|*.mbox",
            };
            target = dlg.ShowDialog() == true ? dlg.FileName : null;
        }
        else
        {
            var dlg = new OpenFolderDialog { Title = format == ExportFormat.AttachmentsOnly ? "Save attachments to" : "Save .eml files to" };
            target = dlg.ShowDialog() == true ? dlg.FolderName : null;
        }
        if (target == null) return;

        var progress = new Progress<(int done, int total)>(p => ListStatus.Text = $"Exporting {p.done:N0} of {p.total:N0}…");
        try
        {
            var n = await AppHost.Exporter.ExportAsync(targets, format, target, progress);
            ListStatus.Text = format == ExportFormat.AttachmentsOnly
                ? $"Saved {n:N0} attachments from {targets.Count:N0} messages."
                : $"Exported {n:N0} messages.";
            Process.Start(new ProcessStartInfo("explorer.exe", File.Exists(target) ? $"/select,\"{target}\"" : $"\"{target}\"") { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            ListStatus.Text = "Export failed: " + ex.Message;
        }
    }

    // ───────────── preview ─────────────

    private async void Messages_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (Messages.SelectedItem is not MessageItem item) return;
        _current = item;
        _allowImages = AppHost.Settings.LoadRemoteImages;
        var id = item.Summary.Id;
        try
        {
            var (mime, atts, locs, web) = await Task.Run(() =>
            {
                var raw = AppHost.Archive.GetRawMessage(id);
                return (MimeMessage.Load(new MemoryStream(raw)), AppHost.Archive.GetAttachments(id), AppHost.Archive.GetLocations(id),
                        AppHost.Archive.GetWebForMessage(id));
            });
            if (_current?.Summary.Id != id) return;
            _currentMime = mime;
            _currentWeb = web.Values.Where(w => w is { Status: WebStatus.Saved, Kind: WebKind.Image, BlobHash: not null }).ToDictionary(w => w.Url);
            ShowHeader(item.Summary, mime, atts, locs);
            await RenderAsync();
        }
        catch (Exception ex)
        {
            PreviewEmpty.Text = "This message could not be opened: " + ex.Message;
            Preview.Visibility = Visibility.Collapsed;
            PreviewEmpty.Visibility = Visibility.Visible;
        }
    }

    private void ShowHeader(MessageSummary s, MimeMessage m, List<AttachmentInfo> atts, List<(string account, string folder, bool deleted)> locs)
    {
        PreviewEmpty.Visibility = Visibility.Collapsed;
        Preview.Visibility = Visibility.Visible;
        PSubject.Text = string.IsNullOrWhiteSpace(m.Subject) ? "(no subject)" : m.Subject;
        PMeta.Children.Clear();
        PMeta.RowDefinitions.Clear();
        var rows = new List<(string, string)>
        {
            ("From", m.From.ToString()),
            ("To", m.To.ToString()),
        };
        if (m.Cc.Count > 0) rows.Add(("Cc", m.Cc.ToString()));
        rows.Add(("Date", m.Date == DateTimeOffset.MinValue ? "" : m.Date.LocalDateTime.ToString("f")));
        rows.Add(("Folder", string.Join(", ", locs.Select(l => $"{l.account} / {l.folder}" + (l.deleted ? " (deleted on server)" : "")))));
        for (var i = 0; i < rows.Count; i++)
        {
            PMeta.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var label = new TextBlock { Text = rows[i].Item1, Margin = new Thickness(0, 1, 14, 1), Style = (Style)FindResource("Subtle"), FontSize = 13.5 };
            var value = new TextBlock { Text = rows[i].Item2, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 1, 0, 1) };
            Grid.SetRow(label, i);
            Grid.SetRow(value, i);
            Grid.SetColumn(value, 1);
            PMeta.Children.Add(label);
            PMeta.Children.Add(value);
        }
        PStore.Text = $"Archived {s.ArchivedAt.LocalDateTime:g}. {Format.Bytes(s.Size)} original, {Format.Bytes(Math.Max(s.StoredSize, 1))} on disk" +
                      (s.StoredSize == 0 ? " (shared with another copy)." : ".");
        var files = atts.Where(a => !a.IsInline).Select(a => new AttachmentItem { Info = a }).ToList();
        PAttachments.ItemsSource = files;
        SaveAllButton.Visibility = files.Count > 1 ? Visibility.Visible : Visibility.Collapsed;
    }

    private async Task InitWebAsync()
    {
        try
        {
            var dataDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MailArch", "WebView2");
            var env = await CoreWebView2Environment.CreateAsync(null, dataDir);
            await Web.EnsureCoreWebView2Async(env);
            var core = Web.CoreWebView2;
            core.Settings.IsScriptEnabled = false;
            core.Settings.AreDevToolsEnabled = false;
            core.Settings.AreDefaultScriptDialogsEnabled = false;
            core.Settings.IsWebMessageEnabled = false;
            core.Settings.IsPasswordAutosaveEnabled = false;
            core.Settings.IsGeneralAutofillEnabled = false;
            core.AddWebResourceRequestedFilter(PreviewBuilder.Origin + "/*", CoreWebView2WebResourceContext.All);
            core.WebResourceRequested += OnWebResource;
            core.NavigationStarting += (_, a) =>
            {
                if (a.Uri.StartsWith(PreviewBuilder.Origin, StringComparison.OrdinalIgnoreCase)) return;
                a.Cancel = true;
                Links.Open(a.Uri, Window.GetWindow(this)); // offers the saved copy, if there is one
            };
            core.NewWindowRequested += (_, a) =>
            {
                a.Handled = true;
                Links.Open(a.Uri, Window.GetWindow(this));
            };
            core.DownloadStarting += (_, a) => a.Cancel = true;
        }
        catch (Exception)
        {
            // WebView2 runtime missing: show plain text instead.
            Web.Visibility = Visibility.Collapsed;
            FallbackText.Visibility = Visibility.Visible;
        }
    }


    private async Task RenderAsync()
    {
        if (_currentMime == null) return;
        var saved = _currentWeb;
        _currentDoc = PreviewBuilder.Build(_currentMime, _allowImages,
            url => WebLinks.Normalize(url) is { } u && saved.TryGetValue(u, out var w) ? w.Id : null);
        ImagesBar.Visibility = _currentDoc.BlockedRemoteImages > 0 ? Visibility.Visible : Visibility.Collapsed;
        ImagesText.Text = $"{_currentDoc.BlockedRemoteImages} remote image{(_currentDoc.BlockedRemoteImages == 1 ? " was" : "s were")} blocked to protect your privacy.";
        _webReady ??= InitWebAsync(); // created once the preview pane is visible
        await _webReady;
        if (Web.CoreWebView2 != null)
            Web.CoreWebView2.Navigate($"{PreviewBuilder.Origin}/message?{_current?.Summary.Id}-{(_allowImages ? 1 : 0)}");
        else
            FallbackText.Text = _currentMime.TextBody ?? MessageText.HtmlToText(_currentMime.HtmlBody ?? "");
    }

    private void OnWebResource(object? sender, CoreWebView2WebResourceRequestedEventArgs e)
    {
        var env = Web.CoreWebView2.Environment;
        var uri = new Uri(e.Request.Uri);
        if (uri.AbsolutePath == "/message" && _currentDoc != null)
        {
            var bytes = System.Text.Encoding.UTF8.GetBytes(_currentDoc.Html);
            e.Response = env.CreateWebResourceResponse(new MemoryStream(bytes), 200, "OK", "Content-Type: text/html; charset=utf-8");
            return;
        }
        if (uri.AbsolutePath.StartsWith("/web/") && long.TryParse(uri.AbsolutePath[5..], out var webId)
            && _currentWeb.Values.FirstOrDefault(w => w.Id == webId) is { BlobHash: { } hash })
        {
            // A picture saved with this email. Served only if its bytes are a picture type we allow.
            var bytes = AppHost.Archive.ReadWebContent(hash);
            if (Sniff.Image(bytes)?.mime is { } type)
            {
                e.Response = env.CreateWebResourceResponse(new MemoryStream(bytes), 200, "OK", $"Content-Type: {type}\r\nX-Content-Type-Options: nosniff");
                return;
            }
        }
        if (uri.AbsolutePath.StartsWith("/cid/") && _currentMime != null)
        {
            var cid = Uri.UnescapeDataString(uri.AbsolutePath[5..]);
            var part = PreviewBuilder.FindByContentId(_currentMime, cid);
            if (part?.Content != null)
            {
                var ms = new MemoryStream();
                part.Content.DecodeTo(ms);
                ms.Position = 0;
                e.Response = env.CreateWebResourceResponse(ms, 200, "OK", $"Content-Type: {part.ContentType.MimeType}");
                return;
            }
        }
        e.Response = env.CreateWebResourceResponse(null, 404, "Not Found", "");
    }

    private async void LoadImages_Click(object sender, RoutedEventArgs e)
    {
        _allowImages = true;
        await RenderAsync();
    }

    // ───────────── single message actions ─────────────

    private void SaveEml_Click(object sender, RoutedEventArgs e)
    {
        if (_current == null) return;
        var dlg = new SaveFileDialog { FileName = Exporter.FileNameFor(_current.Summary), Filter = "Email message|*.eml" };
        if (dlg.ShowDialog() == true) AppHost.Exporter.SaveEml(_current.Summary.Id, dlg.FileName);
    }

    private async void SavePdf_Click(object sender, RoutedEventArgs e)
    {
        if (_current == null || Web.CoreWebView2 == null) return;
        var dlg = new SaveFileDialog { FileName = Path.ChangeExtension(Exporter.FileNameFor(_current.Summary), ".pdf"), Filter = "PDF|*.pdf" };
        if (dlg.ShowDialog() != true) return;
        var ok = await Web.CoreWebView2.PrintToPdfAsync(dlg.FileName);
        if (!ok) MessageBox.Show("The PDF could not be saved.", "MailArch");
    }

    private void SaveAll_Click(object sender, RoutedEventArgs e)
    {
        if (_current == null) return;
        var dlg = new OpenFolderDialog { Title = "Save attachments to" };
        if (dlg.ShowDialog() != true) return;
        AppHost.Exporter.ExportAttachments([_current.Summary], dlg.FolderName, null, default);
        Process.Start(new ProcessStartInfo("explorer.exe", $"\"{dlg.FolderName}\"") { UseShellExecute = true });
    }

    private void SaveAttachment_Click(object sender, RoutedEventArgs e)
    {
        if (((FrameworkElement)sender).Tag is not AttachmentItem a) return;
        var dlg = new SaveFileDialog { FileName = Exporter.Safe(a.Name) };
        if (dlg.ShowDialog() == true) AppHost.Exporter.SaveAttachment(a.Info.MessageId, a.Info.Index, dlg.FileName);
    }

    private void OpenAttachment_Click(object sender, RoutedEventArgs e)
    {
        if (((FrameworkElement)sender).Tag is not AttachmentItem a) return;
        var dir = Path.Combine(Path.GetTempPath(), "MailArch", Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, Exporter.Safe(a.Name));
        AppHost.Exporter.SaveAttachment(a.Info.MessageId, a.Info.Index, path);
        // Mark it as coming from the internet so Windows warns before running anything risky.
        try { File.WriteAllText(path + ":Zone.Identifier", "[ZoneTransfer]\r\nZoneId=3\r\n"); } catch { }
        Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
    }

    private void Headers_Click(object sender, RoutedEventArgs e)
    {
        if (_currentMime == null) return;
        using var ms = new MemoryStream();
        _currentMime.Headers.WriteTo(ms);
        new TextWindow("Headers", System.Text.Encoding.UTF8.GetString(ms.ToArray())) { Owner = Window.GetWindow(this) }.Show();
    }

    private void Source_Click(object sender, RoutedEventArgs e)
    {
        if (_current == null) return;
        var raw = AppHost.Archive.GetRawMessage(_current.Summary.Id);
        var text = System.Text.Encoding.UTF8.GetString(raw, 0, Math.Min(raw.Length, 5 * 1024 * 1024));
        if (raw.Length > 5 * 1024 * 1024) text += "\n\n[Source shortened to 5 MB. Save as .eml for the full message.]";
        new TextWindow("Source", text) { Owner = Window.GetWindow(this) }.Show();
    }
}
