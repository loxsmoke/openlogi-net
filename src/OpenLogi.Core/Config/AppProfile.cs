using OpenLogi.Core.Actions;
using OpenLogi.Core.Gestures;

namespace OpenLogi.Core.Config;

/// <summary>
/// The button assignments one application gets instead of the device's own
/// ("Default") ones. Only what differs from Default is stored: an assignment that
/// is absent here is taken from Default when the button is pressed.
/// </summary>
public sealed class AppProfile
{
    /// <summary>The app's display name (tooltip and list text); kept so it survives the exe being removed.</summary>
    public string Name { get; set; } = "";

    /// <summary>The last known full exe path. Used only to load the icon, never for matching.</summary>
    public string? Path { get; set; }

    /// <summary>
    /// The package family name of a Store/MSIX app, used only to load its logo (its
    /// install folder changes with every update, so a path would go stale).
    /// </summary>
    public string? Package { get; set; }

    /// <summary>
    /// The stored differences from Default: button → direction → action. A plain
    /// click is the <see cref="GestureDirection.Click"/> direction, so every
    /// assignment has exactly one way to be written.
    /// </summary>
    public SortedDictionary<ButtonId, SortedDictionary<GestureDirection, MouseAction>> Overrides { get; set; } = new();

    /// <summary>
    /// The key a running program is matched by: its lower-cased exe file name
    /// (<c>chrome.exe</c>). Not the full path — many apps install into a folder named
    /// after their version, and the profile would stop matching after every update.
    /// </summary>
    public static string KeyFromPath(string exePath) =>
        System.IO.Path.GetFileName(exePath).ToLowerInvariant();
}
