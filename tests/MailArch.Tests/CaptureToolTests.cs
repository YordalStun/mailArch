using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;
using MailArch.Core.Web;

namespace MailArch.Tests;

/// <summary>
/// Runs the real capture tool against a small local web server, with a real Chromium, and
/// imports what it saved through the same hostile-input checks the app uses. Windows Sandbox,
/// the firewall and Tor are not part of this (they only exist on Windows); --test-local turns
/// them off and allows local addresses, which the tool otherwise refuses.
/// </summary>
public sealed class CaptureToolTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "mailarch-cap-" + Guid.NewGuid().ToString("N"));
    private readonly HttpListener _server = new();
    private readonly string _base;
    private int _hits;

    public CaptureToolTests()
    {
        Directory.CreateDirectory(Path.Combine(_root, "job"));
        Directory.CreateDirectory(Path.Combine(_root, "out"));
        var port = Random.Shared.Next(20000, 60000);
        _base = $"http://127.0.0.1:{port}/";
        _server.Prefixes.Add(_base);
        _server.Start();
        _ = Task.Run(Serve);
    }

    public void Dispose()
    {
        _server.Close();
        try { Directory.Delete(_root, true); } catch { }
    }

    private static byte[] Asset(string name) => File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Assets", name));

    private async Task Serve()
    {
        while (_server.IsListening)
        {
            HttpListenerContext c;
            try { c = await _server.GetContextAsync(); } catch { return; }
            Interlocked.Increment(ref _hits);
            var (status, type, body) = c.Request.Url!.AbsolutePath switch
            {
                "/page" => (200, "text/html", Encoding.UTF8.GetBytes("""
                    <!doctype html><html><head><title>Spring sale</title><link rel="stylesheet" href="/site.css"></head>
                    <body><h1 id="h">Hello from the page</h1><img src="/red.png" width="80"><p><a href="/next">Next page</a></p>
                    <script>document.getElementById('h').insertAdjacentHTML('afterend','<p id="js">Added by script</p>');</script>
                    </body></html>
                    """)),
                "/site.css" => (200, "text/css", Encoding.UTF8.GetBytes("body{font-family:sans-serif;background:#fff url(/red.png) repeat-x}")),
                "/red.png" => (200, "image/png", Asset("red.png")),
                "/photo.jpg" => (200, "image/jpeg", Asset("photo-large.jpg")),
                "/moved.png" => (302, "", []),
                "/fake.png" => (200, "image/png", Encoding.UTF8.GetBytes("<svg onload=alert(1)>")),
                "/huge.png" => (200, "image/png", new byte[6 * 1024 * 1024]),
                _ => (404, "text/plain", Encoding.UTF8.GetBytes("not here")),
            };
            c.Response.StatusCode = status;
            if (status == 302) c.Response.RedirectLocation = _base + "red.png";
            if (type.Length > 0) c.Response.ContentType = type;
            try
            {
                await c.Response.OutputStream.WriteAsync(body);
                c.Response.Close();
            }
            catch (HttpListenerException) { }
        }
    }

    private static string? FindBrowser()
    {
        var env = Environment.GetEnvironmentVariable("MAILARCH_TEST_BROWSER");
        if (env != null && File.Exists(env)) return env;
        if (File.Exists("/opt/pw-browsers/chromium")) return "/opt/pw-browsers/chromium";
        foreach (var root in new[] { Environment.GetEnvironmentVariable("PLAYWRIGHT_BROWSERS_PATH"), Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".cache", "ms-playwright") })
        {
            if (root == null || !Directory.Exists(root)) continue;
            var found = Directory.GetFiles(root, "chrome", SearchOption.AllDirectories).FirstOrDefault(f => f.Contains("chrome-linux"));
            if (found != null) return found;
        }
        return null;
    }

    private static string ToolPath()
    {
        var config = AppContext.BaseDirectory.Contains($"{Path.DirectorySeparatorChar}Debug{Path.DirectorySeparatorChar}") ? "Debug" : "Release";
        return Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "src", "MailArch.Capture", "bin", config, "net10.0", "MailArch.Capture.dll"));
    }

    [SkippableTheory]
    [InlineData(false)]
    [InlineData(true)] // pages shown in browser windows: needs a screen (xvfb-run on Linux)
    public void The_capture_tool_saves_pages_and_pictures_that_then_pass_the_import_checks(bool show)
    {
        var browser = FindBrowser();
        Skip.If(browser == null && Environment.GetEnvironmentVariable("MAILARCH_REQUIRE_BROWSER") != "1", "no Chromium here");
        Skip.If(show && OperatingSystem.IsLinux() && string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DISPLAY")), "no screen to show pages on");
        Assert.NotNull(browser);
        Assert.True(File.Exists(ToolPath()), ToolPath());

        var items = new List<CaptureItem>
        {
            new(1, 11, _base + "red.png", WebKind.Image),
            new(2, 12, _base + "photo.jpg", WebKind.Image),
            new(3, 13, _base + "moved.png", WebKind.Image),
            new(4, 14, _base + "fake.png", WebKind.Image),
            new(5, 15, _base + "missing.png", WebKind.Image),
            new(6, 16, _base + "huge.png", WebKind.Image),
            new(7, 17, _base + "page", WebKind.Page),
            new(8, 18, _base + "gone", WebKind.Page),
        };
        var job = new CaptureJob
        {
            Connection = CaptureConnection.Direct, PageTimeout = 30, ShowPages = show,
            Items = items.Select(i => new CaptureJobItem { N = i.N, Url = i.Url, Kind = i.Kind }).ToList(),
        };
        File.WriteAllText(Path.Combine(_root, "job", CaptureProtocol.JobFile), JsonSerializer.Serialize(job, CaptureProtocol.Json));

        var psi = new ProcessStartInfo("dotnet", [ToolPath(), "--job", Path.Combine(_root, "job"), "--out", Path.Combine(_root, "out"), "--test-local", "--browser", browser!])
        {
            RedirectStandardOutput = true, RedirectStandardError = true,
        };
        using var p = Process.Start(psi)!;
        var stdout = p.StandardOutput.ReadToEndAsync();
        var stderr = p.StandardError.ReadToEndAsync();
        Assert.True(p.WaitForExit(180_000), "the capture tool did not finish");
        var log = stdout.Result + stderr.Result;
        Assert.True(p.ExitCode == 0, log);

        var r = WebImport.Import(Path.Combine(_root, "out"), items);
        Assert.True(r.Rejected.Count == 0, string.Join("\n", r.Rejected) + "\n" + log);
        Assert.Empty(r.Missing);
        Assert.Null(r.Done!.Error);
        Assert.Contains("Test run: no network checks", r.Done.Checks!);

        ImportedItem Get(int n) => r.Items.Single(i => i.Item.N == n);
        Assert.Equal(Asset("red.png"), Get(1).Content);
        Assert.Equal(Asset("photo-large.jpg"), Get(2).Content);
        Assert.Equal("image/jpeg", Get(2).ContentType);
        Assert.Equal(Asset("red.png"), Get(3).Content); // followed the redirect
        Assert.False(Get(4).Ok);                          // an SVG pretending to be a PNG
        Assert.True(Get(4).Permanent);
        Assert.False(Get(5).Ok);
        Assert.True(Get(5).Permanent);                    // 404: not tried again
        Assert.False(Get(6).Ok);                          // over the size limit

        var page = Get(7);
        Assert.True(page.Ok, page.Error + "\n" + log);
        Assert.Equal("Spring sale", page.Title);
        var html = Encoding.UTF8.GetString(page.Content!);
        Assert.Contains("Hello from the page", html);
        Assert.Contains("Added by script", html);           // saved as the browser showed it
        Assert.DoesNotContain("insertAdjacentHTML", html);  // but the script itself is gone
        Assert.Contains("data:image/png;base64,", html);    // the picture is inside the page
        Assert.Contains($"href=\"{_base}next\"", html);
        Assert.NotNull(page.Shot);
        Assert.Equal("image/jpeg", Sniff.Image(page.Shot!)?.mime);
        WebImportTests.AssertInert(html);

        Assert.False(Get(8).Ok);
        Assert.True(Get(8).Permanent);
    }
}
