using OpenLogi.HidPP.Channel;
using OpenLogi.HidPP.Device;
using OpenLogi.HidPP.Feature;
using OpenLogi.HidPP.Receiver;
// Alias only what's needed from Core: a blanket `using OpenLogi.Core` would make the
// unqualified `Action` (used by StartDpiButtonCaptureAsync) ambiguous with System.Action.
using DiagnosticLog = OpenLogi.Core.Logging.DiagnosticLog;

namespace OpenLogi.Hid;

/// <summary>
/// An open HID++ session to one device, used by the GUI to read/apply DPI and
/// SmartShift. Holds the channel + an enumerated <see cref="HidppDevice"/> for the
/// device's lifetime in the UI; dispose when the selection changes.
///
/// HARDWARE-VERIFIED read path uses the same engine the CLI exercises; apply
/// writes to the physical device (only on explicit user action).
///
/// The feature surface is split across partials: scrolling
/// (<c>DeviceSession.Scrolling.cs</c>), lighting (<c>.Lighting.cs</c>), hosts
/// (<c>.Hosts.cs</c>), onboard profiles (<c>.Profiles.cs</c>), battery
/// (<c>.Battery.cs</c>) and diverted-button captures (<c>.Captures.cs</c>).
/// </summary>
public sealed partial class DeviceSession : IAsyncDisposable
{
    private readonly HidppChannel _channel;
    private readonly HidppDevice _device;
    // The session's hold on its pooled channel; null for an attached session, which
    // borrows a channel someone else owns (see Attach).
    private readonly ChannelLease? _lease;

    private DeviceSession(HidppChannel channel, HidppDevice device, ChannelLease? lease)
    {
        _channel = channel;
        _device = device;
        _lease = lease;
    }

    /// <summary>
    /// Raised (off the UI thread) when the session's HID handle is gone: it failed
    /// every read for <see cref="HidppChannel.DefaultDeadReadThreshold"/> (writes have
    /// been failing too, and the device node is typically still present so no rescan
    /// will come), or the channel pool was invalidated on resume. The pool has already
    /// closed the handle; the captures riding this session are dead and the owner
    /// should dispose it and open a new one.
    /// </summary>
    public event Action? Faulted
    {
        add { if (_lease is not null) _lease.Faulted += value; else _channel.ReadsDead += value; }
        remove { if (_lease is not null) _lease.Faulted -= value; else _channel.ReadsDead -= value; }
    }

    /// <summary>
    /// Wrap an already-open channel + enumerated device in a session WITHOUT taking
    /// ownership — so lighting can be applied at the one moment a napping wireless
    /// keyboard is known reachable: during the inventory sweep's probe, before its
    /// channel closes. Disposing an attached session leaves the channel open.
    /// </summary>
    public static DeviceSession Attach(HidppChannel channel, HidppDevice device) =>
        new(channel, device, lease: null);

