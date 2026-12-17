using System.Diagnostics;
using System.Text.Json;
using MailArch.Core.Web;

namespace MailArch.Capture;

/// <summary>One saved page.</summary>
internal sealed record PageResult(bool Ok, int Status, byte[]? Mhtml, byte[]? Shot, string? Title, string? FinalUrl, string? Error, bool Permanent);

/// <summary>
/// Microsoft Edge (already in Windows Sandbox), headless, with a throwaway profile, driven over
/// the DevTools protocol. With Tor every request, name lookups included, goes through Tor:
/// the browser is told to look nothing up itself, and has no firewall rule to go anywhere else.
/// </summary>
internal sealed class Browser : IAsyncDisposable
{
    private readonly Process _process;
    private readonly Cdp _cdp;
    private readonly string _profile;

    private Browser(Process p, Cdp cdp, string profile) { _process = p; _cdp = cdp; _profile = profile; }
    private bool _show;

    public static string? FindEdge()
    {
        foreach (var root in new[] { Environment.GetEnvironmentVariable("ProgramFiles(x86)"), Environment.GetEnvironmentVariable("ProgramFiles") })
        {
            if (string.IsNullOrEmpty(root)) continue;
            var p = Path.Combine(root, "Microsoft", "Edge", "Application", "msedge.exe");
            if (File.Exists(p)) return p;
        }
        return null;
    }

    public static async Task<Browser> Start(string exe, bool viaTor, string tempDir, CancellationToken ct, bool show = false)
    {
        var profile = Path.Combine(tempDir, "browser-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(profile);
        var args = new List<string>
        {
            "--remote-debugging-port=0", $"--user-data-dir={profile}",
            "--no-first-run", "--no-default-browser-check", "--disable-sync", "--disable-extensions", "--disable-component-update",
            "--disable-background-networking", "--disable-domain-reliability", "--disable-client-side-phishing-detection",
            "--disable-default-apps", "--disable-breakpad", "--metrics-recording-only", "--no-pings", "--mute-audio",
            "--disable-features=Translate,OptimizationHints,MediaRouter,InterestFeedContentSuggestions,AutofillServerCommunication,msSmartScreenProtection,msEdgeShopping,msImplicitSignin",
            "--force-webrtc-ip-handling-policy=disable_non_proxied_udp", "--webrtc-ip-handling-policy=disable_non_proxied_udp",
            "--disable-quic", "--deny-permission-prompts", "--block-new-web-contents", "--disable-notifications",
            "--hide-scrollbars", "--window-size=1280,900", "--lang=en-US",
        };
        // Shown: each page gets its own window on the sandbox's screen. The windows cover each other, so
        // they must keep working when hidden. Not shown: no windows at all.
        if (show) args.AddRange(["--disable-backgrounding-occluded-windows", "--disable-renderer-backgrounding", "--disable-background-timer-throttling", "--window-position=0,0"]);
        else args.Insert(0, "--headless=new");
        if (viaTor)
        {
            args.Add($"--proxy-server=socks5://127.0.0.1:{Tor.SocksPort}");
            args.Add("--host-resolver-rules=MAP * ~NOTFOUND , EXCLUDE 127.0.0.1"); // never look names up outside Tor
            args.Add("--proxy-bypass-list=<-loopback>");                           // pages cannot reach this machine either
        }
        if (OperatingSystem.IsLinux()) args.Add("--no-sandbox"); // only for testing this tool on Linux
        args.Add("about:blank");

        var psi = new ProcessStartInfo(exe, args) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true, RedirectStandardOutput = true };
        var p = Process.Start(psi) ?? throw new InvalidOperationException("the browser did not start");
        p.BeginErrorReadLine();
        p.BeginOutputReadLine();

        var portFile = Path.Combine(profile, "DevToolsActivePort");
        var deadline = DateTime.UtcNow.AddSeconds(30);
        string[]? lines = null;
        while (DateTime.UtcNow < deadline)
        {
            ct.ThrowIfCancellationRequested();
            if (p.HasExited) throw new InvalidOperationException("the browser stopped on start");
            try { lines = File.Exists(portFile) ? File.ReadAllLines(portFile) : null; } catch (IOException) { }
            if (lines is { Length: >= 2 }) break;
            await Task.Delay(100, ct);
        }
        if (lines is not { Length: >= 2 }) { p.Kill(true); throw new TimeoutException("the browser did not open its control port"); }

        var cdp = await Cdp.Connect(new Uri($"ws://127.0.0.1:{int.Parse(lines[0])}{lines[1]}"), ct);
        await cdp.Send("Browser.setDownloadBehavior", w => w.WriteString("behavior", "deny"));
        return new Browser(p, cdp, profile) { _show = show };
    }

