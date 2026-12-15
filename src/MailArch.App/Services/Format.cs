using System.Globalization;
using MailArch.Core;

namespace MailArch.App.Services;

public static class Format
{
    public static string Bytes(long b) => b switch
    {
        < 1024 => $"{b} B",
        < 1024 * 1024 => $"{b / 1024.0:0.#} KB",
        < 1024L * 1024 * 1024 => $"{b / 1048576.0:0.#} MB",
        _ => $"{b / 1073741824.0:0.##} GB",
    };

    /// <summary>"Today 14:02", "Yesterday 18:00", "Thu 14:02" within a week, else "3 Dec 2026".</summary>
    public static string ListDate(DateTimeOffset d)
    {
        var local = d.LocalDateTime;
        var today = DateTime.Today;
        if (local.Date == today) return local.ToString("t", CultureInfo.CurrentCulture);
        if (local.Date == today.AddDays(-1)) return "Yesterday";
        if (local.Date > today.AddDays(-7)) return local.ToString("ddd", CultureInfo.CurrentCulture) + " " + local.ToString("t", CultureInfo.CurrentCulture);
        if (local.Year == today.Year) return local.ToString("d MMM", CultureInfo.CurrentCulture);
        return local.ToString("d MMM yyyy", CultureInfo.CurrentCulture);
    }

    public static string When(DateTime local)
    {
        var today = DateTime.Today;
        var time = local.ToString("t", CultureInfo.CurrentCulture);
        if (local <= DateTime.Now.AddSeconds(30)) return "now";
        if (local.Date == today) return "today at " + time;
        if (local.Date == today.AddDays(1)) return "tomorrow at " + time;
        return local.ToString("ddd d MMM", CultureInfo.CurrentCulture) + " at " + time;
    }

    public static string RunTime(DateTimeOffset d)
    {
        var local = d.LocalDateTime;
        var t = local.ToString("t", CultureInfo.CurrentCulture);
        if (local.Date == DateTime.Today) return "Today " + t;
        if (local.Date == DateTime.Today.AddDays(-1)) return "Yesterday " + t;
        return local.ToString("d MMM", CultureInfo.CurrentCulture) + " " + t;
    }

    public static string Duration(TimeSpan t) =>
        t.TotalHours >= 1 ? $"{(int)t.TotalHours}h {t.Minutes:00}m" : $"{(int)t.TotalMinutes}m {t.Seconds:00}s";

    public static string ProviderLetter(ProviderKind p) => p switch
    {
        ProviderKind.Gmail => "G",
        ProviderKind.Microsoft => "O",
        ProviderKind.Yahoo => "Y",
        ProviderKind.ICloud => "i",
        ProviderKind.ProtonBridge => "P",
        ProviderKind.Aol => "A",
        ProviderKind.Zoho => "Z",
        ProviderKind.Fastmail => "F",
        ProviderKind.Gmx => "G",
        ProviderKind.Yandex => "Y",
        ProviderKind.MailCom => "M",
        ProviderKind.Pop3 => "P3",
        ProviderKind.Thunderbird => "T",
        ProviderKind.ForwardReceiver => "→",
        ProviderKind.LocalFolder => "F",
        _ => "@",
    };

    public static string ProviderColor(ProviderKind p) => p switch
    {
        ProviderKind.Gmail => "#D93025",
        ProviderKind.Microsoft => "#0F6CBD",
        ProviderKind.Yahoo => "#6001D2",
        ProviderKind.ICloud => "#3D3D3D",
        ProviderKind.ProtonBridge => "#6D4AFF",
        ProviderKind.Aol => "#0B5CAD",
        ProviderKind.Zoho => "#E42527",
        ProviderKind.Fastmail => "#0067B9",
        ProviderKind.Gmx => "#1C449B",
        ProviderKind.Yandex => "#FC3F1D",
        ProviderKind.MailCom => "#004788",
        ProviderKind.Thunderbird => "#0A84FF",
        ProviderKind.ForwardReceiver => "#F38020",
        ProviderKind.LocalFolder => "#6B6B6B",
        _ => "#5F6368",
    };
}
