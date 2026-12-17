using System.Text.Json;
using System.Text.Json.Serialization;

namespace MailArch.Core;

public enum ScheduleKind { EveryHours = 0, DailyAt = 1, Manual = 2 }

public enum NotifyMode { ErrorsOnly = 0, Always = 1, Never = 2 }

public sealed class AppSettings
{
    public string ArchivePath { get; set; } = DefaultArchivePath();
    public ScheduleKind Schedule { get; set; } = ScheduleKind.EveryHours;
    public int EveryHours { get; set; } = 6;
    /// <summary>Local time of day for <see cref="ScheduleKind.DailyAt"/>, "HH:mm".</summary>
    public string DailyAt { get; set; } = "02:30";
    public bool RunOnStartup { get; set; } = true;
    public bool StartWithWindows { get; set; } = true;
    public CompressionLevel Compression { get; set; } = CompressionLevel.Maximum;
    /// <summary>After each backup, pack new mail together with similar mail and free unused space.</summary>
    public bool AutoOptimize { get; set; } = true;
    public string LastOptimize { get; set; } = "";
    public int ParallelAccounts { get; set; } = 3;
    public NotifyMode Notify { get; set; } = NotifyMode.ErrorsOnly;
    /// <summary>Do not download individual messages bigger than this (0 = no limit).</summary>
    public long MaxMessageBytes { get; set; }
    public bool LoadRemoteImages { get; set; }
    /// <summary>Save the pictures emails show and the pages they link to (needs the web capture add-on set up).</summary>
    public bool WebCapture { get; set; } = true;
    /// <summary>How the sandbox reaches the web: through Tor (default), or a normal connection.</summary>
    public Web.CaptureConnection WebConnection { get; set; } = Web.CaptureConnection.Tor;
    /// <summary>Stop saving pages once saved web content uses this many GB (pictures carry on).</summary>
    public int WebPageBudgetGB { get; set; } = 20;
    /// <summary>A page that fails twice through Tor gets one last try over a normal connection.</summary>
    public bool WebRetryDirect { get; set; }
    /// <summary>Show the pages on the Windows Sandbox screen while they are saved.</summary>
    public bool WebShowPages { get; set; } = true;
    public string LastWebCapture { get; set; } = "";
    public string LastWebCheck { get; set; } = "";
    /// <summary>OAuth client registrations, remembered so they are entered once.</summary>
    public string? GoogleClientId { get; set; }
    public string? GoogleClientSecret { get; set; }
    public string? MicrosoftClientId { get; set; }

    public static string DefaultArchivePath() =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MailArch", "Archive");

    public static string SettingsFile() =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MailArch", "settings.json");

    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true, Converters = { new JsonStringEnumConverter() } };

    public static AppSettings Load(string? file = null)
    {
        file ??= SettingsFile();
        try
        {
            if (File.Exists(file))
                return JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(file), Json) ?? new AppSettings();
        }
        catch (JsonException) { /* a damaged file falls back to defaults */ }
        return new AppSettings();
    }

    public void Save(string? file = null)
    {
        file ??= SettingsFile();
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        var tmp = file + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(this, Json));
        File.Move(tmp, file, overwrite: true);
    }

    /// <summary>
    /// When the next scheduled backup is due, given the last run's start time (local clock).
    /// Returns null for manual-only schedules.
    /// </summary>
    public DateTime? NextRun(DateTime? lastRunStart, DateTime now)
    {
        switch (Schedule)
        {
            case ScheduleKind.EveryHours:
                var hours = Math.Clamp(EveryHours, 1, 168);
                if (lastRunStart == null) return now;
                var next = lastRunStart.Value.AddHours(hours);
                return next < now ? now : next;
            case ScheduleKind.DailyAt:
                var time = TimeOnly.TryParse(DailyAt, out var t) ? t : new TimeOnly(2, 30);
                var today = now.Date + time.ToTimeSpan();
                var candidate = now < today ? today : today.AddDays(1);
                // Missed today's slot (PC was off) and no run since: catch up now.
                if (lastRunStart != null && now >= today && lastRunStart < today) return now;
                if (lastRunStart == null && now >= today) return now;
                return candidate;
            default:
                return null;
        }
    }
}
