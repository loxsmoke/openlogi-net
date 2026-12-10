using System.Xml.Linq;
using Avalonia;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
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
    // Asked for larger than it is shown, so a logo that is mostly margin still has
    // enough pixels left once the margin is cut off.
    private const int LogoSize = 96;

    /// <summary>Alpha at or below this is a soft shadow's edge, not part of the logo.</summary>
    private const byte FaintAlpha = 8;

    /// <summary>
    /// The exe file name an application in a package runs, from the package's
    /// <c>AppxManifest.xml</c>: the <c>Application</c> element whose <c>Id</c> is
    /// <paramref name="applicationId"/> carries it as <c>Executable</c>. <c>null</c>
    /// when there is no such application or it names no executable (a web-hosted app).
    /// </summary>
    public static string? ExecutableFor(string manifestXml, string applicationId) =>
        ExecutablePathFor(manifestXml, applicationId) is { } path ? Path.GetFileName(path) : null;

    /// <summary>
    /// As <see cref="ExecutableFor"/>, but the exe's path relative to the package's
    /// install folder (<c>app\Foo.exe</c>), with backslashes.
    /// </summary>
    public static string? ExecutablePathFor(string manifestXml, string applicationId)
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
            var relative = executable.Trim().Replace('/', '\\');
            return relative.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? relative : null;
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
                foreach (var (appKey, exePath, entry) in await EntriesAsync(package))
                    apps.Add(new InstalledApp(appKey, entry.DisplayInfo.DisplayName, exePath,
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
                foreach (var (key, _, entry) in await EntriesAsync(package))
                    if (key == appKey)
                        return await LogoAsync(entry);
        }
        catch { /* gone, or the package API is unavailable */ }
        return null;
    }

    /// <summary>
    /// The full path of the exe behind profile key <paramref name="appKey"/> in package
    /// family <paramref name="familyName"/>, or <c>null</c> when the package is no longer installed.
    /// </summary>
    public static async Task<string?> ExePathAsync(string familyName, string appKey)
    {
        try
        {
            foreach (var package in new PackageManager().FindPackagesForUser("", familyName))
                foreach (var (key, exePath, _) in await EntriesAsync(package))
                    if (key == appKey)
                        return exePath;
        }
        catch { /* gone, or the package API is unavailable */ }
        return null;
    }

    /// <summary>A package's Start-menu apps, each with the profile key and full path of the exe it runs.</summary>
    private static async Task<List<(string AppKey, string ExePath, AppListEntry Entry)>> EntriesAsync(Package package)
    {
        var result = new List<(string, string, AppListEntry)>();
        if (package.IsFramework || package.IsResourcePackage || package.IsBundle)
            return result;
        var installDir = package.InstalledLocation.Path;
        var manifestPath = Path.Combine(installDir, "AppxManifest.xml");
        if (!File.Exists(manifestPath)) return result;
        var manifest = await File.ReadAllTextAsync(manifestPath);

        foreach (var entry in await package.GetAppListEntriesAsync())
        {
            // "<package family name>!<application id>"
            var id = entry.AppUserModelId;
            var bang = id.LastIndexOf('!');
            if (bang < 0) continue;
            if (ExecutablePathFor(manifest, id[(bang + 1)..]) is { } exe)
                result.Add((Path.GetFileName(exe).ToLowerInvariant(), Path.Combine(installDir, exe), entry));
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
            return TrimPadding(new Bitmap(memory));
        }
        catch { return null; }
    }

    /// <summary>
    /// The rectangle holding every visible pixel of a 32-bit image (alpha in the
    /// fourth byte of each pixel), or <c>null</c> when nothing in it is visible.
    /// </summary>
    public static PixelRect? ContentBounds(ReadOnlySpan<byte> pixels, int width, int height, int stride)
    {
        int left = width, top = height, right = -1, bottom = -1;
        for (var y = 0; y < height; y++)
        {
            var row = pixels.Slice(y * stride, width * 4);
            for (var x = 0; x < width; x++)
            {
                if (row[x * 4 + 3] <= FaintAlpha) continue;
                if (x < left) left = x;
                if (x > right) right = x;
                if (y < top) top = y;
                bottom = y;
            }
        }
        return right < 0 ? null : new PixelRect(left, top, right - left + 1, bottom - top + 1);
    }

    /// <summary>
    /// Cut the transparent margin off a logo. Many packages (Files, Game Bar, Family)
    /// ship only a logo drawn for a Start tile — a small glyph in the middle of an
    /// otherwise empty canvas — which would show as a speck at list-icon size.
    /// </summary>
    private static unsafe Bitmap TrimPadding(Bitmap logo)
    {
        try
        {
            // Pixels come out in the bitmap's own format; only the 32-bit ones with
            // alpha last are handled (what a decoded PNG is).
            var format = logo.Format ?? PixelFormat.Bgra8888;
            if (format != PixelFormat.Bgra8888 && format != PixelFormat.Rgba8888) return logo;

            var size = logo.PixelSize;
            var stride = size.Width * 4;
            var pixels = new byte[stride * size.Height];
            fixed (byte* buffer = pixels)
                logo.CopyPixels(new PixelRect(size), (nint)buffer, pixels.Length, stride);
            if (ContentBounds(pixels, size.Width, size.Height, stride) is not { } bounds
                || (bounds.Width == size.Width && bounds.Height == size.Height))
                return logo;

            var trimmed = new WriteableBitmap(bounds.Size, new Vector(96, 96), format,
                logo.AlphaFormat ?? AlphaFormat.Premul);
            using (var target = trimmed.Lock())
                for (var y = 0; y < bounds.Height; y++)
                    pixels.AsSpan((bounds.Y + y) * stride + bounds.X * 4, bounds.Width * 4)
                        .CopyTo(new Span<byte>((void*)(target.Address + y * target.RowBytes), bounds.Width * 4));
            logo.Dispose();
            return trimmed;
        }
        catch { return logo; }
    }
}
