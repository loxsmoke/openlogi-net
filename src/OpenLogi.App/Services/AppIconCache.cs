using System.Collections.Concurrent;
using Avalonia.Media.Imaging;
using OpenLogi.Core.Config;

namespace OpenLogi.App.Services;

/// <summary>
/// App-profile icons, kept for the session. A packaged app's comes from its package
/// logo; any other from its exe. <c>null</c> — the package is gone, the file is
/// missing, or it has no icon — means "show the generic app shape".
/// </summary>
public static class AppIconCache
{
    private const int IconSize = 48;
    private static readonly ConcurrentDictionary<string, Bitmap?> Icons = new(StringComparer.Ordinal);

    /// <summary>Remember an icon the picker already loaded, so the new tile shows it at once.</summary>
    public static void Remember(string appKey, Bitmap? icon)
    {
        if (icon is not null) Icons[appKey] = icon;
    }

    /// <summary>The icon for <paramref name="profile"/> (stored under <paramref name="appKey"/>), loaded off the UI thread.</summary>
    public static async Task<Bitmap?> ForProfileAsync(string appKey, AppProfile profile)
    {
        if (Icons.TryGetValue(appKey, out var cached)) return cached;
        Bitmap? icon = null;
        try
        {
            if (profile.Package is { } family)
                icon = await Task.Run(() => PackagedApps.LogoAsync(family, appKey));
            else if (profile.Path is { } path)
                icon = await Task.Run(() => ShellInterop.ExeIcon(path, IconSize));
        }
        catch { /* no icon */ }
        Icons[appKey] = icon;
        return icon;
    }
}
