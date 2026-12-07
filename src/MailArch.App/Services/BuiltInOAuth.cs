using System.Reflection;

namespace MailArch.App.Services;

/// <summary>OAuth client IDs compiled into this build, if any (see MailArchMicrosoftClientId in the csproj).</summary>
public static class BuiltInOAuth
{
    /// <summary>Microsoft public-client ID shipped with the app, or null when the build has none.</summary>
    public static string? MicrosoftClientId { get; } = Read("MicrosoftClientId");

    private static string? Read(string key)
    {
        var value = typeof(BuiltInOAuth).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
            .FirstOrDefault(a => a.Key == key)?.Value?.Trim();
        return Guid.TryParse(value, out _) ? value : null;
    }
}
