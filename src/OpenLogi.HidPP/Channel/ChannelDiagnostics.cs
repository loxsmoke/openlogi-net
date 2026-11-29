using System.ComponentModel;
using System.Reflection;
using System.Text;
using OpenLogi.Core.DeviceInfo;

namespace OpenLogi.HidPP.Channel;

/// <summary>
/// Why somebody holds a HID channel open. The <see cref="DescriptionAttribute"/> text is
/// what the debugger display and the log show (see <see cref="ChannelPurposeText"/>).
/// </summary>
public enum ChannelPurpose
{
    /// <summary>The session behind the open device page (DPI, SmartShift, profiles, battery).</summary>
    [Description("device page")]
    DevicePage,

    /// <summary>A mouse's persistent capture session: diverted buttons, gestures, wheel, volatile-setting restore.</summary>
    [Description("button/gesture capture")]
    Capture,

    /// <summary>The held session re-streaming a "No profile" keyboard's colours.</summary>
    [Description("lighting keepalive")]
    LightingKeepalive,

    /// <summary>The receiver watcher listening for device connect/wake notifications.</summary>
    [Description("receiver watch")]
    ReceiverWatch,

    /// <summary>The receiver watcher's hold on the long-only device collection, for wake-hold pings.</summary>
    [Description("receiver wake-hold pings")]
    ReceiverWakeHold,

    /// <summary>A short-lived hold on a split receiver's control collection to read its serial.</summary>
    [Description("receiver uid lookup")]
    ReceiverUidLookup,

    /// <summary>A session open trying a candidate interface; released again unless it wins.</summary>
    [Description("interface probe")]
    InterfaceProbe,

    /// <summary>The inventory sweep's own short-lived handle (not pooled).</summary>
    [Description("inventory sweep")]
    InventorySweep,

    /// <summary>A command-line tool run.</summary>
    [Description("CLI command")]
    Cli,
}

/// <summary>Display text of a <see cref="ChannelPurpose"/>, read once from its attributes.</summary>
public static class ChannelPurposeText
{
    // Every member must carry a [Description]: a missing one fails here, at first use,
    // rather than showing a made-up label.
    private static readonly string[] Labels =
    [
        .. Enum.GetValues<ChannelPurpose>().Select(p =>
            typeof(ChannelPurpose).GetField(p.ToString())!.GetCustomAttribute<DescriptionAttribute>()!.Description),
    ];

    public static string Label(this ChannelPurpose purpose) => Labels[(int)purpose];
}

/// <summary>
/// One user of a HID channel: why it holds the channel and, when it is working for a
/// particular device, which one. A receiver's channel serves several devices, so the
/// device belongs to the user, not to the channel.
/// </summary>
/// <param name="Purpose">Why the channel is held.</param>
/// <param name="DeviceName">The device this user works for; <c>null</c> when it serves the node itself (a receiver watch) or the name isn't known.</param>
/// <param name="Kind">That device's kind.</param>
/// <param name="Slot">Its receiver slot; <c>null</c> for a directly attached device.</param>
public sealed record ChannelUse(ChannelPurpose Purpose, string? DeviceName = null, DeviceKind? Kind = null, byte? Slot = null);

/// <summary>
/// What is known about one open HID handle, for the debugger and the log: which node
/// it is, who uses it and why, whether it still reads, and whether it has expired.
/// One instance per <see cref="HidppChannel"/>.
///
/// Costs nothing per read beyond two field writes; users change only when a lease is
/// taken or released; text is built only when something asks for it (a failure being
/// logged, or the debugger). Reads take no lock, so the debugger can evaluate
/// <see cref="Describe"/> while other threads are frozen.
/// </summary>
public sealed class ChannelDiagnostics
{
    private static int _lastSequence;

    private sealed record Retirement(string Reason, long Tick, ChannelUse[] Uses);

    private readonly object _writeGate = new();
    private readonly long _openedTick = Environment.TickCount64;
    private volatile ChannelUse[] _uses = [];
    // The users just before the list last emptied, so an expired handle can still say whose it was.
    private volatile ChannelUse[] _lastUses = [];
    private volatile Retirement? _retired;
    private long _readCount;
    private long _lastReadTick;

    public ChannelDiagnostics(string node)
    {
        Node = node;
        Sequence = Interlocked.Increment(ref _lastSequence);
    }

    /// <summary>The OS node this handle is open on (see <see cref="IRawHidChannel.NodeDescription"/>).</summary>
    public string Node { get; }

    /// <summary>Process-wide open counter: tells a reopened handle from the stale one it replaced.</summary>
    public int Sequence { get; }

    /// <summary>The current users of the handle.</summary>
    public IReadOnlyList<ChannelUse> Uses => _uses;

    /// <summary>Whether the handle was closed or taken out of service.</summary>
    public bool IsRetired => _retired is not null;

