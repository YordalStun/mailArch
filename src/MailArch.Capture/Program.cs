using System.Diagnostics;
using System.Text.Json;
using MailArch.Capture;
using MailArch.Core.Web;

// MailArch capture tool. Runs inside Windows Sandbox only; MailArch starts it there.
//
//   MailArch.Capture --job <folder> --out <folder> --tools <folder> [--shutdown]
//
// 1. Locks the network down with Windows Firewall (see Firewall.cs).
// 2. With Tor: starts Tor and waits for it to connect, confirms with check.torproject.org.
// 3. Proves the lock-down: the home network (and with Tor, the internet outside Tor) can't be reached.
//    If any check fails, nothing is fetched.
// 4. Saves each picture and page, writing results to the out folder.
// 5. Writes done.json and shuts the sandbox down.
//
// --test-local is for this project's own tests on Linux: no firewall, no Tor, local addresses allowed.

var opts = Args.Parse(args);
if (opts.Has("--check-firewall-rules"))
{
    // Build machines only: checks Windows accepts every firewall rule (added switched off, then removed).
    var problems = Firewall.CheckRuleSyntax();
    foreach (var p in problems) Console.WriteLine(p);
    Console.WriteLine(problems.Count == 0 ? "All firewall rules accepted." : $"{problems.Count} firewall rule(s) refused.");
    return problems.Count == 0 ? 0 : 1;
}
var outDir = opts.Get("--out") ?? throw new ArgumentException("--out is required");
var done = new CaptureDone();
var checks = new List<string>();
void Check(string c) { checks.Add(c); Log.Write("check: " + c); }
var exitCode = 1;
var watch = Stopwatch.StartNew();
var log = (string s) => Log.Write(s);
log($"MailArch capture tool {typeof(Log).Assembly.GetName().Version}, {Environment.OSVersion}, user {Environment.UserName}, " +
    $"administrator: {Environment.IsPrivilegedProcess}, args: {string.Join(' ', args)}");
Tor? tor = null;
Browser? browser = null;
HttpClient? http = null;
var progress = new CaptureProgress();

void Progress(string stage)
{
    lock (progress)
    {
        progress.Stage = stage;
        log(stage);
        try { File.WriteAllText(Path.Combine(outDir, CaptureProtocol.ProgressFile), JsonSerializer.Serialize(progress, Json.Default.CaptureProgress)); }
        catch (IOException) { }
    }
}

