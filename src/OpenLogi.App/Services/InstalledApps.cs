using System.Diagnostics;
using Avalonia.Media.Imaging;
using OpenLogi.Core.Config;
using OpenLogi.Input;

namespace OpenLogi.App.Services;

/// <summary>
/// One application the profile picker can offer. <see cref="AppKey"/> is what a
/// running program is matched by (<see cref="AppProfile.KeyFromPath"/>);
/// <see cref="Path"/> is the full path of its exe; a packaged app also has
/// <see cref="Package"/>, and its icon comes from the package rather than the exe.
/// </summary>
public sealed record InstalledApp(string AppKey, string Name, string? Path, string? Package, Bitmap? Icon);

/// <summary>
/// The applications a profile can be added for: installed packaged apps, Start-menu
/// shortcuts, and whatever currently has a window open.
/// </summary>
public static class InstalledApps
{
    private const int IconSize = 48;

    /// <summary>The last scan's full list (nothing left out), kept for the session.</summary>
    private static IReadOnlyList<InstalledApp>? _cached;

    /// <summary>
    /// The apps of all three sources, merged, leaving out <paramref name="excludeKeys"/>
    /// — the apps that already have a profile. The scan (off the UI thread) runs the
    /// first time and when <paramref name="rescan"/> is set; otherwise the list of the
    /// last scan is reused, so an app installed or started since needs a rescan to show.
    /// </summary>
    public static async Task<IReadOnlyList<InstalledApp>> ScanAsync(IReadOnlyCollection<string> excludeKeys, bool rescan)
    {
        if (rescan || _cached is not { } all)
        {
            var packaged = Task.Run(PackagedApps.ScanAsync);
            var shortcuts = RunSta(ScanStartMenu);
            var running = Task.Run(ScanRunning);
            _cached = all = Merge(await packaged, await shortcuts, await running, excludeKeys: []);
        }
        return excludeKeys.Count == 0 ? all : [.. all.Where(a => !excludeKeys.Contains(a.AppKey))];
    }

    /// <summary>
    /// One list from the three sources. When several sources know the same app, the
    /// entry comes from the first that has it — packaged app, then Start-menu
    /// shortcut, then running process (the earlier ones carry the better name and
    /// icon). Sorted by name. Never offered: apps in <paramref name="excludeKeys"/>,
    /// OpenLogi itself, and the UWP frame host (it stands in for whichever UWP app
    /// it is hosting, never an app of its own).
    /// </summary>
    public static IReadOnlyList<InstalledApp> Merge(
        IEnumerable<InstalledApp> packaged, IEnumerable<InstalledApp> shortcuts, IEnumerable<InstalledApp> running,
        IReadOnlyCollection<string> excludeKeys)
    {
        var self = Environment.ProcessPath is { } own ? AppProfile.KeyFromPath(own) : null;
        var byKey = new Dictionary<string, InstalledApp>(StringComparer.Ordinal);
        foreach (var app in packaged.Concat(shortcuts).Concat(running))
        {
            if (app.AppKey.Length == 0 || app.AppKey == self || app.AppKey == ForegroundApp.FrameHostExe) continue;
            if (excludeKeys.Contains(app.AppKey)) continue;
            byKey.TryAdd(app.AppKey, app);
        }
        return [.. byKey.Values.OrderBy(a => a.Name, StringComparer.CurrentCultureIgnoreCase)];
    }

    /// <summary>The entry for an exe the user browsed to.</summary>
    public static InstalledApp FromExe(string exePath) =>
        new(AppProfile.KeyFromPath(exePath), ExeName(exePath), exePath, Package: null, ShellInterop.ExeIcon(exePath, IconSize));

    /// <summary>A program's name as its exe describes it, else its file name without the extension.</summary>
    public static string ExeName(string exePath)
    {
        try
        {
            if (FileVersionInfo.GetVersionInfo(exePath).FileDescription is { } description
                && !string.IsNullOrWhiteSpace(description))
                return description.Trim();
        }
        catch { /* unreadable: fall through to the file name */ }
        return System.IO.Path.GetFileNameWithoutExtension(exePath);
    }

    /// <summary>Start-menu shortcuts of all users and the current user, resolved to their target exe.</summary>
    private static List<InstalledApp> ScanStartMenu()
    {
        var apps = new List<InstalledApp>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var folder in new[] { Environment.SpecialFolder.CommonPrograms, Environment.SpecialFolder.Programs })
        {
            var root = Environment.GetFolderPath(folder);
            if (string.IsNullOrEmpty(root) || !Directory.Exists(root)) continue;
            IEnumerable<string> links;
            try
            {
                links = Directory.EnumerateFiles(root, "*.lnk", new EnumerationOptions
                {
                    RecurseSubdirectories = true,
                    IgnoreInaccessible = true,
                });
            }
            catch { continue; }

            foreach (var link in links)
            {
                try
                {
                    if (ShellInterop.ShortcutTarget(link) is not { } target
                        || !target.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
                        || !File.Exists(target))
                        continue;
                    var key = AppProfile.KeyFromPath(target);
                    if (!seen.Add(key)) continue;
                    apps.Add(new InstalledApp(key, System.IO.Path.GetFileNameWithoutExtension(link), target,
                        Package: null, ShellInterop.ExeIcon(target, IconSize)));
                }
                catch { /* one unreadable shortcut must not end the scan */ }
            }
        }
        return apps;
    }

    /// <summary>
    /// Programs that currently own a visible, titled top-level window. A window owned
    /// by the UWP frame host is resolved to the app inside it, the same way the agent
    /// resolves the foreground window.
    /// </summary>
    private static List<InstalledApp> ScanRunning()
    {
        var paths = new Dictionary<string, string>(StringComparer.Ordinal);
        try
        {
            Native.EnumWindows((hwnd, _) =>
            {
                if (!Native.IsWindowVisible(hwnd) || Native.GetWindowTextLengthW(hwnd) == 0) return true;
                Native.GetWindowThreadProcessId(hwnd, out var pid);
                if (pid != 0 && ForegroundApp.PathForWindow(hwnd, pid) is { } path)
                    paths.TryAdd(AppProfile.KeyFromPath(path), path);
                return true;
            }, nint.Zero);
        }
        catch { /* no desktop: nothing is running as far as the picker is concerned */ }

        var apps = new List<InstalledApp>();
        foreach (var (key, path) in paths)
            apps.Add(new InstalledApp(key, ExeName(path), path, Package: null, ShellInterop.ExeIcon(path, IconSize)));
        return apps;
    }

    /// <summary>Run <paramref name="work"/> on its own STA thread (the shell's shortcut reader wants one).</summary>
    private static Task<T> RunSta<T>(Func<T> work)
    {
        var done = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try { done.SetResult(work()); }
            catch (Exception e) { done.SetException(e); }
        })
        { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return done.Task;
    }
}
