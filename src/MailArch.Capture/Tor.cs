using System.Diagnostics;
using System.Net;
using System.Text.Json;

namespace MailArch.Capture;

/// <summary>Runs the Tor client (from the official Tor Expert Bundle) and checks it really is Tor.</summary>
internal sealed class Tor : IDisposable
{
    public const int SocksPort = 9050;
    public static readonly Uri Proxy = new($"socks5://127.0.0.1:{SocksPort}");
    private readonly Process _process;

    private Tor(Process p) => _process = p;

    public static string? FindExe(string toolsDir)
    {
        foreach (var p in new[] { Path.Combine(toolsDir, "tor", "tor", "tor.exe"), Path.Combine(toolsDir, "tor", "tor.exe") })
            if (File.Exists(p)) return p;
        return null;
    }

    /// <summary>Copies the Tor bundle (tor/ and data/) from the read-only tools folder to the sandbox's own disk.</summary>
    public static string CopyToLocalDisk(string torExe, string into)
    {
        var bundle = Path.GetDirectoryName(Path.GetDirectoryName(torExe))!;
        foreach (var sub in new[] { "tor", "data" })
        {
            var from = Path.Combine(bundle, sub);
            if (!Directory.Exists(from)) continue;
            foreach (var f in Directory.EnumerateFiles(from, "*", SearchOption.AllDirectories))
            {
                var to = Path.Combine(into, sub, Path.GetRelativePath(from, f));
                Directory.CreateDirectory(Path.GetDirectoryName(to)!);
                File.Copy(f, to, overwrite: true);
            }
        }
        return Path.Combine(into, "tor", Path.GetFileName(torExe));
    }

    /// <summary>Starts Tor and waits until it has fully connected to the Tor network.</summary>
    public static async Task<Tor> Start(string torExe, string dataDir, Action<string> log, TimeSpan timeout)
    {
        Directory.CreateDirectory(dataDir);
        var bundle = Path.GetDirectoryName(Path.GetDirectoryName(torExe))!;
        var geo = Path.Combine(bundle, "data", "geoip");
        var torrc = Path.Combine(dataDir, "torrc");
        File.WriteAllLines(torrc,
        [
            $"SocksPort 127.0.0.1:{SocksPort} IsolateDestAddr",
            $"DataDirectory {dataDir}",
            "ClientOnly 1",
            "AvoidDiskWrites 1",
            "SafeSocks 1",          // refuse requests that give an address already looked up locally
            "TestSocks 0",
            "ClientUseIPv6 0",
            "Log notice stdout",
            .. File.Exists(geo) ? new[] { $"GeoIPFile {geo}", $"GeoIPv6File {geo}6" } : [],
        ]);

        var psi = new ProcessStartInfo(torExe, ["-f", torrc])
        {
            RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true,
            WorkingDirectory = dataDir,
        };
        var p = Process.Start(psi) ?? throw new InvalidOperationException("Tor did not start");
        var tor = new Tor(p);
        var ready = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var last = 0;
        p.OutputDataReceived += (_, e) =>
        {
            var line = e.Data ?? "";
            if (line.Length > 0) Log.Write("tor: " + line);
            var i = line.IndexOf("Bootstrapped ", StringComparison.Ordinal);
            if (i >= 0 && int.TryParse(new string(line[(i + 13)..].TakeWhile(char.IsDigit).ToArray()), out var pct) && pct > last)
            {
                last = pct;
                log($"Connecting to Tor: {pct}%");
                if (pct == 100) ready.TrySetResult(true);
            }
            if (line.Contains("[err]")) ready.TrySetException(new InvalidOperationException("Tor: " + line));
        };
        p.EnableRaisingEvents = true;
        p.Exited += (_, _) => ready.TrySetException(new InvalidOperationException($"Tor stopped (exit code {SafeExitCode(p)})"));
        p.BeginOutputReadLine();
        p.ErrorDataReceived += (_, e) => { if (!string.IsNullOrEmpty(e.Data)) Log.Write("tor (error): " + e.Data); };
        p.BeginErrorReadLine();

        var done = await Task.WhenAny(ready.Task, Task.Delay(timeout));
        if (done != ready.Task)
        {
            tor.Dispose();
            throw new TimeoutException($"Tor did not connect in {timeout.TotalSeconds:0} seconds (got to {last}%)");
        }
        try { await ready.Task; }
        catch { tor.Dispose(); throw; }
        return tor;
    }

    /// <summary>Asks the Tor Project's checker whether the request arrived from Tor.</summary>
    public static async Task<(bool isTor, string? detail)> Check(HttpClient client)
    {
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            var bytes = await client.GetByteArrayAsync("https://check.torproject.org/api/ip", cts.Token);
            if (bytes.Length > 4096) return (false, "unexpected answer");
            var r = JsonSerializer.Deserialize(bytes, Json.Default.TorCheck);
            return (r?.IsTor == true, r?.IsTor == true ? "confirmed by check.torproject.org" : "check.torproject.org says this is not Tor");
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or JsonException)
        {
            return (false, "could not reach check.torproject.org: " + e.Message);
        }
    }

    private static string SafeExitCode(Process p)
    {
        try { return p.ExitCode.ToString(); } catch { return "?"; }
    }

    public static HttpMessageHandler Handler(bool viaTor) => new SocketsHttpHandler
    {
        Proxy = viaTor ? new WebProxy(Proxy) { BypassProxyOnLocal = false } : null,
        UseProxy = viaTor,
        AllowAutoRedirect = false, // followed by hand, so each hop is checked
        AutomaticDecompression = DecompressionMethods.All,
        ConnectTimeout = TimeSpan.FromSeconds(30),
        PooledConnectionLifetime = TimeSpan.FromMinutes(2),
        UseCookies = false,
        MaxResponseHeadersLength = 64,
    };

    public void Dispose()
    {
        try { if (!_process.HasExited) _process.Kill(true); } catch { }
        _process.Dispose();
    }
}