    private static readonly string[] Blocked =
    [
        "*.mp4", "*.webm", "*.m4v", "*.mov", "*.avi", "*.mkv", "*.m3u8", "*.mpd", "*.ts?*", "*.mp3", "*.m4a", "*.ogg", "*.wav", "*.flac",
        "*.zip", "*.exe", "*.msi", "*.dmg", "*.apk", "*.iso", "*.7z", "*.rar",
        "*youtube.com/embed*", "*player.vimeo.com*", "*doubleclick.net*", "*google-analytics.com*", "*googletagmanager.com*",
    ];

    public async Task<PageResult> Capture(string url, CaptureJob job, CancellationToken ct)
    {
        var timeout = TimeSpan.FromSeconds(Math.Clamp(job.PageTimeout, 10, 180));
        var target = (await _cdp.Send("Target.createTarget", w => { w.WriteString("url", "about:blank"); if (_show) w.WriteBoolean("newWindow", true); })).Str("targetId")!;
        var session = (await _cdp.Send("Target.attachToTarget", w => { w.WriteString("targetId", target); w.WriteBoolean("flatten", true); })).Str("sessionId")!;

        var loaded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var idle = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        string? mainFrame = null;
        int status = 0;
        void OnEvent(string method, JsonElement p, string? s)
        {
            if (s != session) return;
            switch (method)
            {
                case "Page.loadEventFired": loaded.TrySetResult(); break;
                case "Page.lifecycleEvent" when p.Str("name") is "networkAlmostIdle" && (mainFrame == null || p.Str("frameId") == mainFrame):
                    idle.TrySetResult(); break;
                case "Network.responseReceived" when p.Str("type") == "Document" && (mainFrame == null || p.Str("frameId") == mainFrame):
                    if (p.TryGetProperty("response", out var r) && r.TryGetProperty("status", out var st)) status = st.GetInt32();
                    break;
            }
        }
        _cdp.Event += OnEvent;
        try
        {
            await _cdp.Send("Page.enable", null, session);
            await _cdp.Send("Network.enable", null, session);
            await _cdp.Send("Page.setLifecycleEventsEnabled", w => w.WriteBoolean("enabled", true), session);
            await _cdp.Send("Network.setBlockedURLs", w => { w.WriteStartArray("urls"); foreach (var b in Blocked) w.WriteStringValue(b); w.WriteEndArray(); }, session);
            await _cdp.Send("Emulation.setDeviceMetricsOverride", w =>
            {
                w.WriteNumber("width", 1280); w.WriteNumber("height", 900); w.WriteNumber("deviceScaleFactor", 1); w.WriteBoolean("mobile", false);
            }, session);

            var nav = await _cdp.Send("Page.navigate", w => w.WriteString("url", url), session, timeout);
            mainFrame = nav.Str("frameId");
            if (nav.Str("errorText") is { Length: > 0 } navError)
                return new PageResult(false, 0, null, null, null, null, navError, false);

            await Task.WhenAny(loaded.Task, Task.Delay(timeout, ct));
            if (!loaded.Task.IsCompleted) return new PageResult(false, status, null, null, null, null, "the page took too long to load", false);
            if (status is 404 or 410) return new PageResult(false, status, null, null, null, null, $"HTTP {status}", true);
            if (status >= 400) return new PageResult(false, status, null, null, null, null, $"HTTP {status}", false);
            await Task.WhenAny(idle.Task, Task.Delay(TimeSpan.FromSeconds(5), ct));

            // Scroll through once so pictures that load on scroll are there, then back to the top.
            await Eval(session, "(async()=>{for(let y=0;y<Math.min(document.body?document.body.scrollHeight:0,20000);y+=800){scrollTo(0,y);await new Promise(r=>setTimeout(r,120));}scrollTo(0,0);})()", awaitPromise: true);
            await Task.Delay(1000, ct);

            var title = (await Eval(session, "document.title")).Str("value");
            var finalUrl = (await Eval(session, "location.href")).Str("value");
            var snapshot = (await _cdp.Send("Page.captureSnapshot", w => w.WriteString("format", "mhtml"), session, TimeSpan.FromSeconds(60))).Str("data") ?? "";
            var mhtml = System.Text.Encoding.UTF8.GetBytes(snapshot);
            if (mhtml.Length > job.MaxPageBytes) return new PageResult(false, status, null, null, title, finalUrl, "the page is too big to keep", true);

            var shot = await Screenshot(session, job.MaxShotBytes);
            return new PageResult(true, status, mhtml, shot, title, finalUrl, null, false);
        }
        catch (Exception e) when (e is TimeoutException or CdpException or IOException)
        {
            return new PageResult(false, status, null, null, null, null, e.Message, false);
        }
        finally
        {
            _cdp.Event -= OnEvent;
            try { await _cdp.Send("Target.closeTarget", w => w.WriteString("targetId", target), null, TimeSpan.FromSeconds(10)); } catch { }
        }
    }