    /// <summary>Called by the read loop for every report read. Single writer.</summary>
    public void OnRead()
    {
        Volatile.Write(ref _readCount, _readCount + 1);
        Volatile.Write(ref _lastReadTick, Environment.TickCount64);
    }

    public void AddUse(ChannelUse use)
    {
        lock (_writeGate) _uses = [.. _uses, use];
    }

    public void RemoveUse(ChannelUse use)
    {
        lock (_writeGate)
        {
            var current = _uses;
            var pos = Array.IndexOf(current, use);
            if (pos < 0) return;
            if (current.Length == 1) _lastUses = current;
            _uses = [.. current[..pos], .. current[(pos + 1)..]];
        }
    }

    /// <summary>Swap one user's entry, e.g. an interface probe that won and became the session.</summary>
    public void ReplaceUse(ChannelUse old, ChannelUse replacement)
    {
        lock (_writeGate)
        {
            var current = _uses;
            var pos = Array.IndexOf(current, old);
            if (pos < 0) return;
            var next = (ChannelUse[])current.Clone();
            next[pos] = replacement;
            _uses = next;
        }
    }

    /// <summary>Record that the handle is out of service and why. The first reason wins.</summary>
    public void MarkRetired(string reason)
    {
        lock (_writeGate)
        {
            if (_retired is not null) return;
            var uses = _uses;
            _retired = new Retirement(reason, Environment.TickCount64, uses.Length > 0 ? uses : _lastUses);
        }
    }

    /// <summary>
    /// One line naming the handle: device(s) and kind, node, open number, live or
    /// expired, and who uses it. E.g.
    /// <c>MX Master 3S (Mouse) slot 2 · 046d:c548 mi_02&amp;col02 long-only (receiver device traffic) · #17 open 14m03s · used by: button/gesture capture, device page</c>.
    /// </summary>
    public string Describe()
    {
        var retired = _retired;
        var uses = retired?.Uses ?? _uses;
        var now = Environment.TickCount64;

        var devices = new List<string>();
        foreach (var use in uses)
            if (DeviceText(use) is { } text && !devices.Contains(text))
                devices.Add(text);

        var sb = new StringBuilder(192);
        if (devices.Count > 0) sb.AppendJoin(" + ", devices).Append(" · ");
        sb.Append(Node).Append(" · #").Append(Sequence);
        if (retired is null)
            sb.Append(" open ").Append(FormatSpan(now - _openedTick));
        else
            sb.Append(" EXPIRED ").Append(FormatSpan(now - retired.Tick)).Append(" ago (").Append(retired.Reason).Append(')');

        if (uses.Length > 0)
        {
            // With one device the headline already names it; with several, each user says whose it is.
            var labels = new List<string>();
            foreach (var use in uses)
            {
                var label = devices.Count > 1 && use.DeviceName is not null
                    ? $"{use.Purpose.Label()} [{use.DeviceName}]"
                    : use.Purpose.Label();
                if (!labels.Contains(label)) labels.Add(label);
            }
            sb.Append(retired is null ? " · used by: " : " · was: ").AppendJoin(", ", labels);
        }
        else if (retired is null)
        {
            sb.Append(" · no user recorded");
        }
        return sb.ToString();
    }

    /// <summary>Whether this handle ever worked: e.g. <c>412 reads, last ok 38.2 s ago</c>.</summary>
    public string DescribeReads()
    {
        var count = Volatile.Read(ref _readCount);
        return count == 0
            ? "no report ever read"
            : $"{count} read(s), last ok {FormatSpan(Environment.TickCount64 - Volatile.Read(ref _lastReadTick))} ago";
    }

    public override string ToString() => Describe();

    /// <summary>Exception type and error code as well as the message: <c>IOException 0x8007048f (Win32 1167): …</c>.</summary>
    public static string DescribeException(Exception e)
    {
        var win32 = e as Win32Exception ?? e.InnerException as Win32Exception;
        var code = win32 is null ? "" : $" (Win32 {win32.NativeErrorCode})";
        return $"{e.GetType().Name} 0x{e.HResult:x8}{code}: {e.Message}";
    }

    private static string? DeviceText(ChannelUse use)
    {
        if (use.DeviceName is null) return null;
        var sb = new StringBuilder(use.DeviceName);
        if (use.Kind is { } kind) sb.Append(" (").Append(kind).Append(')');
        if (use.Slot is { } slot) sb.Append(" slot ").Append(slot);
        return sb.ToString();
    }

    private static string FormatSpan(long milliseconds)
    {
        var span = TimeSpan.FromMilliseconds(Math.Max(milliseconds, 0));
        if (span.TotalSeconds < 60) return FormattableString.Invariant($"{span.TotalSeconds:0.0} s");
        return span.TotalHours < 1
            ? $"{span.Minutes}m{span.Seconds:00}s"
            : $"{(int)span.TotalHours}h{span.Minutes:00}m";
    }
}
