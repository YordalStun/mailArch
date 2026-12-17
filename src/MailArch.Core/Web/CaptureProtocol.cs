using System.Text.Json;
using System.Text.Json.Serialization;

namespace MailArch.Core.Web;

/// <summary>
/// How the app and the capture tool inside Windows Sandbox talk. There is no other channel:
/// the app writes <c>job.json</c> into a folder the sandbox can only read, and the tool writes
/// its results into a separate empty folder, which the app reads only after the sandbox has
/// shut down. Everything in that folder is treated as hostile (see WebImport).
///
/// Results folder, flat, nothing else allowed:
///   progress.json        - while running: how far it got
///   done.json            - at the end: the network self-check and any fatal error
///   log.txt              - what the tool did (its console), for troubleshooting
///   N.meta               - for job item N: what happened (JSON, <see cref="CaptureMeta"/>)
///   N.body               - the image, or the page as MHTML (or HTML)
///   N.shot               - pages only: a picture of the page (JPEG or PNG)
/// </summary>
public static class CaptureProtocol
{
    public const string JobFile = "job.json";
    public const string ProgressFile = "progress.json";
    public const string DoneFile = "done.json";
    /// <summary>The capture tool's console, for troubleshooting. Kept only as plain text in MailArch's logs folder.</summary>
    public const string LogFile = "log.txt";

#if !CAPTURE_TOOL
    public static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        MaxDepth = 6,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
    };
#endif
}

public enum WebKind { Image = 1, Page = 2 }

public enum CaptureConnection { Tor, Direct }

/// <summary>Written by the app, read by the capture tool.</summary>
public sealed class CaptureJob
{
    public int Version { get; set; } = 1;
    public CaptureConnection Connection { get; set; } = CaptureConnection.Tor;
    /// <summary>Seconds one page may take.</summary>
    public int PageTimeout { get; set; } = 45;
    /// <summary>Pictures downloaded at the same time.</summary>
    public int ImageParallel { get; set; } = 12;
    /// <summary>Pages open at the same time (each in its own browser tab).</summary>
    public int PageParallel { get; set; } = 4;
    /// <summary>After this many minutes no new item is started, so the run ends cleanly and what was saved is kept (0 = no limit).</summary>
    public int TimeLimitMinutes { get; set; }
    /// <summary>Show each page in a browser window on the sandbox's screen while it is saved, and the tool's log in a window.</summary>
    public bool ShowPages { get; set; }
    public long MaxPageBytes { get; set; } = 10L * 1024 * 1024;
    public long MaxImageBytes { get; set; } = 5L * 1024 * 1024;
    public long MaxShotBytes { get; set; } = 3L * 1024 * 1024;
    public List<CaptureJobItem> Items { get; set; } = [];
}

public sealed class CaptureJobItem
{
    public int N { get; set; }
    public string Url { get; set; } = "";
    public WebKind Kind { get; set; }
}

/// <summary>Written by the capture tool for each item. Untrusted.</summary>
public sealed class CaptureMeta
{
    public bool Ok { get; set; }
    public int Status { get; set; }
    public string? Type { get; set; }
    public string? Title { get; set; }
    public string? FinalUrl { get; set; }
    public string? Error { get; set; }
    /// <summary>The address is gone (404, 410, no such site): do not try again.</summary>
    public bool Permanent { get; set; }
}

/// <summary>The capture tool's progress, read by the app while it runs. Untrusted.</summary>
public sealed class CaptureProgress
{
    public int Done { get; set; }
    public int Total { get; set; }
    public string? Stage { get; set; }
}

/// <summary>The capture tool's final report. Untrusted, and only ever used for display and to stop early.</summary>
public sealed class CaptureDone
{
    public CaptureConnection Connection { get; set; }
    /// <summary>Tor started and a Tor relay check confirmed the traffic goes through Tor.</summary>
    public bool TorConnected { get; set; }
    /// <summary>Addresses on the home network (and the PC itself) could not be reached.</summary>
    public bool HomeNetworkBlocked { get; set; }
    /// <summary>With Tor: the internet could not be reached except through Tor.</summary>
    public bool DirectBlocked { get; set; }
    public string? Error { get; set; }
    public List<string>? Checks { get; set; }
}
