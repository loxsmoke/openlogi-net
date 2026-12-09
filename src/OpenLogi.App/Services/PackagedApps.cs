using System.Xml.Linq;
using Avalonia.Media.Imaging;
using Windows.ApplicationModel;
using Windows.ApplicationModel.Core;
using Windows.Management.Deployment;

namespace OpenLogi.App.Services;

/// <summary>
/// Installed Store/MSIX apps, for the profile picker. These have no Start-menu
/// <c>.lnk</c>, so the shortcut scan never sees them — UWP apps (Calculator,
/// Settings) and packaged desktop apps (Windows Terminal, Notepad) alike. Listed
/// through Windows' package API, which gives each app's localized name and logo;
/// the exe name (the profile key) is read from the package's manifest.
/// </summary>
internal static class PackagedApps
{
    private const int LogoSize = 48;

    /// <summary>
    /// The exe file name an application in a package runs, from the package's
    /// <c>AppxManifest.xml</c>: the <c>Application</c> element whose <c>Id</c> is
    /// <paramref name="applicationId"/> carries it as <c>Executable</c>. <c>null</c>
    /// when there is no such application or it names no executable (a web-hosted app).
    /// </summary>
    public static string? ExecutableFor(string manifestXml, string applicationId)
    {
        XDocument doc;
        try { doc = XDocument.Parse(manifestXml); }
        catch { return null; }
        foreach (var app in doc.Descendants().Where(e => e.Name.LocalName == "Application"))
        {
            if (!string.Equals((string?)app.Attribute("Id"), applicationId, StringComparison.OrdinalIgnoreCase))
                continue;
            var executable = (string?)app.Attribute("Executable");
            if (string.IsNullOrWhiteSpace(executable)) return null;
            // May be a path inside the package ("app\Foo.exe").
            var file = Path.GetFileName(executable.Replace('/', '\\'));
            return file.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? file : null;
        }
        return null;
    }

    /// <summary>Every Start-menu app of the current user's installed packages. Never throws.</summary>
    public static async Task<List<InstalledApp>> ScanAsync()
    {
        var apps = new List<InstalledApp>();
        IEnumerable<Package> packages;
        try { packages = new PackageManager().FindPackagesForUser(""); }
        catch { return apps; }

        foreach (var package in packages)
        {
            try
            {
                foreach (var (appKey, entry) in await EntriesAsync(package))
                    apps.Add(new InstalledApp(appKey, entry.DisplayInfo.DisplayName, Path: null,
                        Package: package.Id.FamilyName, Icon: await LogoAsync(entry)));
            }
            catch { /* a broken or half-removed package: skip it */ }
        }
        return apps;
    }

    /// <summary>
    /// The logo of the app with profile key <paramref name="appKey"/> in package family
    /// <paramref name="familyName"/>, or <c>null</c> when the package is no longer installed.
    /// </summary>
    public static async Task<Bitmap?> LogoAsync(string familyName, string appKey)
    {
        try
        {
            foreach (var package in new PackageManager().FindPackagesForUser("", familyName))
                foreach (var (key, entry) in await EntriesAsync(package))
                    if (key == appKey)
                        return await LogoAsync(entry);
        }
        catch { /* gone, or the package API is unavailable */ }
        return null;
    }

    /// <summary>A package's Start-menu apps, each with the profile key of the exe it runs.</summary>
    private static async Task<List<(string AppKey, AppListEntry Entry)>> EntriesAsync(Package package)
    {
        var result = new List<(string, AppListEntry)>();
        if (package.IsFramework || package.IsResourcePackage || package.IsBundle)
            return result;
        var manifestPath = Path.Combine(package.InstalledLocation.Path, "AppxManifest.xml");
        if (!File.Exists(manifestPath)) return result;
        var manifest = await File.ReadAllTextAsync(manifestPath);

        foreach (var entry in await package.GetAppListEntriesAsync())
        {
            // "<package family name>!<application id>"
            var id = entry.AppUserModelId;
            var bang = id.LastIndexOf('!');
            if (bang < 0) continue;
            if (ExecutableFor(manifest, id[(bang + 1)..]) is { } exe)
                result.Add((exe.ToLowerInvariant(), entry));
        }
        return result;
    }

    private static async Task<Bitmap?> LogoAsync(AppListEntry entry)
    {
        try
        {
            var reference = entry.DisplayInfo.GetLogo(new global::Windows.Foundation.Size(LogoSize, LogoSize));
            using var source = await reference.OpenReadAsync();
            using var stream = source.AsStreamForRead();
            var memory = new MemoryStream();
            await stream.CopyToAsync(memory);
            memory.Position = 0;
            return new Bitmap(memory);
        }
        catch { return null; }
    }
}
