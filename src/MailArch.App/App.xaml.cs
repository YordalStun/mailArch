using System.Windows;
using System.Windows.Threading;
using MailArch.App.Services;

namespace MailArch.App;

public partial class App : Application
{
    private SingleInstance? _instance;
    private TrayIcon? _tray;
    private MainWindow? _window;
    private bool _exiting;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        _instance = new SingleInstance(() => Dispatcher.BeginInvoke(ShowMainWindow));
        if (!_instance.IsFirst)
        {
            _instance.SignalFirstInstance();
            Shutdown();
            return;
        }

        DispatcherUnhandledException += OnUnhandled;
        var startHidden = e.Args.Contains("--tray", StringComparer.OrdinalIgnoreCase);
        try
        {
            AppHost.Start(atStartup: startHidden);
        }
        catch (Exception ex)
        {
            MessageBox.Show($"MailArch could not open its archive at\n{AppHost.Settings.ArchivePath}\n\n{ex.Message}",
                "MailArch", MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown(1);
            return;
        }
        StartupRegistration.Apply(AppHost.Settings.StartWithWindows);
        _tray = new TrayIcon(ShowMainWindow, () => ExitApp());
        if (!startHidden) ShowMainWindow();
    }

    public void ShowMainWindow()
    {
        if (_window == null)
        {
            _window = new MainWindow();
            _window.Closing += (_, args) =>
            {
                if (_exiting) return;
                args.Cancel = true; // closing hides to the tray; backups keep running
                _window.Hide();
                _tray?.TellAboutTray();
            };
        }
        _window.Show();
        if (_window.WindowState == WindowState.Minimized) _window.WindowState = WindowState.Normal;
        _window.Activate();
    }

    public bool ExitApp()
    {
        if (AppHost.Engine.IsRunning &&
            MessageBox.Show("A backup is running. Stop it and exit? Everything downloaded so far is kept.", "MailArch",
                MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
            return false;
        _exiting = true;
        _window?.Close();
        _tray?.Dispose();
        AppHost.Stop();
        _instance?.Dispose();
        _instance = null;
        Shutdown();
        return true;
    }

    private void OnUnhandled(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        MessageBox.Show(e.Exception.Message, "MailArch", MessageBoxButton.OK, MessageBoxImage.Warning);
        e.Handled = true;
    }
}