try
{
    var jobDir = opts.Get("--job") ?? throw new ArgumentException("--job is required");
    var toolsDir = opts.Get("--tools") ?? AppContext.BaseDirectory;
    var testLocal = opts.Has("--test-local");
    var temp = Path.Combine(Path.GetTempPath(), "mailarch-capture");
    Directory.CreateDirectory(temp);

    var jobBytes = File.ReadAllBytes(Path.Combine(jobDir, CaptureProtocol.JobFile));
    var job = JsonSerializer.Deserialize(jobBytes, Json.Default.CaptureJob) ?? throw new InvalidDataException("empty job");
    done.Connection = job.Connection;
    progress.Total = job.Items.Count;
    var viaTor = job.Connection == CaptureConnection.Tor && !testLocal;

    var browserExe = opts.Get("--browser") ?? Browser.FindEdge();
    var torExe = opts.Get("--tor") ?? Tor.FindExe(toolsDir);

    if (!testLocal)
    {
        // 1. Lock down.
        Progress("Locking the network down");
        if (viaTor && torExe != null) torExe = Tor.CopyToLocalDisk(torExe, Path.Combine(temp, "tor-bin")); // firewall rules match local paths reliably
        var fw = Firewall.LockDown(job.Connection, torExe, NetCheck.DnsServers(), log);
        if (fw.Count > 0) throw new Fatal("The firewall could not be set: " + string.Join("; ", fw));
        Check("Firewall: everything blocked except " + (viaTor ? "Tor" : "the public internet"));

        // 2. Tor.
        if (viaTor)
        {
            if (torExe == null) throw new Fatal("Tor is not set up");
            Progress("Connecting to Tor");
            tor = await Tor.Start(torExe, Path.Combine(temp, "tor"), s => Progress(s), TimeSpan.FromMinutes(4));
        }
        http = new HttpClient(Tor.Handler(viaTor)) { Timeout = Timeout.InfiniteTimeSpan };
        if (viaTor)
        {
            var (isTor, detail) = await Tor.Check(http);
            done.TorConnected = isTor;
            Check("Tor: " + detail);
            if (!isTor) throw new Fatal("Could not confirm the connection goes through Tor: " + detail);
        }

        // 3. Prove it.
        Progress("Checking the home network can't be reached");
        var home = NetCheck.HomeAddresses();
        log("Home network addresses tried: " + string.Join(", ", home));
        var reachable = await NetCheck.HomeNetworkReachable(home, allowDns: !viaTor);
        done.HomeNetworkBlocked = reachable.Count == 0;
        Check(reachable.Count == 0 ? "Home network: blocked" : "Home network: REACHABLE " + string.Join(", ", reachable.Take(5)));
        if (reachable.Count > 0) throw new Fatal("The home network could be reached from the sandbox, so nothing was fetched");
        if (viaTor)
        {
            var leaks = await NetCheck.DirectReachable();
            done.DirectBlocked = leaks.Count == 0;
            Check(leaks.Count == 0 ? "Outside Tor: blocked" : "Outside Tor: REACHABLE " + string.Join(", ", leaks));
            if (leaks.Count > 0) throw new Fatal("The internet could be reached without Tor, so nothing was fetched");
        }
    }
    else
    {
        http = new HttpClient(Tor.Handler(false)) { Timeout = Timeout.InfiniteTimeSpan };
        Check("Test run: no network checks");
    }

    // 4. Fetch. Items not started before the time limit are left for the next run.
    bool OutOfTime() => job.TimeLimitMinutes > 0 && watch.Elapsed.TotalMinutes > job.TimeLimitMinutes;
    var images = new Images(http);
    var gate = new SemaphoreSlim(Math.Clamp(job.ImageParallel, 1, 32));
    // Pictures and pages at the same time: pictures are quick, pages wait on the browser.
    var imagesTask = Task.WhenAll(job.Items.Where(i => i.Kind == WebKind.Image).Select(async item =>
    {
        await gate.WaitAsync();
        try
        {
            if (OutOfTime()) return;
            var r = testLocal || Images.Allowed(new Uri(item.Url))
                ? await images.Fetch(item.Url, job.MaxImageBytes, CancellationToken.None, testLocal)
                : new ImageResult(false, 0, null, null, null, "address not allowed", true);
            log($"picture {item.N}: {(r.Ok ? $"saved, {r.Data!.Length:N0} bytes" : $"not saved ({r.Status}) {r.Error}")}");
            if (r.Ok) Write(item.N, "body", r.Data!);
            WriteMeta(item.N, new CaptureMeta { Ok = r.Ok, Status = r.Status, Type = r.Type, FinalUrl = r.FinalUrl, Error = r.Error, Permanent = r.Permanent });
        }
        finally
        {
            gate.Release();
            lock (progress) progress.Done++;
            Progress($"Saving pictures and pages: {progress.Done} of {progress.Total}");
        }
    }));

    var pages = job.Items.Where(i => i.Kind == WebKind.Page).ToList();
    if (pages.Count > 0)
    {
        if (browserExe == null) throw new Fatal("Microsoft Edge was not found in the sandbox");
        browser = await Browser.Start(browserExe, viaTor, temp, CancellationToken.None, job.ShowPages);
        var pageGate = new SemaphoreSlim(Math.Clamp(job.PageParallel, 1, 8));
        await Task.WhenAll(pages.Select(async item =>
        {
            await pageGate.WaitAsync();
            try
            {
                if (OutOfTime()) return;
                var site = Uri.TryCreate(item.Url, UriKind.Absolute, out var pu) ? pu.Host : "?";
                log($"page {item.N}: opening {site}");
                var r = await browser.Capture(item.Url, job, CancellationToken.None);
                log($"page {item.N} ({site}): {(r.Ok ? $"saved, {r.Mhtml!.Length:N0} bytes" : $"not saved ({r.Status}) {r.Error}")}");
                if (r.Ok)
                {
                    Write(item.N, "body", r.Mhtml!);
                    if (r.Shot != null) Write(item.N, "shot", r.Shot);
                }
                WriteMeta(item.N, new CaptureMeta
                {
                    Ok = r.Ok, Status = r.Status, Type = r.Ok ? "multipart/related" : null, Title = r.Title, FinalUrl = r.FinalUrl,
                    Error = r.Error, Permanent = r.Permanent,
                });
            }
            catch (Exception e) when (e is not OutOfMemoryException)
            {
                log($"page {item.N}: failed: {e.Message}");
                WriteMeta(item.N, new CaptureMeta { Ok = false, Error = e.Message });
            }
            finally
            {
                pageGate.Release();
                lock (progress) progress.Done++;
                Progress($"Saving pictures and pages: {progress.Done} of {progress.Total}");
            }
        }));
    }
    await imagesTask;
    if (OutOfTime()) log("Time limit reached: the rest is left for the next run.");
    exitCode = 0;
}
catch (Fatal f)
{
    done.Error = f.Message;
    log("Stopped: " + f.Message);
}
catch (Exception e)
{
    done.Error = $"{e.GetType().Name}: {e.Message}";
    log("Failed: " + e);
}
finally
{
    if (browser != null) await browser.DisposeAsync();
    http?.Dispose();
    tor?.Dispose();
    done.Checks = checks;
    try { File.WriteAllText(Path.Combine(outDir, CaptureProtocol.DoneFile), JsonSerializer.Serialize(done, Json.Default.CaptureDone)); }
    catch (IOException e) { log("Could not write the results: " + e.Message); }
    log("Done");
}