    /// <summary>
    /// Open a session for <paramref name="route"/>, or <c>null</c> if unreachable.
    /// A composite device (e.g. the G915 keyboard) exposes several HID++ interfaces
    /// with different feature subsets; we keep the best-scoring one (preferring the
    /// interface that carries the control features over a mere feature-count lead),
    /// since enumeration order isn't stable and only one interface is the real
    /// control interface.
    /// </summary>
    /// <param name="route">The device to reach.</param>
    /// <param name="use">
    /// What the session is for and which device it serves, for the channel diagnostics.
    /// The slot is filled in from <paramref name="route"/>.
    /// </param>
    /// <param name="pool">The channel pool to lease from; defaults to <see cref="HidChannelPool.Shared"/>.</param>
    public static async Task<DeviceSession?> OpenAsync(DeviceRoute route, ChannelUse use, HidChannelPool? pool = null)
    {
        pool ??= HidChannelPool.Shared;
        use = use with { Slot = route is DeviceRoute.Direct ? null : route.DeviceIndex() };
        // Every candidate interface is leased while it is tried; only the winner keeps
        // the session's own purpose.
        var probeUse = use with { Purpose = ChannelPurpose.InterfaceProbe };
        DeviceSession? best = null;
        var bestScore = -1;

        // The interface carrying OnboardProfiles (0x8100) is the keyboard's real
        // control interface — needed both to read profiles AND to enter host mode for
        // per-key lighting. A composite device exposes several HID++ interfaces, so
        // strongly prefer that one (then PerKeyLighting), then raw feature count.
        static int Score(HidppDevice device, int featureCount) =>
            (device.FeatureIndex(0x8100) is not null ? 1000 : 0)
            + (device.FeatureIndex(0x8081) is not null ? 500 : 0)
            + featureCount;

        var nodes = pool.Enumerate();
        foreach (var hid in nodes)
        {
            if (route is DeviceRoute.Direct d && (hid.VendorId != d.VendorId || hid.ProductId != d.ProductId))
                continue;

            // A lease on the node's shared channel: if the receiver watcher or another
            // session already holds this node, no second handle is opened.
            ChannelLease lease;
            try { lease = await pool.AcquireAsync(hid, probeUse).ConfigureAwait(false); }
            catch { continue; }
            var channel = lease.Channel;

            bool matches;
            try { matches = await MatchesReceiverAsync(pool, channel, route, hid, nodes).ConfigureAwait(false); }
            catch (Exception ex)
            {
                // A receiver that won't give its uid (register read timed out) is not
                // the one this route names — keep looking instead of abandoning the open.
                DiagnosticLog.Debug("session", $"receiver match failed: {ex.Message}");
                matches = false;
            }
            if (!matches)
            {
                await lease.DisposeAsync().ConfigureAwait(false);
                continue;
            }

            HidppDevice device;
            int score;
            try
            {
                device = await HidppDevice.NewAsync(channel, route.DeviceIndex()).ConfigureAwait(false);
                var features = await device.EnumerateFeaturesAsync().ConfigureAwait(false);
                score = Score(device, features?.Count ?? 0);
            }
            catch
            {
                await lease.DisposeAsync().ConfigureAwait(false);
                continue;
            }

            // Keep the best-scoring interface among all matching nodes. (Both direct
            // and receiver-routed composite devices can expose several interfaces;
            // picking by score avoids landing on one missing 0x8100/0x8081.)
            if (score > bestScore)
            {
                if (best is not null) await best.DisposeAsync().ConfigureAwait(false);
                lease.SetUse(use);
                best = new DeviceSession(channel, device, lease);
                bestScore = score;
            }
            else
            {
                device.Dispose();
                await lease.DisposeAsync().ConfigureAwait(false);
            }
        }
        if (best is null)
            DiagnosticLog.Warn("session", $"open failed: no usable interface for {route}");
        else
            DiagnosticLog.Info("session", $"open {route}: interface score {bestScore}");
        return best;
    }

    private static async Task<bool> MatchesReceiverAsync(
        HidChannelPool pool, HidppChannel channel, DeviceRoute route, IHidNode node, IReadOnlyList<IHidNode> nodes)
    {
        if (route is DeviceRoute.Direct) return true;

        // The receiver object registers a notification listener on the channel. The
        // channel is shared and outlives this check, so the listener must be removed.
        var detected = Receivers.Detect(channel);
        try
        {
            switch (route)
            {
                case DeviceRoute.Bolt b:
                    return detected is DetectedReceiver.Bolt rb
                           && string.Equals(await rb.Receiver.GetUniqueIdAsync().ConfigureAwait(false), b.ReceiverUid, StringComparison.OrdinalIgnoreCase);
                case DeviceRoute.Unifying u:
                    return detected is DetectedReceiver.Unifying ru
                           && string.Equals(await UnifyingUidAsync(pool, channel, ru.Receiver, node, nodes).ConfigureAwait(false), u.ReceiverUid, StringComparison.OrdinalIgnoreCase);
                case DeviceRoute.Lightspeed l:
                    // LIGHTSPEED has no serial register — match on the same synthetic
                    // uid the inventory assigned; no register I/O (each read is a 5 s timeout).
                    // Don't gate on short support: a LIGHTSPEED receiver carries device
                    // HID++ 2.0 on a long-only *device* interface (col02), separate from the
                    // short *control* interface (col01) where the slot is unreachable. The
                    // scored open below tries every matching interface and keeps whichever one
                    // actually answers HID++ 2.0 for the slot.
                    return detected is DetectedReceiver.Lightspeed
                           && string.Equals(Receivers.LightspeedSyntheticUid(channel), l.ReceiverUid, StringComparison.OrdinalIgnoreCase);
                default:
                    return false;
            }
        }
        finally
        {
            switch (detected)
            {
                case DetectedReceiver.Bolt x: x.Receiver.Dispose(); break;
                case DetectedReceiver.Unifying x: x.Receiver.Dispose(); break;
                case DetectedReceiver.Lightspeed x: x.Receiver.Dispose(); break;
            }
        }
    }

