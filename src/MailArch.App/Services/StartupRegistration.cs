using Microsoft.Win32;

namespace MailArch.App.Services;

/// <summary>Adds or removes MailArch from the current user's Windows startup list.</summary>
public static class StartupRegistration
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ValueName = "MailArch";

    public static void Apply(bool enabled)
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKey, writable: true) ?? Registry.CurrentUser.CreateSubKey(RunKey);
            var exe = Environment.ProcessPath;
            if (enabled && exe != null)
                key.SetValue(ValueName, $"\"{exe}\" --tray");
            else if (key.GetValue(ValueName) != null)
                key.DeleteValue(ValueName);
        }
        catch (Exception)
        {
            // Group policy can block this; the setting simply has no effect then.
        }
    }
}
