using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace MailArch.Capture;

/// <summary>
/// Proves the lock-down works by trying what must not work. "Blocked" means the connection
/// could not be made at all. A refusal counts as reachable: an answer came back from that machine.
/// </summary>
internal static class NetCheck
{
    public enum Outcome { Blocked, Reachable }

    public static async Task<Outcome> TryConnect(IPAddress ip, int port, int timeoutMs = 2500)
    {
        var (outcome, how) = await TryConnectWithDetail(ip, port, timeoutMs);
        Log.Write($"try {ip}:{port} -> {outcome} ({how})");
        return outcome;
    }

    private static async Task<(Outcome, string)> TryConnectWithDetail(IPAddress ip, int port, int timeoutMs)
    {
        using var s = new Socket(ip.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
        using var cts = new CancellationTokenSource(timeoutMs);
        var watch = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            await s.ConnectAsync(new IPEndPoint(ip, port), cts.Token);
            return (Outcome.Reachable, $"connected in {watch.ElapsedMilliseconds} ms from {s.LocalEndPoint}");
        }
        catch (SocketException e) when (e.SocketErrorCode == SocketError.ConnectionRefused) { return (Outcome.Reachable, $"refused by the other end in {watch.ElapsedMilliseconds} ms"); }
        catch (SocketException e) { return (Outcome.Blocked, $"{e.SocketErrorCode} in {watch.ElapsedMilliseconds} ms"); }
        catch (OperationCanceledException) { return (Outcome.Blocked, $"no answer in {timeoutMs} ms"); }
    }

    /// <summary>Machines on the home network this sandbox can see: its gateway (the PC), DHCP and DNS servers, and the usual router addresses.</summary>
    public static List<IPAddress> HomeAddresses()
    {
        var set = new HashSet<IPAddress>();
        foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (nic.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
            IPInterfaceProperties p;
            try { p = nic.GetIPProperties(); } catch (NetworkInformationException) { continue; }
            foreach (var g in p.GatewayAddresses) if (!g.Address.Equals(IPAddress.Any)) set.Add(g.Address);
            if (!OperatingSystem.IsMacOS()) try { foreach (var d in p.DhcpServerAddresses) set.Add(d); } catch (PlatformNotSupportedException) { }
            foreach (var d in p.DnsAddresses) if (IsPrivate(d)) set.Add(d);
            foreach (var u in p.UnicastAddresses)
                if (u.Address.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(u.Address))
                {
                    var b = u.Address.GetAddressBytes();
                    set.Add(new IPAddress([b[0], b[1], b[2], 1]));
                }
        }
        foreach (var common in new[] { "192.168.0.1", "192.168.1.1", "192.168.1.254", "10.0.0.1", "10.0.0.138", "172.16.0.1" })
            set.Add(IPAddress.Parse(common));
        return set.ToList();
    }

    public static List<IPAddress> DnsServers() =>
        NetworkInterface.GetAllNetworkInterfaces()
            .Where(n => n.OperationalStatus == OperationalStatus.Up && n.NetworkInterfaceType != NetworkInterfaceType.Loopback)
            .SelectMany(n => { try { return n.GetIPProperties().DnsAddresses.AsEnumerable(); } catch (NetworkInformationException) { return []; } })
            .Where(a => a.AddressFamily == AddressFamily.InterNetwork).Distinct().ToList();

    public static bool IsPrivate(IPAddress a)
    {
        if (IPAddress.IsLoopback(a)) return true;
        if (a.AddressFamily == AddressFamily.InterNetworkV6) return a.IsIPv6LinkLocal || a.IsIPv6SiteLocal || a.IsIPv6UniqueLocal;
        var b = a.GetAddressBytes();
        return b[0] == 10 || b[0] == 172 && b[1] is >= 16 and <= 31 || b[0] == 192 && b[1] == 168 || b[0] == 169 && b[1] == 254 || b[0] == 100 && b[1] is >= 64 and <= 127;
    }

    /// <summary>Tries every home address on the ports that matter. Returns what was reachable (should be nothing).</summary>
    public static async Task<List<string>> HomeNetworkReachable(IEnumerable<IPAddress> addresses, bool allowDns)
    {
        int[] ports = allowDns ? [80, 443, 445, 139, 3389, 5985, 8080] : [53, 80, 443, 445, 139, 3389, 5985, 8080];
        var tries = addresses.SelectMany(a => ports.Select(p => (a, p))).ToList();
        var results = await Task.WhenAll(tries.Select(async t => (t, await TryConnect(t.a, t.p))));
        return results.Where(r => r.Item2 == Outcome.Reachable).Select(r => $"{r.t.a}:{r.t.p}").ToList();
    }

    /// <summary>With Tor: going straight to the internet, or looking up a name, must fail.</summary>
    public static async Task<List<string>> DirectReachable()
    {
        var leaks = new List<string>();
        foreach (var (ip, port) in new[] { ("1.1.1.1", 443), ("9.9.9.9", 443), ("8.8.8.8", 53), ("208.67.222.222", 443) })
            if (await TryConnect(IPAddress.Parse(ip), port) == Outcome.Reachable) leaks.Add($"{ip}:{port}");
        try
        {
            using var cts = new CancellationTokenSource(5000);
            var found = await Dns.GetHostAddressesAsync("www.example.com", cts.Token);
            Log.Write("name lookup outside Tor -> " + string.Join(", ", found.Select(f => f.ToString())));
            if (found.Length > 0) leaks.Add("name lookups work outside Tor");
        }
        catch (Exception e) when (e is SocketException or OperationCanceledException) { }
        return leaks;
    }
}
