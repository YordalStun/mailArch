using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;

namespace MailArch.Sync.Local;

public sealed record ThunderbirdProfile(string Name, string Path, bool IsDefault);

/// <summary>One mail account configured in a Thunderbird profile.</summary>
public sealed record ThunderbirdAccount(
    string ServerKey, string Name, string Email, string Type, string Host, string UserName, string MailPath, bool Maildir)
{
    public bool IsImap => Type == "imap";
    public bool IsLocalFolders => Type == "none";
    public string Describe => Type switch
    {
        "imap" => $"{Email} (IMAP, {Host})",
        "pop3" => $"{Email} (POP3, {Host})",
        "none" => "Local Folders",
        _ => $"{Name} ({Type})",
    };
}

/// <summary>Reads Thunderbird's profiles and account settings (profiles.ini, prefs.js).</summary>
public static partial class ThunderbirdProfiles
{
    /// <summary>Where Thunderbird keeps profiles.ini: the normal install, and the Microsoft Store one.</summary>
    public static IEnumerable<string> DefaultRoots()
    {
        var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        yield return Path.Combine(appData, "Thunderbird");
        var packages = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Packages");
        if (Directory.Exists(packages))
            foreach (var p in Directory.EnumerateDirectories(packages, "*Thunderbird*"))
                yield return Path.Combine(p, "LocalCache", "Roaming", "Thunderbird");
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        yield return Path.Combine(home, ".thunderbird");
    }

    public static List<ThunderbirdProfile> Find(IEnumerable<string>? roots = null)
    {
        var list = new List<ThunderbirdProfile>();
        foreach (var root in roots ?? DefaultRoots())
        {
            var ini = Path.Combine(root, "profiles.ini");
            if (!File.Exists(ini)) continue;
            var sections = ReadIni(ini);
            // A newer Thunderbird remembers the profile each install uses in [Install...] sections.
            var installDefault = sections.Where(s => s.Key.StartsWith("Install", StringComparison.OrdinalIgnoreCase))
                .Select(s => s.Value.GetValueOrDefault("Default")).FirstOrDefault(v => v != null);
            foreach (var (name, values) in sections)
            {
                if (!name.StartsWith("Profile", StringComparison.OrdinalIgnoreCase) || !values.TryGetValue("Path", out var rel)) continue;
                var relative = values.GetValueOrDefault("IsRelative", "1") == "1";
                var path = relative ? Path.GetFullPath(Path.Combine(root, rel.Replace('/', Path.DirectorySeparatorChar))) : rel;
                if (!Directory.Exists(path)) continue;
                var isDefault = installDefault != null ? string.Equals(installDefault, rel, StringComparison.OrdinalIgnoreCase)
                    : values.GetValueOrDefault("Default") == "1";
                list.Add(new ThunderbirdProfile(values.GetValueOrDefault("Name", rel), path, isDefault));
            }
        }
        return list.OrderByDescending(p => p.IsDefault).ThenBy(p => p.Name).ToList();
    }

    public static List<ThunderbirdAccount> ReadAccounts(string profilePath)
    {
        var prefs = ReadPrefs(Path.Combine(profilePath, "prefs.js"));
        var result = new List<ThunderbirdAccount>();
        var accounts = prefs.GetValueOrDefault("mail.accountmanager.accounts", "")
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (var acct in accounts)
        {
            var server = prefs.GetValueOrDefault($"mail.account.{acct}.server");
            if (server == null) continue;
            string P(string key, string fallback = "") => prefs.GetValueOrDefault($"mail.server.{server}.{key}", fallback);
            var type = P("type");
            if (type is not ("imap" or "pop3" or "none")) continue; // news and feeds are not mail
            var identity = prefs.GetValueOrDefault($"mail.account.{acct}.identities", "").Split(',')[0].Trim();
            var email = identity.Length > 0 ? prefs.GetValueOrDefault($"mail.identity.{identity}.useremail", "") : "";
            var mailPath = ResolveDirectory(profilePath, P("directory"), P("directory-rel"));
            if (mailPath == null) continue;
            var maildir = P("storeContractID").Contains("maildir", StringComparison.OrdinalIgnoreCase);
            result.Add(new ThunderbirdAccount(server, P("name", email), email.Length > 0 ? email : P("userName"), type,
                P("hostname"), P("userName"), mailPath, maildir));
        }
        return result;
    }

    private static string? ResolveDirectory(string profile, string absolute, string relative)
    {
        if (relative.StartsWith("[ProfD]", StringComparison.Ordinal))
        {
            var p = Path.Combine(profile, relative["[ProfD]".Length..].Replace('/', Path.DirectorySeparatorChar));
            if (Directory.Exists(p)) return p;
        }
        return absolute.Length > 0 && Directory.Exists(absolute) ? absolute : null;
    }

