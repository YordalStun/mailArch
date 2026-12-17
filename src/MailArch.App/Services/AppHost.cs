using System.Net.Http;
using MailArch.Core;
using MailArch.Core.Export;
using MailArch.Core.Storage;
using MailArch.Sync;

namespace MailArch.App.Services;

/// <summary>The app's long-lived services, created once at startup.</summary>
public static class AppHost
{
    public static AppSettings Settings { get; private set; } = new();
    public static MailArchive Archive { get; private set; } = null!;
    public static BackupEngine Engine { get; private set; } = null!;
    public static Scheduler Scheduler { get; private set; } = null!;
    public static CredentialService Credentials { get; private set; } = null!;
    public static OAuthClient OAuth { get; private set; } = null!;
    public static ISecretProtector Protector { get; } = new DpapiProtector();
    public static Exporter Exporter { get; private set; } = null!;
    public static OptimizerService Optimizer { get; private set; } = null!;
    public static WebCaptureService WebCapture { get; private set; } = null!;
    public static HttpClient Http { get; } = new() { Timeout = TimeSpan.FromSeconds(60) };

    /// <summary>Raised on the UI thread when accounts or folders change (added, edited, synced).</summary>
    public static event Action? ArchiveChanged;

    public static void Start(bool atStartup)
    {
        Settings = AppSettings.Load();
        Archive = MailArchive.Open(Settings.ArchivePath, Settings.Compression);
        OAuth = new OAuthClient(Http);
        Credentials = new CredentialService(Protector, OAuth, Archive);
        Engine = new BackupEngine(Archive, Credentials, () => Settings);
        Exporter = new Exporter(Archive);
        Optimizer = new OptimizerService(Archive);
        WebCapture = new WebCaptureService(Archive);
        Engine.Completed += _ =>
        {
            RaiseArchiveChanged();
            System.Windows.Application.Current?.Dispatcher.BeginInvoke(() =>
            {
                if (Settings.AutoOptimize) Optimizer.Start(automatic: true);
                if (Settings.WebCapture) WebCapture.Start(automatic: true); // does nothing until the add-on is set up
            });
        };
        Scheduler = new Scheduler(Engine, () => Settings, LastRunStart);
        Scheduler.Start(atStartup);
    }

    public static DateTime? LastRunStart()
    {
        var last = Archive.GetRuns(1).FirstOrDefault();
        return last?.Started.LocalDateTime;
    }

    public static void SaveSettings()
    {
        Settings.Save();
        Archive.Level = Settings.Compression;
        StartupRegistration.Apply(Settings.StartWithWindows);
    }

    public static void RaiseArchiveChanged()
    {
        var d = System.Windows.Application.Current?.Dispatcher;
        if (d == null) return;
        if (d.CheckAccess()) ArchiveChanged?.Invoke();
        else d.BeginInvoke(() => ArchiveChanged?.Invoke());
    }

    public static void Stop()
    {
        Scheduler?.Dispose();
        Optimizer?.StopAndWait(TimeSpan.FromSeconds(10));
        WebCapture?.StopAndWait(TimeSpan.FromSeconds(10));
        if (Engine?.IsRunning == true)
        {
            Engine.Cancel();
            try { Engine.RunAsync(RunTrigger.Manual).Wait(TimeSpan.FromSeconds(10)); } catch { }
        }
        Archive?.Dispose();
    }
}