    private async Task<byte[]?> Screenshot(string session, long maxBytes)
    {
        var metrics = await _cdp.Send("Page.getLayoutMetrics", null, session);
        var height = 900.0;
        if (metrics.TryGetProperty("cssContentSize", out var size) && size.TryGetProperty("height", out var h)) height = h.GetDouble();
        foreach (var (maxHeight, quality) in new[] { (6000.0, 60), (3000.0, 45), (1500.0, 40) })
        {
            var clipHeight = Math.Clamp(height, 100, maxHeight);
            var r = await _cdp.Send("Page.captureScreenshot", w =>
            {
                w.WriteString("format", "jpeg");
                w.WriteNumber("quality", quality);
                w.WriteBoolean("captureBeyondViewport", true);
                w.WriteStartObject("clip");
                w.WriteNumber("x", 0); w.WriteNumber("y", 0); w.WriteNumber("width", 1280); w.WriteNumber("height", clipHeight); w.WriteNumber("scale", 1);
                w.WriteEndObject();
            }, session, TimeSpan.FromSeconds(60));
            var data = Convert.FromBase64String(r.Str("data") ?? "");
            if (data.Length <= maxBytes && data.Length > 0) return data;
        }
        return null;
    }

    private async Task<JsonElement> Eval(string session, string expression, bool awaitPromise = false)
    {
        try
        {
            var r = await _cdp.Send("Runtime.evaluate", w =>
            {
                w.WriteString("expression", expression);
                w.WriteBoolean("returnByValue", true);
                w.WriteBoolean("awaitPromise", awaitPromise);
                w.WriteNumber("timeout", 15000);
            }, session, TimeSpan.FromSeconds(20));
            return r.TryGetProperty("result", out var v) ? v : default;
        }
        catch (Exception e) when (e is TimeoutException or CdpException) { return default; }
    }

    public async ValueTask DisposeAsync()
    {
        try { await _cdp.Send("Browser.close", null, null, TimeSpan.FromSeconds(5)); } catch { }
        await _cdp.DisposeAsync();
        try { if (!_process.WaitForExit(5000)) _process.Kill(true); } catch { }
        _process.Dispose();
        try { Directory.Delete(_profile, true); } catch { }
    }
}
