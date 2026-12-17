using MailArch.Core.Storage;

namespace MailArch.Core.Web;

public sealed class WebRunResult
{
    public int Saved { get; set; }
    public int Failed { get; set; }
    public int NotReached { get; set; }
    public int Refused { get; set; }
    /// <summary>The network self-check inside the sandbox did not pass: nothing from this run was kept.</summary>
    public bool CheckFailed { get; set; }
    /// <summary>One line on how the connection was checked, for the History page.</summary>
    public string Check { get; set; } = "";
    public string? Error { get; set; }
}

/// <summary>The platform-neutral half of a capture run: what to send, and what to keep from what came back.</summary>
public static class WebCaptureJobs
{
    public static (CaptureJob job, List<CaptureItem> items) Build(IEnumerable<WebEntry> batch, CaptureConnection connection, WebImportLimits? limits = null)
    {
        limits ??= WebImportLimits.Default;
        var items = batch.Select((w, i) => new CaptureItem(i + 1, w.Id, w.Url, w.Kind)).ToList();
        var job = new CaptureJob
        {
            Connection = connection,
            MaxPageBytes = limits.MaxPageBytes, MaxImageBytes = limits.MaxImageBytes, MaxShotBytes = limits.MaxShotBytes,
            Items = items.Select(i => new CaptureJobItem { N = i.N, Url = i.Url, Kind = i.Kind }).ToList(),
        };
        return (job, items);
    }

    /// <summary>Did the sandbox prove its network was locked down for this connection?</summary>
    public static bool Passed(CaptureDone? d, CaptureConnection connection) =>
        d != null && d.Connection == connection && d.HomeNetworkBlocked && (connection != CaptureConnection.Tor || d.TorConnected && d.DirectBlocked);

    private static void Keep(MailArchive archive, ImportedItem item, DateTimeOffset now)
    {
        if (item.Ok) archive.SaveWeb(item.Item.WebId, item.Content!, item.ContentType!, item.Title, item.Shot, now, item.FinalUrl);
        else archive.WebFailed(item.Item.WebId, item.Error ?? "not saved", item.Permanent, now);
    }

    /// <summary>Reads the results folder and keeps each item as soon as it passes its checks (nothing at all unless the network check passed).</summary>
    public static (WebRunResult result, ImportReport report) ImportAndApply(MailArchive archive, string outDir, IReadOnlyList<CaptureItem> items,
        CaptureConnection connection, DateTimeOffset now, WebImportLimits? limits = null)
    {
        var report = WebImport.Import(outDir, items, limits, done => Passed(done, connection), item => Keep(archive, item, now));
        var result = new WebRunResult
        {
            Saved = report.OkCount, Failed = report.FailedCount, NotReached = report.Missing.Count, Refused = report.Rejected.Count,
            Check = Describe(report.Done, connection), Error = report.Done?.Error,
        };
        if (!Passed(report.Done, connection))
        {
            result.CheckFailed = true;
            result.Error ??= "The sandbox did not report a passing network check, so nothing was kept.";
        }
        return (result, report);
    }

    /// <summary>
    /// Keeps what passed the import checks. If the sandbox did not report a passing network
    /// self-check, nothing is kept: the run is treated as if it had not happened.
    /// </summary>
    public static WebRunResult Apply(MailArchive archive, ImportReport report, CaptureConnection connection, DateTimeOffset now)
    {
        var result = new WebRunResult { NotReached = report.Missing.Count, Refused = report.Rejected.Count, Check = Describe(report.Done, connection) };
        var d = report.Done;
        if (!Passed(d, connection))
        {
            result.CheckFailed = true;
            result.Error = d?.Error ?? "The sandbox did not report a passing network check, so nothing was kept.";
            result.NotReached = report.Items.Count + report.Missing.Count;
            return result;
        }
        result.Error = d!.Error;

        foreach (var item in report.Items)
        {
            Keep(archive, item, now);
            if (item.Ok) result.Saved++; else result.Failed++;
        }
        return result;
    }

    public static string Describe(CaptureDone? d, CaptureConnection connection)
    {
        if (d == null) return "No report from the sandbox";
        var parts = new List<string>();
        if (connection == CaptureConnection.Tor) parts.Add(d.TorConnected ? "Tor connected" : "Tor NOT confirmed");
        else parts.Add("Normal connection");
        parts.Add(d.HomeNetworkBlocked ? "home network blocked" : "home network NOT confirmed blocked");
        if (connection == CaptureConnection.Tor) parts.Add(d.DirectBlocked ? "no way out except Tor" : "direct internet NOT confirmed blocked");
        var ok = d.HomeNetworkBlocked && (connection != CaptureConnection.Tor || d.TorConnected && d.DirectBlocked);
        return string.Join(", ", parts) + (ok ? " ✓" : " ✗");
    }
}