    [GeneratedRegex("""^\s*user_pref\(\s*"((?:[^"\\]|\\.)*)"\s*,\s*(.*?)\s*\)\s*;""")]
    private static partial Regex PrefLine();

    /// <summary>Reads a prefs.js or user.js file into name → value (strings unquoted).</summary>
    public static Dictionary<string, string> ReadPrefs(string file)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        if (!File.Exists(file)) return map;
        foreach (var line in ReadShared(file).Split('\n'))
        {
            var m = PrefLine().Match(line);
            if (!m.Success) continue;
            var value = m.Groups[2].Value;
            if (value.Length >= 2 && value[0] == '"' && value[^1] == '"') value = Unescape(value[1..^1]);
            map[Unescape(m.Groups[1].Value)] = value;
        }
        return map;
    }

    private static string Unescape(string s)
    {
        if (!s.Contains('\\')) return s;
        var sb = new StringBuilder(s.Length);
        for (var i = 0; i < s.Length; i++)
        {
            if (s[i] == '\\' && i + 1 < s.Length)
            {
                i++;
                sb.Append(s[i] switch { 'n' => '\n', 't' => '\t', _ => s[i] });
            }
            else sb.Append(s[i]);
        }
        return sb.ToString();
    }

    private static Dictionary<string, Dictionary<string, string>> ReadIni(string file)
    {
        var sections = new Dictionary<string, Dictionary<string, string>>(StringComparer.OrdinalIgnoreCase);
        Dictionary<string, string>? cur = null;
        foreach (var raw in ReadShared(file).Split('\n'))
        {
            var line = raw.Trim();
            if (line.StartsWith('[') && line.EndsWith(']'))
                sections[line[1..^1]] = cur = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            else if (cur != null && line.IndexOf('=') is > 0 and var eq)
                cur[line[..eq].Trim()] = line[(eq + 1)..].Trim();
        }
        return sections;
    }

    internal static string ReadShared(string file)
    {
        using var s = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var r = new StreamReader(s, Encoding.UTF8);
        return r.ReadToEnd();
    }
}

/// <summary>
/// Drives Thunderbird for backups: starts it, closes and reopens it to make it check every
/// folder, keeps its sync settings on "download everything", and waits for downloads to settle.
/// Thunderbird is always asked to close the normal way, never killed, so nothing it is doing is lost.
/// </summary>
public static class ThunderbirdControl
{
    public static string? FindExe()
    {
        if (OperatingSystem.IsWindows())
        {
            foreach (var hive in new[] { Microsoft.Win32.Registry.CurrentUser, Microsoft.Win32.Registry.LocalMachine })
            {
                using var key = hive.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths\thunderbird.exe");
                if (key?.GetValue(null) is string p && File.Exists(p.Trim('"'))) return p.Trim('"');
            }
            foreach (var dir in new[]
                     {
                         Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                         Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
                         Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs"),
                     })
            {
                var p = Path.Combine(dir, "Mozilla Thunderbird", "thunderbird.exe");
                if (File.Exists(p)) return p;
            }
            return null;
        }
        foreach (var p in new[] { "/usr/bin/thunderbird", "/usr/local/bin/thunderbird", "/snap/bin/thunderbird" })
            if (File.Exists(p)) return p;
        return null;
    }

