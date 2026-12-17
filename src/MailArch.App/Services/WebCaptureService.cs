using System.Diagnostics;
using System.Formats.Tar;
using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using System.Windows;
using MailArch.Core.Storage;
using MailArch.Core.Web;
using Microsoft.Win32;

namespace MailArch.App.Services;

public enum WebSetupState { NotSupported, SandboxOff, RestartNeeded, ToolsMissing, Ready }

/// <summary>
/// The web capture add-on: saves the pictures emails show and the pages they link to, so mail
/// still looks right years later. Everything is fetched inside Windows Sandbox (a throwaway
/// virtual machine), through Tor by default; the app only ever reads the sandbox's results
/// folder, after the sandbox has gone, and treats it as hostile (see WebImport).
/// Optional: nothing else in MailArch depends on it.
/// </summary>
public sealed class WebCaptureService(MailArchive archive)
{
    // The Tor Expert Bundle (the Tor client on its own, from the Tor Project). Pinned with its
    // SHA-256 from the Tor Project's signed sums file, so a changed download is refused.
    private const string TorVersion = "16.0.4";
    private const string TorFile = "tor-expert-bundle-windows-x86_64-16.0.4.tar.gz";
    private const string TorSha256 = "a604c095282582fb7a466a47c945715f0ea148cbe8bbfe71a070970c702dbbd9";
    private static readonly string[] TorMirrors =
    [
        $"https://dist.torproject.org/torbrowser/{TorVersion}/{TorFile}",
        $"https://archive.torproject.org/tor-package-archive/torbrowser/{TorVersion}/{TorFile}",
    ];

    // One sandbox run: up to this many pictures and pages. Runs repeat until nothing is left.
    private const int ImagesPerRun = 1200;
    private const int PagesPerRun = 300;
    // The tool stops starting new items after this, so a slow run still ends cleanly and keeps its work.
    private const int RunMinutes = 150;
    private static readonly string[] SandboxProcesses = ["WindowsSandbox", "WindowsSandboxClient", "WindowsSandboxRemoteSession", "WindowsSandboxServer", "vmmemWindowsSandbox"];

    public static string Root => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MailArch", "WebCapture");
    private static string ToolsDir => Path.Combine(Root, "tools");
    private static string RunDir => Path.Combine(Root, "run");
    private static string CaptureExe => Path.Combine(ToolsDir, "MailArch.Capture.exe");
    /// <summary>One log per sandbox run: what MailArch saw, then the capture tool's own log.</summary>
    public static string LogsDir => Path.Combine(Root, "logs");

    private CancellationTokenSource? _cts;
    private Task? _task;
    private bool _restartNeeded;

    /// <summary>Raised on the UI thread when <see cref="Status"/>, <see cref="Running"/> or the setup state changes.</summary>
    public event Action? Changed;

    public bool Running => _task is { IsCompleted: false };
    public string Status { get; private set; } = "";
    public double Progress { get; private set; } = -1;
    public string LastSummary { get; private set; } = "";

    // ───────────── setup ─────────────

    public WebSetupState State()
    {
        if (!EditionHasSandbox()) return WebSetupState.NotSupported;
        if (_restartNeeded) return WebSetupState.RestartNeeded;
        if (!SandboxInstalled()) return WebSetupState.SandboxOff;
        if (!File.Exists(CaptureExe) || FindTor() == null) return WebSetupState.ToolsMissing;
        return WebSetupState.Ready;
    }

    public static string Describe(WebSetupState s) => s switch
    {
        WebSetupState.NotSupported => "Needs Windows Sandbox, which comes with Windows 10/11 Pro, Enterprise and Education (not Home).",
        WebSetupState.SandboxOff => "Windows Sandbox is not switched on yet.",
        WebSetupState.RestartNeeded => "Restart your PC to finish switching on Windows Sandbox.",
        WebSetupState.ToolsMissing => "Windows Sandbox is on. Tor and the capture tool still need to be set up.",
        _ => "Ready.",
    };

