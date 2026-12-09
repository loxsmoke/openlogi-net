using OpenLogi.Core.Config;

namespace OpenLogi.Input;

/// <summary>
/// Which application is in front — the one whose profile the mouse should use.
/// </summary>
public static class ForegroundApp
{
    /// <summary>The process that hosts every UWP app's top-level window (lower-cased file name).</summary>
    public const string FrameHostExe = "applicationframehost.exe";

    // The last foreground window and the key it resolved to. Button events arrive in
    // bursts for the same window, so the process is only queried when the window changes.
    private sealed record Cached(nint Hwnd, uint Pid, string Key);
    private static volatile Cached? _last;

    /// <summary>
    /// The profile key (<see cref="AppProfile.KeyFromPath"/>) of the foreground app, or
    /// <c>null</c> when there is none or it cannot be read (then Default applies).
    /// </summary>
    public static string? FrontmostAppKey()
    {
        var hwnd = Native.GetForegroundWindow();
        if (hwnd == nint.Zero) return null;
        Native.GetWindowThreadProcessId(hwnd, out var pid);
        if (pid == 0) return null;

        if (_last is { } last && last.Hwnd == hwnd && last.Pid == pid)
            return last.Key;

        if (PathForWindow(hwnd, pid) is not { } path) return null;
        var key = AppProfile.KeyFromPath(path);
        _last = new Cached(hwnd, pid, key);
        return key;
    }

    /// <summary>The lower-cased executable path of the foreground app, or <c>null</c>.</summary>
    public static string? FrontmostProcessPath()
    {
        var hwnd = Native.GetForegroundWindow();
        if (hwnd == nint.Zero) return null;
        Native.GetWindowThreadProcessId(hwnd, out var pid);
        return pid == 0 ? null : PathForWindow(hwnd, pid);
    }

    /// <summary>
    /// The lower-cased exe path of the app that top-level window <paramref name="hwnd"/>
    /// belongs to. A UWP app (Calculator, Settings) does not own its top-level window:
    /// the window belongs to <c>ApplicationFrameHost.exe</c> and the real app owns a
    /// child window inside it — so for a frame-host window the answer is that child's
    /// process. <c>null</c> when it cannot be read, or when a frame has no app inside
    /// yet (still starting); the frame host itself is never returned.
    /// </summary>
    public static string? PathForWindow(nint hwnd, uint pid)
    {
        if (ProcessPath(pid) is not { } path) return null;
        if (AppProfile.KeyFromPath(path) != FrameHostExe) return path;

        var childPids = new List<uint>();
        Native.EnumChildWindows(hwnd, (child, _) =>
        {
            Native.GetWindowThreadProcessId(child, out var childPid);
            childPids.Add(childPid);
            return true;
        }, nint.Zero);
        return PickHostedProcess(pid, childPids) is { } hosted ? ProcessPath(hosted) : null;
    }

    /// <summary>
    /// Of a UWP frame's child windows (given as their process ids, in enumeration
    /// order), the process of the app inside: the first that is not the frame host
    /// itself. <c>null</c> when every child belongs to the frame.
    /// </summary>
    public static uint? PickHostedProcess(uint framePid, IEnumerable<uint> childPids)
    {
        foreach (var pid in childPids)
            if (pid != 0 && pid != framePid)
                return pid;
        return null;
    }

    /// <summary>The lower-cased full exe path of process <paramref name="pid"/>, or <c>null</c> when it cannot be opened.</summary>
    public static string? ProcessPath(uint pid)
    {
        var process = Native.OpenProcess(Native.PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
        if (process == nint.Zero) return null;
        try
        {
            var buf = new char[32768];
            uint len = (uint)buf.Length;
            if (!Native.QueryFullProcessImageNameW(process, 0, buf, ref len) || len == 0)
                return null;
            return new string(buf, 0, (int)len).ToLowerInvariant();
        }
        finally
        {
            Native.CloseHandle(process);
        }
    }
}