    /// <summary>
    /// The serial of the Unifying receiver behind <paramref name="channel"/>, or <c>null</c>
    /// when it can't be read or this node isn't a usable session channel. Windows can
    /// split a Unifying receiver's HID++ into a short control collection and a long-only
    /// device collection (issue #19). The device's HID++ 2.0 replies are long, so on a
    /// split receiver only the long-only collection can carry a session; and the serial
    /// read is a short request with a long reply, so it goes out on the control sibling
    /// and is heard here. Siblings are the other collections of <paramref name="node"/>'s
    /// own interface (<see cref="HidCollectionPath"/>), so a second identical receiver
    /// is never mistaken for this one's other half.
    /// </summary>
    private static async Task<string?> UnifyingUidAsync(
        HidChannelPool pool, HidppChannel channel, UnifyingReceiver receiver, IHidNode node, IReadOnlyList<IHidNode> nodes)
    {
        var siblings = nodes
            .Where(n => HidCollectionPath.AreSiblings(n.DevicePath, node.DevicePath))
            .ToList();
        try
        {
            if (channel.SupportsShort)
            {
                // Split receiver: the long-only sibling is the session channel, not this one.
                if (siblings.Any(s => s is { SupportsShort: false, SupportsLong: true })) return null;
                return await receiver.GetUniqueIdAsync().ConfigureAwait(false);
            }

            var control = siblings.FirstOrDefault(s => s.SupportsShort);
            if (control is null) return null;
            await using var controlLease = await pool.AcquireAsync(control, new ChannelUse(ChannelPurpose.ReceiverUidLookup)).ConfigureAwait(false);
            var controlChannel = controlLease.Channel;
            using var controlReceiver = UnifyingReceiver.TryCreate(controlChannel);
            if (controlReceiver is null) return null;
            controlReceiver.LongReplyChannel = channel;
            return await controlReceiver.GetUniqueIdAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            DiagnosticLog.Debug("session", $"unifying uid read failed: {ex.Message}");
            return null;
        }
    }

    // ── Read retry ────────────────────────────────────────────────────────────
    // A wireless device waking from power-saving, or contention on the shared HID++
    // engine, makes the first read or two return null / throw. A few quick re-reads
    // ride that out — HARDWARE-VERIFIED: 4 concurrent reads all fail without this and
    // recover with it. (null = "not ready, retry"; a non-null result is returned.)

    private static async Task<T?> RetryAsync<T>(Func<Task<T?>> read, int attempts = 4, int delayMs = 120) where T : class
    {
        for (var i = 0; ; i++)
        {
            try { if (await read().ConfigureAwait(false) is { } r) return r; }
            catch { /* transient — retry */ }
            if (i >= attempts - 1) return null;
            await Task.Delay(delayMs).ConfigureAwait(false);
        }
    }

    private static async Task<T?> RetryStructAsync<T>(Func<Task<T?>> read, int attempts = 4, int delayMs = 120) where T : struct
    {
        for (var i = 0; ; i++)
        {
            try { if (await read().ConfigureAwait(false) is { } r) return r; }
            catch { /* transient — retry */ }
            if (i >= attempts - 1) return null;
            await Task.Delay(delayMs).ConfigureAwait(false);
        }
    }

    // ── DPI ──────────────────────────────────────────────────────────────────