    public static bool EditionHasSandbox()
    {
        var edition = Registry.GetValue(@"HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Windows NT\CurrentVersion", "EditionID", "") as string ?? "";
        return !edition.StartsWith("Core", StringComparison.OrdinalIgnoreCase); // "Core..." is Home
    }

    private static bool SandboxInstalled() =>
        File.Exists(Path.Combine(Environment.SystemDirectory, "WindowsSandbox.exe"))
        || Registry.GetValue(@"HKEY_CLASSES_ROOT\.wsb", "", null) != null;

    private static string? FindTor()
    {
        var p = Path.Combine(ToolsDir, "tor", "tor", "tor.exe");
        return File.Exists(p) ? p : null;
    }

    /// <summary>Switches on Windows Sandbox (asks for administrator permission), downloads Tor and installs the capture tool.</summary>
    public async Task SetUpAsync(IProgress<string> progress, CancellationToken ct = default)
    {
        if (!EditionHasSandbox()) throw new InvalidOperationException(Describe(WebSetupState.NotSupported));
        if (!SandboxInstalled())
        {
            progress.Report("Switching on Windows Sandbox (Windows will ask for permission)…");
            var psi = new ProcessStartInfo("powershell.exe",
                "-NoProfile -ExecutionPolicy Bypass -Command \"Enable-WindowsOptionalFeature -Online -FeatureName Containers-DisposableClientVM -All -NoRestart | Out-Null\"")
            {
                UseShellExecute = true, Verb = "runas", WindowStyle = ProcessWindowStyle.Hidden,
            };
            Process? p;
            try { p = Process.Start(psi); }
            catch (System.ComponentModel.Win32Exception) { throw new InvalidOperationException("Windows Sandbox was not switched on (permission was not given)."); }
            if (p != null)
            {
                await p.WaitForExitAsync(ct);
                if (p.ExitCode != 0) throw new InvalidOperationException("Windows could not switch on Windows Sandbox. Virtualization may be turned off in the PC's firmware settings.");
            }
            _restartNeeded = true;
        }

        Directory.CreateDirectory(ToolsDir);
        progress.Report("Installing the capture tool…");
        InstallCaptureTool();

        if (FindTor() == null)
        {
            progress.Report("Downloading Tor from the Tor Project…");
            await InstallTorAsync(progress, ct);
        }
        progress.Report(_restartNeeded ? Describe(WebSetupState.RestartNeeded) : "Ready.");
        Raise();
    }

    private static void InstallCaptureTool()
    {
        using var s = typeof(WebCaptureService).Assembly.GetManifestResourceStream("capture/MailArch.Capture.exe")
            ?? throw new InvalidOperationException("This copy of MailArch was built without the capture tool.");
        var tmp = CaptureExe + ".new";
        using (var f = File.Create(tmp)) s.CopyTo(f);
        File.Move(tmp, CaptureExe, overwrite: true);
    }

    /// <summary>
    /// Makes sure the sandbox runs the capture tool this version of MailArch carries (an update
    /// replaces it). Returns a line for the run log.
    /// </summary>
    private static string EnsureCaptureToolCurrent()
    {
        using var s = typeof(WebCaptureService).Assembly.GetManifestResourceStream("capture/MailArch.Capture.exe");
        if (s == null) return "this build carries no capture tool; using the installed one";
        var carried = SHA256.HashData(s);
        var installed = File.Exists(CaptureExe) ? SHA256.HashData(File.ReadAllBytes(CaptureExe)) : [];
        var id = Convert.ToHexString(carried)[..12];
        if (carried.AsSpan().SequenceEqual(installed)) return $"up to date ({id})";
        InstallCaptureTool();
        return $"replaced with the version this MailArch carries ({id})";
    }