    /// <summary>True when Thunderbird has this profile open (it holds the profile's lock file).</summary>
    public static bool IsRunning(string profilePath)
    {
        if (OperatingSystem.IsWindows())
        {
            var lockFile = Path.Combine(profilePath, "parent.lock");
            if (!File.Exists(lockFile)) return false;
            try
            {
                using var _ = new FileStream(lockFile, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
                return false; // a stale lock left by a crash
            }
            catch (IOException) { return true; }
            catch (UnauthorizedAccessException) { return true; }
        }
        // Elsewhere Thunderbird leaves a "lock" symlink while running.
        return new FileInfo(Path.Combine(profilePath, "lock")).LinkTarget != null && Processes().Length > 0;
    }

    private static Process[] Processes() => Process.GetProcessesByName("thunderbird");

    /// <summary>Starts Thunderbird minimized with this profile and waits until it has opened it.</summary>
    public static async Task<bool> StartAsync(string exe, string profilePath, CancellationToken ct)
    {
        var psi = new ProcessStartInfo(exe) { UseShellExecute = false, WindowStyle = ProcessWindowStyle.Minimized };
        psi.ArgumentList.Add("-profile");
        psi.ArgumentList.Add(profilePath);
        using (Process.Start(psi)) { }
        for (var i = 0; i < 60; i++)
        {
            if (IsRunning(profilePath)) return true;
            await Task.Delay(500, ct);
        }
        return IsRunning(profilePath);
    }

    /// <summary>
    /// Asks Thunderbird to close, as if its window's close button was clicked, and waits for it.
    /// Returns false if it is still open (for example it is asking about an unsaved message);
    /// it is never forced.
    /// </summary>
    public static async Task<bool> CloseAsync(string profilePath, CancellationToken ct)
    {
        var asked = false;
        foreach (var p in Processes())
            using (p)
                if (p.MainWindowHandle != IntPtr.Zero) asked |= p.CloseMainWindow();
        if (!asked) return !IsRunning(profilePath);
        for (var i = 0; i < 60; i++)
        {
            await Task.Delay(500, ct);
            if (!IsRunning(profilePath) && Processes().Length == 0) return true;
        }
        return false;
    }

    private const string BlockStart = "// MailArch: begin ";
    private const string BlockEnd = "// MailArch: end ";

    /// <summary>
    /// Writes MailArch's settings for one Thunderbird account into the profile's user.js, which
    /// Thunderbird applies every time it starts: keep a copy of every message on this PC, of any
    /// age, check all folders for new mail, and check every few minutes. Returns true if anything changed.
    /// </summary>
    public static bool ApplySettings(string profilePath, string serverKey, int checkMinutes = 10)
    {
        var lines = new[]
        {
            $"user_pref(\"mail.server.{serverKey}.offline_download\", true);",
            $"user_pref(\"mail.server.{serverKey}.autosync_max_age_days\", -1);",
            $"user_pref(\"mail.server.{serverKey}.login_at_startup\", true);",
            $"user_pref(\"mail.server.{serverKey}.check_new_mail\", true);",
            $"user_pref(\"mail.server.{serverKey}.check_time\", {checkMinutes});",
            "user_pref(\"mail.server.default.autosync_offline_stores\", true);",
            "user_pref(\"mail.check_all_imap_folders_for_new\", true);",
        };
        return WriteBlock(profilePath, serverKey, lines);
    }

    /// <summary>Removes MailArch's settings for an account from user.js.</summary>
    public static bool RemoveSettings(string profilePath, string serverKey) => WriteBlock(profilePath, serverKey, null);

    private static bool WriteBlock(string profilePath, string serverKey, string[]? lines)
    {
        var file = Path.Combine(profilePath, "user.js");
        var old = File.Exists(file) ? ThunderbirdProfiles.ReadShared(file) : "";
        var nl = old.Contains("\r\n") ? "\r\n" : old.Contains('\n') ? "\n" : Environment.NewLine; // keep the file's own line endings
        var kept = new List<string>();
        var skipping = false;
        foreach (var line in old.Replace("\r\n", "\n").Split('\n'))
        {
            if (line == BlockStart + serverKey) { skipping = true; continue; }
            if (line == BlockEnd + serverKey) { skipping = false; continue; }
            if (!skipping) kept.Add(line);
        }
        while (kept.Count > 0 && kept[^1].Length == 0) kept.RemoveAt(kept.Count - 1);
        if (lines != null)
        {
            if (kept.Count > 0) kept.Add("");
            kept.Add(BlockStart + serverKey);
            kept.AddRange(lines);
            kept.Add(BlockEnd + serverKey);
        }
        var text = kept.Count == 0 ? "" : string.Join(nl, kept) + nl;
        if (text == old) return false;
        if (text.Length == 0 && File.Exists(file)) File.Delete(file);
        else File.WriteAllText(file, text);
        return true;
    }

    /// <summary>True if Thunderbird will apply these settings (it reads user.js when it starts).</summary>
    public static bool SettingsApplied(string profilePath, string serverKey)
    {
        var prefs = ThunderbirdProfiles.ReadPrefs(Path.Combine(profilePath, "prefs.js"));
        return prefs.GetValueOrDefault($"mail.server.{serverKey}.offline_download") == "true"
               && prefs.GetValueOrDefault($"mail.server.{serverKey}.autosync_max_age_days") == "-1";
    }

    /// <summary>
    /// Waits until the account's mail files have stopped changing for <paramref name="quiet"/>,
    /// or <paramref name="max"/> has passed. Returns true if they settled.
    /// </summary>
    public static async Task<bool> WaitForQuietAsync(string mailPath, TimeSpan quiet, TimeSpan max, Action<TimeSpan>? onWait, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        var last = Snapshot(mailPath);
        var since = Stopwatch.StartNew();
        while (sw.Elapsed < max)
        {
            await Task.Delay(TimeSpan.FromSeconds(quiet.TotalSeconds >= 10 ? 5 : 0.2), ct);
            var now = Snapshot(mailPath);
            if (now != last) { last = now; since.Restart(); }
            else if (since.Elapsed >= quiet) return true;
            onWait?.Invoke(sw.Elapsed);
        }
        return false;
    }

    private static (long, long, int) Snapshot(string dir)
    {
        long size = 0, ticks = 0;
        var count = 0;
        try
        {
            foreach (var f in new DirectoryInfo(dir).EnumerateFiles("*", SearchOption.AllDirectories))
            {
                size += f.Length;
                ticks = Math.Max(ticks, f.LastWriteTimeUtc.Ticks);
                count++;
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        return (size, ticks, count);
    }
}