if (opts.Has("--shutdown"))
    Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "shutdown.exe"), "/s /t 0") { UseShellExecute = false, CreateNoWindow = true });
return exitCode;

void Write(int n, string ext, byte[] data) => File.WriteAllBytes(Path.Combine(outDir, $"{n}.{ext}"), data);

void WriteMeta(int n, CaptureMeta meta)
{
    meta.Title = meta.Title is { Length: > 300 } t ? t[..300] : meta.Title;
    meta.Error = meta.Error is { Length: > 300 } e ? e[..300] : meta.Error;
    meta.FinalUrl = meta.FinalUrl is { Length: > 2048 } ? null : meta.FinalUrl;
    File.WriteAllText(Path.Combine(outDir, $"{n}.meta"), JsonSerializer.Serialize(meta, Json.Default.CaptureMeta));
}

internal sealed class Fatal(string message) : Exception(message);

/// <summary>Everything the tool does, on the console. MailArch starts it with the console sent to log.txt in the results folder.</summary>
internal static class Log
{
    private static readonly Stopwatch Watch = Stopwatch.StartNew();
    private static readonly object Gate = new();
    public static void Write(string s)
    {
        lock (Gate) Console.WriteLine($"[{Watch.Elapsed:mm\\:ss\\.f}] {s}");
    }
}

internal sealed class Args
{
    private readonly Dictionary<string, string?> _map = new();
    public static Args Parse(string[] args)
    {
        var a = new Args();
        for (var i = 0; i < args.Length; i++)
        {
            var key = args[i];
            if (!key.StartsWith("--")) continue;
            a._map[key] = i + 1 < args.Length && !args[i + 1].StartsWith("--") ? args[++i] : null;
        }
        return a;
    }
    public string? Get(string k) => _map.GetValueOrDefault(k);
    public bool Has(string k) => _map.ContainsKey(k);
}