    private static async Task InstallTorAsync(IProgress<string> progress, CancellationToken ct)
    {
        byte[]? bundle = null;
        foreach (var url in TorMirrors)
        {
            try
            {
                using var resp = await AppHost.Http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
                if (!resp.IsSuccessStatusCode) continue;
                if (resp.Content.Headers.ContentLength > 200L * 1024 * 1024) continue;
                bundle = await resp.Content.ReadAsByteArrayAsync(ct);
                break;
            }
            catch (HttpRequestException) { }
        }
        if (bundle == null) throw new InvalidOperationException("Tor could not be downloaded from the Tor Project. Check your internet connection and try again.");
        if (!Convert.ToHexString(SHA256.HashData(bundle)).Equals(TorSha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("The Tor download did not match the Tor Project's published fingerprint, so it was not used.");

        progress.Report("Unpacking Tor…");
        var target = Path.Combine(ToolsDir, "tor");
        var staging = target + ".new";
        if (Directory.Exists(staging)) Directory.Delete(staging, true);
        Directory.CreateDirectory(staging);
        ExtractSafely(bundle, staging);
        if (!File.Exists(Path.Combine(staging, "tor", "tor.exe"))) throw new InvalidOperationException("The Tor download did not contain tor.exe.");
        if (Directory.Exists(target)) Directory.Delete(target, true);
        Directory.Move(staging, target);
    }

    /// <summary>Only plain files, only inside the bundle's tor/ and data/ folders, with sane names and sizes.</summary>
    internal static void ExtractSafely(byte[] tarGz, string into)
    {
        var root = Path.GetFullPath(into) + Path.DirectorySeparatorChar;
        long total = 0;
        var count = 0;
        using var gz = new GZipStream(new MemoryStream(tarGz), CompressionMode.Decompress);
        using var tar = new TarReader(gz);
        while (tar.GetNextEntry() is { } e)
        {
            if (e.EntryType is not (TarEntryType.RegularFile or TarEntryType.V7RegularFile)) continue;
            var name = e.Name.Replace('\\', '/').TrimStart('.', '/');
            if (!(name.StartsWith("tor/") || name.StartsWith("data/")) || name.Contains("..") || name.Contains(':')) continue;
            if (++count > 500 || (total += e.Length) > 300L * 1024 * 1024) throw new InvalidOperationException("The Tor download is not what was expected.");
            var path = Path.GetFullPath(Path.Combine(into, name));
            if (!path.StartsWith(root, StringComparison.OrdinalIgnoreCase)) continue;
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            using var f = File.Create(path);
            e.DataStream?.CopyTo(f);
        }
    }

    // ───────────── running ─────────────

    /// <summary>Saves what is waiting (after each backup, or when asked). With <paramref name="checkOnly"/>, only runs the sandbox's network checks.</summary>
    public void Start(bool automatic, bool checkOnly = false)
    {
        if (Running) return;
        if (State() != WebSetupState.Ready)
        {
            if (!automatic) { LastSummary = Describe(State()); Raise(); }
            return;
        }
        _cts = new CancellationTokenSource();
        var ct = _cts.Token;
        var settings = AppHost.Settings;
        var connection = settings.WebConnection;
        var rules = new WebRules { PageBudgetBytes = Math.Max(1, settings.WebPageBudgetGB) * 1024L * 1024 * 1024 };
        var retryDirect = settings.WebRetryDirect;
        Status = checkOnly ? "Starting Windows Sandbox to check the connection…" : "Looking for pictures and links in new mail…";
        Progress = -1;
        _task = Task.Run(async () =>
        {
            var started = DateTime.Now;
            var total = new WebRunResult();
            string? check = null;
            try
            {
                if (checkOnly)
                {
                    var r = await RunSandboxAsync([], connection, ct);
                    check = r.Check;
                    LastSummary = r.CheckFailed ? "Check failed: " + (r.Error ?? r.Check) : "Check passed: " + r.Check;
                    return;
                }
                while (archive.ScanForWeb(500, rules, DateTimeOffset.UtcNow, ct) > 0) Report("Looking for pictures and links in new mail…", -1);

                while (true)
                {
                    ct.ThrowIfCancellationRequested();
                    var batch = archive.NextWebBatch(ImagesPerRun, PagesPerRun, rules, DateTimeOffset.UtcNow);
                    if (batch.Count == 0) break;
                    var runs = new List<(List<WebEntry>, CaptureConnection)>();
                    if (connection == CaptureConnection.Tor && retryDirect)
                    {
                        var lastTry = batch.Where(w => w.Kind == WebKind.Page && w.Attempts >= 2).ToList();
                        runs.Add((batch.Except(lastTry).ToList(), CaptureConnection.Tor));
                        if (lastTry.Count > 0) runs.Add((lastTry, CaptureConnection.Direct));
                    }
                    else runs.Add((batch, connection));

                    foreach (var (entries, conn) in runs.Where(r => r.Item1.Count > 0))
                    {
                        var r = await RunSandboxAsync(entries, conn, ct);
                        check = r.Check;
                        total.Saved += r.Saved; total.Failed += r.Failed; total.NotReached += r.NotReached;
                        LastSummary = $"So far: {total.Saved:N0} saved, {total.Failed:N0} could not be saved. {archive.GetWebStats().Waiting:N0} still to do.";
                        Raise();
                        if (r.Saved > 0) AppHost.RaiseArchiveChanged(); // the mail list shows which emails are now fully archived
                        if (r.CheckFailed || r.Error != null && r.Saved + r.Failed == 0)
                        {
                            total.CheckFailed = r.CheckFailed;
                            total.Error = r.Error;
                            goto finished;
                        }
                    }
                }
            finished:
                LastSummary = total.Error != null && total.Saved == 0
                    ? $"Web capture stopped {Format.RunTime(started)}: {total.Error}"
                    : total.Saved + total.Failed == 0
                        ? $"Checked {Format.RunTime(started)}: nothing new to save."
                        : $"Saved {total.Saved:N0} pictures and pages {Format.RunTime(started)}" + (total.Failed > 0 ? $" ({total.Failed:N0} could not be saved)" : "") + ".";
            }
            catch (OperationCanceledException)
            {
                KillSandbox();
                LastSummary = automatic ? "" : "Stopped. Everything saved so far is kept.";
            }
            catch (Exception e)
            {
                KillSandbox();
                LastSummary = "Web capture stopped: " + e.Message;
            }
            finally
            {
                Status = "";
                Progress = -1;
                Application.Current?.Dispatcher.BeginInvoke(() =>
                {
                    if (LastSummary.Length > 0) AppHost.Settings.LastWebCapture = LastSummary;
                    if (check != null) AppHost.Settings.LastWebCheck = check;
                    AppHost.Settings.Save();
                    Changed?.Invoke();
                    AppHost.RaiseArchiveChanged();
                });
            }
        }, ct);
        Raise();
    }

    public void Stop() => _cts?.Cancel();

    public void StopAndWait(TimeSpan timeout)
    {
        _cts?.Cancel();
        try { _task?.Wait(timeout); } catch { }
    }

    private async Task<WebRunResult> RunSandboxAsync(List<WebEntry> entries, CaptureConnection connection, CancellationToken ct)
    {
        var log = new System.Text.StringBuilder();
        var clock = Stopwatch.StartNew();
        void L(string line) => log.Append($"[{clock.Elapsed:mm\\:ss}] ").AppendLine(line);
        L($"MailArch {typeof(WebCaptureService).Assembly.GetName().Version}, Windows {Environment.OSVersion.Version}, " +
          $"edition {Registry.GetValue(@"HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Windows NT\CurrentVersion", "EditionID", "?")}");
        L($"Connection: {connection}. {entries.Count} item(s): {entries.Count(e => e.Kind == WebKind.Image)} pictures, {entries.Count(e => e.Kind == WebKind.Page)} pages.");
        L($"Capture tool: {EnsureCaptureToolCurrent()}, {new FileInfo(CaptureExe).Length:N0} bytes; Tor: {FindTor() ?? "MISSING"}");
        var already = RunningSandboxProcesses();
        if (already.Count > 0)
        {
            L("Windows Sandbox was already running (" + string.Join(", ", already) + "), so this run did not start.");
            SaveLog(log, null);
            return new WebRunResult { Error = "Windows Sandbox is already open (only one can run at a time). It will try again later.", Check = "" };
        }

        var (job, items) = WebCaptureJobs.Build(entries, connection);
        job.TimeLimitMinutes = RunMinutes;
        var show = AppHost.Settings.WebShowPages;
        job.ShowPages = show;
        var jobDir = Path.Combine(RunDir, "job");
        var outDir = Path.Combine(RunDir, "out");
        foreach (var d in new[] { jobDir, outDir })
        {
            if (Directory.Exists(d)) { WebImport.Clear(d); Directory.Delete(d, false); }
            Directory.CreateDirectory(d);
        }
        File.WriteAllText(Path.Combine(jobDir, CaptureProtocol.JobFile), JsonSerializer.Serialize(job, CaptureProtocol.Json));
        // The sandbox runs this at sign-in: the tool, with everything it prints sent to log.txt
        // (so even a tool that cannot start leaves a trace), then shuts the sandbox down.
        File.WriteAllText(Path.Combine(jobDir, "run.cmd"),
            "@echo off\r\n" +
            "echo Sandbox started %DATE% %TIME% as %USERNAME% > C:\\MailArch\\out\\log.txt\r\n" +
            // Shown: a window that follows the log, beside the browser windows.
            (show ? "start \"MailArch is saving pages\" powershell -NoProfile -Command \"$host.UI.RawUI.WindowTitle='MailArch is saving pages'; Get-Content C:\\MailArch\\out\\log.txt -Wait -Tail 40\"\r\n" : "") +
            "\"C:\\MailArch\\tools\\MailArch.Capture.exe\" --job C:\\MailArch\\job --out C:\\MailArch\\out --tools C:\\MailArch\\tools >> C:\\MailArch\\out\\log.txt 2>&1\r\n" +
            "echo Capture tool exit code %ERRORLEVEL% >> C:\\MailArch\\out\\log.txt\r\n" +
            "shutdown /s /t 0\r\n");
        var wsb = Path.Combine(RunDir, "capture.wsb");
        File.WriteAllText(wsb, SandboxConfig(jobDir, outDir));
        L("Starting Windows Sandbox with " + wsb);

        Report(connection == CaptureConnection.Tor ? "Starting Windows Sandbox and connecting to Tor…" : "Starting Windows Sandbox…", -1);
        Process.Start(new ProcessStartInfo(wsb) { UseShellExecute = true, WindowStyle = show ? ProcessWindowStyle.Normal : ProcessWindowStyle.Minimized });

        var pages = entries.Count(e => e.Kind == WebKind.Page);
        // The tool stops itself after RunMinutes; this is the backstop if it hangs.
        var deadline = DateTime.UtcNow + TimeSpan.FromMinutes(8) + TimeSpan.FromSeconds(pages * 30 + (entries.Count - pages) * 3);
        if (deadline > DateTime.UtcNow.AddMinutes(RunMinutes + 15)) deadline = DateTime.UtcNow.AddMinutes(RunMinutes + 15);
        var startedAt = DateTime.UtcNow;
        DateTime? doneAt = null;
        var seen = "";
        string ended;
        while (true)
        {
            await Task.Delay(2000, ct);
            var now = string.Join(", ", RunningSandboxProcesses());
            if (now != seen) { L("Sandbox processes: " + (now.Length > 0 ? now : "none")); seen = now; }
            if (WebImport.ReadProgress(outDir) is { } p)
                Report(p.Stage ?? "Working…", p.Total > 0 ? (double)p.Done / p.Total : -1);
            var running = now.Length > 0;
            if (doneAt == null && File.Exists(Path.Combine(outDir, CaptureProtocol.DoneFile))) { doneAt = DateTime.UtcNow; L("The capture tool reported it is done."); }
            // The sandbox shut itself down (it may take a while to appear at first).
            if (!running && doneAt != null) { ended = "The sandbox shut itself down."; break; }
            if (!running && DateTime.UtcNow - startedAt > TimeSpan.FromMinutes(3)) { ended = "No sandbox running and no report after 3 minutes."; break; }
            if (doneAt != null && DateTime.UtcNow - doneAt > TimeSpan.FromSeconds(60)) { KillSandbox(); ended = "The sandbox did not shut down within a minute of finishing, so it was closed."; break; }
            if (DateTime.UtcNow > deadline) { KillSandbox(); ended = "Time limit reached, so the sandbox was closed."; break; }
        }
        L(ended);
        await Task.Delay(1000, ct); // let file handles go

        Report("Checking what the sandbox saved…", -1);
        var (result, report) = WebCaptureJobs.ImportAndApply(archive, outDir, items, connection, DateTimeOffset.UtcNow);
        WebImport.Clear(outDir);
        L($"Results: {result.Saved} saved, {result.Failed} failed, {result.NotReached} not reached, {result.Refused} file(s) refused.");
        foreach (var r in report.Rejected.Take(50)) L("Refused: " + r);
        L("Connection check: " + result.Check + (result.Error != null ? " | " + result.Error : ""));
        if (report.Done?.Checks is { } checks) foreach (var c in checks) L("  " + c);
        SaveLog(log, report.Log);
        return result;
    }

    /// <summary>
    /// The sandbox: networking on (it is locked down from the inside before anything is fetched),
    /// no graphics card, clipboard, printer, microphone or camera; the tools and the job can only be
    /// read, and the only thing it can write is the empty results folder.
    /// </summary>
    private static string SandboxConfig(string jobDir, string outDir)
    {
        static string X(string s) => System.Security.SecurityElement.Escape(s);
        return $"""
            <Configuration>
              <vGPU>Disable</vGPU>
              <Networking>Enable</Networking>
              <AudioInput>Disable</AudioInput>
              <VideoInput>Disable</VideoInput>
              <PrinterRedirection>Disable</PrinterRedirection>
              <ClipboardRedirection>Disable</ClipboardRedirection>
              <MemoryInMB>4096</MemoryInMB>
              <MappedFolders>
                <MappedFolder><HostFolder>{X(ToolsDir)}</HostFolder><SandboxFolder>C:\MailArch\tools</SandboxFolder><ReadOnly>true</ReadOnly></MappedFolder>
                <MappedFolder><HostFolder>{X(jobDir)}</HostFolder><SandboxFolder>C:\MailArch\job</SandboxFolder><ReadOnly>true</ReadOnly></MappedFolder>
                <MappedFolder><HostFolder>{X(outDir)}</HostFolder><SandboxFolder>C:\MailArch\out</SandboxFolder><ReadOnly>false</ReadOnly></MappedFolder>
              </MappedFolders>
              <LogonCommand>
                <Command>cmd.exe /c C:\MailArch\job\run.cmd</Command>
              </LogonCommand>
            </Configuration>
            """;
    }

    private static List<string> RunningSandboxProcesses() =>
        SandboxProcesses.Where(n => Process.GetProcessesByName(n).Length > 0).ToList();

    /// <summary>Path of the newest log, if any.</summary>
    public static string? LatestLog() =>
        Directory.Exists(LogsDir) ? Directory.GetFiles(LogsDir, "capture-*.txt").OrderDescending().FirstOrDefault() : null;

    private static void SaveLog(System.Text.StringBuilder log, string? sandboxLog)
    {
        try
        {
            Directory.CreateDirectory(LogsDir);
            log.AppendLine().AppendLine("──────── Log from inside the sandbox (untrusted text) ────────");
            log.AppendLine(sandboxLog ?? "(none: the capture tool did not leave a log, so it may not have started)");
            File.WriteAllText(Path.Combine(LogsDir, $"capture-{DateTime.Now:yyyyMMdd-HHmmss}.txt"), log.ToString());
            foreach (var old in Directory.GetFiles(LogsDir, "capture-*.txt").OrderDescending().Skip(30)) File.Delete(old);
        }
        catch (IOException) { }
    }

    private static void KillSandbox()
    {
        foreach (var name in SandboxProcesses)
            foreach (var p in Process.GetProcessesByName(name))
            {
                try { p.Kill(true); } catch { }
                p.Dispose();
            }
    }

    private void Report(string status, double progress)
    {
        Status = status;
        Progress = progress;
        Raise();
    }

    private void Raise() => Application.Current?.Dispatcher.BeginInvoke(() => Changed?.Invoke());
}
