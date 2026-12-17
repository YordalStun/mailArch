using System.Diagnostics;
using System.Net;
using MailArch.Core.Web;

namespace MailArch.Capture;

/// <summary>
/// Locks the sandbox's network down with Windows Firewall before anything is fetched:
/// everything outgoing is blocked, then only what is needed is allowed, and only to public
/// internet addresses. With Tor, only tor.exe may go out at all; the browser and this tool
/// can reach nothing but Tor on this machine. The home network is never allowed.
/// </summary>
internal static class Firewall
{
    /// <summary>Addresses that are not the public internet: home networks, the PC itself, carrier NAT, multicast and reserved.</summary>
    private static readonly (string from, string to)[] NotPublic =
    [
        ("0.0.0.0", "0.255.255.255"), ("10.0.0.0", "10.255.255.255"), ("100.64.0.0", "100.127.255.255"),
        ("127.0.0.0", "127.255.255.255"), ("169.254.0.0", "169.254.255.255"), ("172.16.0.0", "172.31.255.255"),
        ("192.0.0.0", "192.0.0.255"), ("192.0.2.0", "192.0.2.255"), ("192.88.99.0", "192.88.99.255"),
        ("192.168.0.0", "192.168.255.255"), ("198.18.0.0", "198.19.255.255"), ("198.51.100.0", "198.51.100.255"),
        ("203.0.113.0", "203.0.113.255"), ("224.0.0.0", "255.255.255.255"),
    ];

    private const string Group = "MailArch capture";

    /// <summary>The public internet, as address ranges for netsh: everything except <see cref="NotPublic"/>, plus global IPv6.</summary>
    public static string PublicRanges()
    {
        var blocked = NotPublic.Select(r => (from: ToUInt(r.from), to: ToUInt(r.to))).OrderBy(r => r.from).ToList();
        var ranges = new List<string>();
        ulong next = 0;
        foreach (var (from, to) in blocked)
        {
            if (from > next) ranges.Add($"{FromUInt((uint)next)}-{FromUInt(from - 1)}");
            next = Math.Max(next, (ulong)to + 1);
        }
        if (next <= uint.MaxValue) ranges.Add($"{FromUInt((uint)next)}-255.255.255.255");
        ranges.Add("2000::/3"); // global IPv6 unicast (excludes fc00::/7 home and fe80::/10 link-local)
        return string.Join(",", ranges);
    }

    /// <summary>Applies the rules. Returns problems (empty when all rules are in place).</summary>
    public static List<string> LockDown(CaptureConnection mode, string? torExe, IEnumerable<string> directPrograms, IEnumerable<IPAddress> dnsServers, Action<string> log)
    {
        var problems = new List<string>();
        void Run(string args)
        {
            var (code, output) = Netsh(args);
            if (code != 0) problems.Add($"netsh {args.Split(' ')[0..3].Aggregate((a, b) => a + " " + b)}: {output.Trim()}");
        }

        log("Locking the network down");
        Run("advfirewall set allprofiles state on");
        Run("advfirewall set allprofiles firewallpolicy blockinbound,blockoutbound");
        Run("advfirewall set allprofiles settings inboundusernotification disable");
        var publicRanges = PublicRanges();
        if (mode == CaptureConnection.Tor)
        {
            if (torExe == null) problems.Add("Tor is missing");
            else Run($"advfirewall firewall add rule name=\"{Group}: Tor\" group=\"{Group}\" dir=out action=allow program=\"{torExe}\" remoteip={publicRanges} enable=yes profile=any");
            // Nothing else gets an allow rule. A block rule as well, which wins over any allow rule.
            Run($"advfirewall firewall add rule name=\"{Group}: no home network\" group=\"{Group}\" dir=out action=block remoteip={NotPublicList()} enable=yes profile=any");
        }
        else
        {
            foreach (var p in directPrograms)
                Run($"advfirewall firewall add rule name=\"{Group}: {Path.GetFileName(p)}\" group=\"{Group}\" dir=out action=allow program=\"{p}\" remoteip={publicRanges} enable=yes profile=any");
            // Names still have to be looked up: allow only that, only to the sandbox's own DNS server.
            var dns = string.Join(",", dnsServers.Select(d => d.ToString()));
            if (dns.Length > 0)
                foreach (var proto in new[] { "UDP", "TCP" })
                    Run($"advfirewall firewall add rule name=\"{Group}: DNS {proto}\" group=\"{Group}\" dir=out action=allow protocol={proto} remoteport=53 remoteip={dns} enable=yes profile=any");
        }
        return problems;
    }

    private static string NotPublicList() =>
        string.Join(",", NotPublic.Where(r => r.from != "127.0.0.0").Select(r => $"{r.from}-{r.to}")) + ",fc00::/7,fe80::/10,ff00::/8";

    private static (int code, string output) Netsh(string args)
    {
        try
        {
            var psi = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "netsh.exe"), args)
            {
                RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true,
            };
            using var p = Process.Start(psi)!;
            var output = p.StandardOutput.ReadToEnd() + p.StandardError.ReadToEnd();
            if (!p.WaitForExit(30_000)) { p.Kill(); return (-1, "timed out"); }
            return (p.ExitCode, output.Length > 200 ? output[..200] : output);
        }
        catch (Exception e) { return (-1, e.Message); }
    }

    private static uint ToUInt(string ip)
    {
        var b = IPAddress.Parse(ip).GetAddressBytes();
        return (uint)(b[0] << 24 | b[1] << 16 | b[2] << 8 | b[3]);
    }

    private static string FromUInt(uint v) => $"{v >> 24}.{(v >> 16) & 255}.{(v >> 8) & 255}.{v & 255}";
}