    /// <summary>Read current + supported DPI (sensor 0) via AdjustableDpi (0x2201).</summary>
    public async Task<DpiSnapshot?> ReadDpiAsync()
    {
        if (_device.GetFeature<AdjustableDpiFeature>() is not { } dpi) return null;
        try
        {
            var current = await dpi.GetSensorDpiAsync(0).ConfigureAwait(false);
            var supported = await dpi.GetSensorDpiListAsync(0).ConfigureAwait(false);
            return new DpiSnapshot(current, supported);
        }
        catch { return null; }
    }

    /// <summary>Whether the device exposes an adjustable sensor DPI (AdjustableDpi 0x2201).</summary>
    public bool SupportsDpi => _device.FeatureIndex(AdjustableDpiFeature.Id) is not null;

    /// <summary>
    /// Apply a sensor DPI (sensor 0). Writes to the device. <c>false</c> when the
    /// device has no 0x2201 or rejected the write (typically a napping wireless
    /// mouse, which fails every HID++ call for a while) — the failure is logged so a
    /// "DPI went back to default" report can be traced (gh-18).
    /// </summary>
    public async Task<bool> ApplyDpiAsync(ushort dpi)
    {
        if (_device.GetFeature<AdjustableDpiFeature>() is not { } feature) return false;
        try { await feature.SetSensorDpiAsync(0, dpi).ConfigureAwait(false); return true; }
        catch (Exception ex)
        {
            // Debug, not Warn: the keepalive retries every 20 s for a whole nap and the
            // callers already log the outcome once per push/transition.
            DiagnosticLog.Debug("dpi", $"set {dpi} failed: {ex.Message}");
            return false;
        }
    }

    // ── SmartShift ─────────────────────────────────────────────────────────────

    /// <summary>Read SmartShift state, preferring the enhanced feature (0x2111), else 0x2110.</summary>
    public async Task<SmartShiftSnapshot?> ReadSmartShiftAsync()
    {
        try
        {
            if (_device.GetFeature<SmartShiftEnhancedFeature>() is { } enhanced)
            {
                var status = await enhanced.GetRatchetControlModeAsync().ConfigureAwait(false);
                var caps = await enhanced.GetCapabilitiesAsync().ConfigureAwait(false);
                return new SmartShiftSnapshot(
                    status.WheelMode == SmartShiftWheelMode.Ratchet,
                    status.AutoDisengage, status.CurrentTunableTorque,
                    caps.Capabilities.HasFlag(SmartShiftEnhancedCapabilities.TunableTorque));
            }
            if (_device.GetFeature<SmartShiftFeature>() is { } basic)
            {
                var mode = await basic.GetRatchetControlModeAsync().ConfigureAwait(false);
                return new SmartShiftSnapshot(mode.WheelMode == SmartShiftWheelMode.Ratchet, mode.AutoDisengage, 0, false);
            }
        }
        catch { /* fall through */ }
        return null;
    }

    /// <summary>Apply SmartShift wheel mode + auto-disengage threshold. Writes to the device.</summary>
    public async Task<bool> ApplySmartShiftAsync(bool ratchet, byte autoDisengage)
    {
        var mode = ratchet ? SmartShiftWheelMode.Ratchet : SmartShiftWheelMode.Freespin;
        try
        {
            if (_device.GetFeature<SmartShiftEnhancedFeature>() is { } enhanced)
            {
                await enhanced.SetRatchetControlModeAsync(
                    new SmartShiftEnhancedStatusChange(mode, autoDisengage == 0 ? null : autoDisengage)).ConfigureAwait(false);
                return true;
            }
            if (_device.GetFeature<SmartShiftFeature>() is { } basic)
            {
                await basic.SetRatchetControlModeAsync(mode, autoDisengage == 0 ? null : autoDisengage).ConfigureAwait(false);
                return true;
            }
        }
        catch { /* ignore */ }
        return false;
    }

    public async ValueTask DisposeAsync()
    {
        if (_lease is null) return; // attached: the channel and device belong to the caller
        // The channel is shared and may stay open for its other users, so the
        // listeners this session's features registered on it have to go now.
        _device.Dispose();
        await _lease.DisposeAsync().ConfigureAwait(false);
    }
}
