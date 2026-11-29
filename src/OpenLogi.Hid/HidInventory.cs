using OpenLogi.Core.DeviceInfo;
using OpenLogi.Core.Logging;
using OpenLogi.HidPP.Channel;
using OpenLogi.HidPP.Device;
using OpenLogi.HidPP.Feature;
using OpenLogi.HidPP.Protocol;
using OpenLogi.HidPP.Receiver;

namespace OpenLogi.Hid;

/// <summary>
/// One-shot inventory of receivers + paired devices, building
/// <see cref="DeviceInventory"/> on top of the section-3 HID++ engine. The clean
/// rewrite of Rust <c>openlogi-hid::inventory</c> (the async-hid node-ledger /
/// route-reopen machinery is not reproduced).
///
/// HARDWARE-UNVERIFIED: this path has not been exercised against a real Logitech
/// device. Per-device probes are best-effort and defensive.
/// </summary>
public static class HidInventory
{
    /// <summary>
    /// Called right after a receiver-paired device's HID++ 2.0 probe succeeds, while
    /// the probe channel is still live. A wireless keyboard that naps seconds after
    /// the user stops typing (G915 on LIGHTSPEED) is often reachable at no other
    /// moment — this is the caller's chance to act (restore lighting, read config)
    /// before the channel closes.
    /// </summary>
    public delegate Task PostProbeHook(PairedDevice device, HidppChannel channel, HidppDevice hidpp);

    // The sweep's handles are its own (not pooled) and close when the node is done.
    private static readonly ChannelUse SweepUse = new(ChannelPurpose.InventorySweep);

    /// <summary>
    /// Enumerate all receivers (with their paired devices) and directly-attached HID++
    /// devices. <paramref name="nodeSource"/> defaults to the local machine; tests pass a
    /// scripted source to model a specific receiver's interface layout without hardware.
    /// <paramref name="nodeFilter"/> scopes the sweep to matching HID nodes — e.g. just
    /// the receiver that reported a wake, so the refresh takes ~1 s instead of paying
    /// every other node's ping timeouts.
    /// </summary>
    public static async Task<IReadOnlyList<DeviceInventory>> EnumerateAsync(
        IHidNodeSource? nodeSource = null, PostProbeHook? postProbe = null, Func<IHidNode, bool>? nodeFilter = null)
    {
        // Receivers first: a wake-triggered rescan must reach the just-woken wireless
        // device before its RF link parks again (a G915 parks within seconds of the
        // wake keypress). Stable sort — relative order is otherwise preserved.
        var nodes = (nodeSource ?? LocalHidNodeSource.Instance).Enumerate()
            .Where(n => nodeFilter?.Invoke(n) ?? true)
            .OrderByDescending(n => Receivers.IsReceiverPid(n.VendorId, n.ProductId))
            .ToList();
        DiagnosticLog.Info("sweep", $"{nodes.Count} Logitech HID++ node(s){(nodeFilter is null ? "" : " (scoped)")}");

        // Physical devices are independent — sweep them concurrently so the whole
        // pass costs roughly its slowest device, not the sum of every node's ping
        // timeouts (measured 10 s → ~4 s on a receiver + mic + mouse host). Nodes
        // sharing a VID/PID stay sequential: they're one composite device whose
        // interfaces interact (the control-interface sweep opens its long-only
        // sibling as the probe channel — see DeviceInterfaceFor). The post-probe
        // hook may now fire concurrently for devices of DIFFERENT vid:pids; the
        // app's hook does per-device work only, and single-receiver hosts never
        // overlap in practice. Results keep the receiver-first node order, so
        // Deduplicate sees the same sequence the sequential sweep produced.
        var groups = nodes.GroupBy(n => (n.VendorId, n.ProductId)).Select(async group =>
        {
            var inventories = new List<DeviceInventory>();
            foreach (var hidNode in group)
                if (await SweepNodeAsync(hidNode, nodes, postProbe).ConfigureAwait(false) is { } inventory)
                    inventories.Add(inventory);
            return inventories;
        }).ToList();

        var result = new List<DeviceInventory>();
        foreach (var group in groups)
            result.AddRange(await group.ConfigureAwait(false));
        var deduped = Deduplicate(result);
        DiagnosticLog.Info("sweep", $"done: {deduped.Count} receiver(s)/device(s) usable");
        return deduped;
    }

    /// <summary>
    /// Open one HID node and build its inventory (receiver + paired devices, or a
    /// direct HID++ 2.0 device). <c>null</c> when the node can't be opened, isn't
    /// usable, or fails mid-sweep — a single bad node must not abort the whole sweep.
    /// </summary>
    private static async Task<DeviceInventory?> SweepNodeAsync(
        IHidNode hidNode, IReadOnlyList<IHidNode> nodes, PostProbeHook? postProbe)
    {
        var node = NodeTag(hidNode);
        HidppChannel channel;
        try
        {
            channel = await HidppChannel.FromRawChannelAsync(hidNode.Open(), use: SweepUse).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // Node we can't open / doesn't speak HID++.
            DiagnosticLog.Warn("sweep", $"{node}: open failed: {ex.Message}");
            return null;
        }

        await using (channel)
        {
            // Receiver registers ride the short (7-byte) HID++ reports; a
            // receiver's long-only interface answers pings but times out on
            // every register op (3×5 s — HARDWARE-VERIFIED on 046d:c547).
            if (Receivers.IsReceiverPid(channel.VendorId, channel.ProductId) && !channel.SupportsShort)
            {
                DiagnosticLog.Info("sweep", $"{node}: receiver interface without short reports — skipped");
                return null;
            }
            try
            {
                var detected = Receivers.Detect(channel);
                var inventory = detected switch
                {
                    DetectedReceiver.Bolt b => await BuildBoltInventoryAsync(channel, b.Receiver, DeviceInterfaceFor(nodes, hidNode), postProbe).ConfigureAwait(false),
                    // LIGHTSPEED shares Unifying's register set; only the name and
                    // the uid differ (no serial register → synthetic uid, no read).
                    DetectedReceiver.Unifying u => await BuildUnifyingInventoryAsync(channel, u.Receiver, u.Name,
                        deviceInterface: DeviceInterfaceFor(nodes, hidNode), postProbe: postProbe, pairsHidpp10: true).ConfigureAwait(false),
                    DetectedReceiver.Lightspeed l => await BuildUnifyingInventoryAsync(channel, l.Receiver, l.Name,
                        Receivers.LightspeedSyntheticUid(channel), DeviceInterfaceFor(nodes, hidNode), postProbe).ConfigureAwait(false),
                    _ => await BuildDirectInventoryAsync(channel).ConfigureAwait(false),
                };
                if (inventory is not null)
                    LogInventory(node, inventory);
                else
                    DiagnosticLog.Info("sweep", $"{node}: no receiver match, no HID++ 2.0 device at 0xff");
                return inventory;
            }
            catch (Exception ex)
            {
                // A single unresponsive node must not abort the whole sweep.
                DiagnosticLog.Error("sweep", $"{node}: sweep failed", ex);
                return null;
            }
        }
    }

    private static void LogInventory(string node, DeviceInventory inventory)
    {
        DiagnosticLog.Info("sweep",
            $"{node} → {inventory.Receiver.Name}, {inventory.Paired.Count} device(s)");
        foreach (var p in inventory.Paired)
            DiagnosticLog.Info("sweep",
                $"  slot {p.Slot}: {p.Codename ?? "(unnamed)"} ({p.Kind}, {(p.Online ? "online" : "offline")}"
                + $"{(p.Wpid is { } w ? $", wpid {w:x4}" : "")}"
                + $"{(p.Battery?.Percentage is { } b ? $", batt {b}%" : "")}"
                + $"{(p.ProbeIncomplete ? ", probe incomplete" : "")})");
    }

    /// <summary>
    /// Collapse entries that are the same physical unit seen over several paths.
    /// A device connected both through its receiver and directly (Bluetooth or
    /// USB cable), or one exposing several HID++ collections, answers on every
    /// path and would be listed once per path. The unit id from DeviceInformation
    /// (0x0003) identifies the physical unit; receiver-paired entries win over
    /// direct nodes, and only devices reporting a non-zero unit id participate.
    ///
    /// The exception where a receiver-paired entry loses: a slot the receiver
    /// reports <em>offline</em> while the same model is online over another
    /// transport (e.g. a G915 paired to its LIGHTSPEED dongle but currently on
    /// Bluetooth). An offline slot has no readable unit id, so it is matched by
    /// wpid against the per-transport model ids (0x0003) of online devices. A
    /// model id can't tell two identical units apart, so with twin devices the
    /// second unit's dormant pairing is hidden while its twin is online —
    /// benign, since the dormant slot offers nothing to configure.
    /// </summary>
    public static IReadOnlyList<DeviceInventory> Deduplicate(IReadOnlyList<DeviceInventory> inventories)
    {
        static string? UnitKey(PairedDevice d) =>
            d.ModelInfo is { UnitId: { } uid } && uid.Any(b => b != 0) ? Convert.ToHexString(uid) : null;

        static bool IsDirect(DeviceInventory inv) =>
            inv.Receiver.UniqueId is null
            && inv.Paired.All(d => d.Slot == DeviceRoute.DirectDeviceIndex);

        var seen = new HashSet<string>();
        foreach (var inv in inventories.Where(i => !IsDirect(i)))
            foreach (var d in inv.Paired)
                if (UnitKey(d) is { } key)
                    seen.Add(key);

        var onlineModelIds = inventories
            .SelectMany(i => i.Paired)
            .Where(d => d.Online)
            .SelectMany(d => d.ModelInfo?.ModelIds ?? [])
            .Where(id => id != 0)
            .ToHashSet();

        var result = new List<DeviceInventory>();
        foreach (var inv in inventories)
        {
            if (!IsDirect(inv))
            {
                var live = inv.Paired.Where(d =>
                {
                    if (d.Online || d.Wpid is not { } w || !onlineModelIds.Contains(w)) return true;
                    DiagnosticLog.Info("sweep",
                        $"dedup: dropped offline slot {d.Slot} (wpid {w:x4}) on {inv.Receiver.Name}"
                        + " — same model is online via another transport");
                    return false;
                }).ToList();
                result.Add(live.Count == inv.Paired.Count ? inv : inv with { Paired = live });
                continue;
            }

            var kept = inv.Paired.Where(d =>
            {
                if (UnitKey(d) is not { } key || seen.Add(key)) return true;
                DiagnosticLog.Info("sweep",
                    $"dedup: dropped direct {inv.Receiver.VendorId:x4}:{inv.Receiver.ProductId:x4}"
                    + $" {d.Codename ?? "(unnamed)"} — same unit as an already-listed device");
                return false;
            }).ToList();

            if (kept.Count == inv.Paired.Count)
                result.Add(inv);
            else if (kept.Count > 0)
                result.Add(inv with { Paired = kept });
        }
        return result;
    }

    private static async Task<DeviceInventory> BuildBoltInventoryAsync(
        HidppChannel channel, BoltReceiver receiver, IHidNode? deviceInterface = null, PostProbeHook? postProbe = null)
    {
        var uid = await TryAsync(receiver.GetUniqueIdAsync).ConfigureAwait(false);
        if (uid is null)
            DiagnosticLog.Warn("sweep", "receiver uid read (0xfb) failed — devices will be visible but not controllable");
        try { await receiver.SetWirelessNotificationsAsync(true).ConfigureAwait(false); }
        catch (Exception ex) { DiagnosticLog.Warn("sweep", $"enable wireless notifications failed: {ex.Message}"); }

        // Newer Bolt receivers carry device HID++ 2.0 on a long-only *device* interface
        // (col02), separate from the short *control* interface (col01) where the paired
        // device is unreachable at its slot — the same split LIGHTSPEED has (issue #6,
        // HARDWARE-CONFIRMED on 046d:c548 with an MX Master 4 / Lift). Probe on the device
        // interface when one is present so the slot yields a real name/model/capabilities;
        // fall back to the control channel for the classic single-interface Bolt receiver.
        HidppChannel? deviceChannel = null;
        if (deviceInterface is not null)
        {
            try { deviceChannel = await HidppChannel.FromRawChannelAsync(deviceInterface.Open(), use: SweepUse).ConfigureAwait(false); }
            catch (Exception ex) { DiagnosticLog.Warn("sweep", $"device interface open failed: {ex.Message} — probing on the control interface"); }
        }
        var probeChannel = deviceChannel ?? channel;

        try
        {
            var paired = new List<PairedDevice>();
            foreach (var conn in await receiver.CollectPairedDevicesAsync().ConfigureAwait(false))
            {
                // Codename comes from the receiver's pairing registers (control channel).
                var codename = await TryAsync(() => receiver.GetDeviceCodenameAsync(conn.Index)).ConfigureAwait(false);
                paired.Add(await ProbeAsync(probeChannel, conn.Index, MapBolt(conn.Kind), conn.Online, conn.Wpid, codename, postProbe).ConfigureAwait(false));
            }

            return new DeviceInventory
            {
                Receiver = new ReceiverInfo { Name = "Logi Bolt Receiver", VendorId = channel.VendorId, ProductId = channel.ProductId, UniqueId = uid },
                Paired = paired,
            };
        }
        finally
        {
            if (deviceChannel is not null) await deviceChannel.DisposeAsync().ConfigureAwait(false);
        }
    }

    /// <param name="pairsHidpp10">
    /// The receiver can pair HID++ 1.0 devices (Unifying, issue #13; never LIGHTSPEED).
    /// On a split receiver their short error replies come back on the control channel,
    /// so the probe also listens there and starts with a short control-channel ping.
    /// </param>
    private static async Task<DeviceInventory> BuildUnifyingInventoryAsync(
        HidppChannel channel, UnifyingReceiver receiver, string name, string? uidOverride = null,
        IHidNode? deviceInterface = null, PostProbeHook? postProbe = null, bool pairsHidpp10 = false)
    {
        // A LIGHTSPEED receiver — and on Windows a Unifying 046d:c52b too (issue #19) —
        // splits HID++ into a short *control* collection (col01, the one we enumerate
        // on) and a long-only *device* collection (col02). Long reports only arrive on
        // col02: device HID++ 2.0 replies and the receiver's long register replies
        // (serial, codename). Open it first so the uid read can hear its reply, and
        // probe the slots on it. Falls back to the control channel when there's no
        // separate device interface (a receiver exposing both on one collection).
        HidppChannel? deviceChannel = null;
        if (deviceInterface is not null)
        {
            try { deviceChannel = await HidppChannel.FromRawChannelAsync(deviceInterface.Open(), use: SweepUse).ConfigureAwait(false); }
            catch (Exception ex) { DiagnosticLog.Warn("sweep", $"device interface open failed: {ex.Message} — probing on the control interface"); }
        }
        var probeChannel = deviceChannel ?? channel;
        receiver.LongReplyChannel = deviceChannel;
        var splitControl = pairsHidpp10 && deviceChannel is not null ? channel : null;

        try
        {
            var uid = uidOverride ?? await TryAsync(receiver.GetUniqueIdAsync).ConfigureAwait(false);
            if (uid is null)
                DiagnosticLog.Warn("sweep", "receiver uid read (0xb5/03) failed — devices will be visible but not controllable");
            // Without the wireless-notification flag the arrival trigger below stays
            // silent on a cold-booted receiver (same reason the Bolt path sets it).
            try { await receiver.SetWirelessNotificationsAsync(true).ConfigureAwait(false); }
            catch (Exception ex) { DiagnosticLog.Warn("sweep", $"enable wireless notifications failed: {ex.Message}"); }

            var paired = new List<PairedDevice>();
            foreach (var conn in await receiver.CollectPairedDevicesAsync().ConfigureAwait(false))
            {
                // Name from the pairing registers, so offline slots aren't blank tiles;
                // the online probe still supplies the marketing name as a fallback.
                // (A G915 LIGHTSPEED dongle answers a fast ResourceError for its
                // offline slot instead of a name — HARDWARE-VERIFIED on 046d:c547.)
                string? codename = null;
                try { codename = await receiver.GetDeviceCodenameAsync(conn.Index).ConfigureAwait(false); }
                catch (Exception ex) { DiagnosticLog.Debug("sweep", $"  slot {conn.Index}: codename read (0xb5/0x4n) failed: {ex.Message}"); }
                paired.Add(await ProbeAsync(probeChannel, conn.Index, MapUnifying(conn.Kind), conn.Online, conn.Wpid, codename, postProbe, splitControl).ConfigureAwait(false));
            }

            return new DeviceInventory
            {
                Receiver = new ReceiverInfo { Name = name, VendorId = channel.VendorId, ProductId = channel.ProductId, UniqueId = uid },
                Paired = paired,
            };
        }
        finally
        {
            receiver.LongReplyChannel = null;
            if (deviceChannel is not null) await deviceChannel.DisposeAsync().ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Find a receiver's long-only *device* interface — the sibling HID node that
    /// carries device HID++ 2.0 traffic, separate from the short *control* interface
    /// <paramref name="control"/> we enumerate on. LIGHTSPEED, newer Bolt (issue #6) and,
    /// on Windows, the Unifying c52b (issue #19) split these; a receiver exposing both on
    /// one collection has no sibling and this returns <c>null</c>. Matched by device
    /// path (<see cref="HidCollectionPath"/>), so with two identical dongles each control
    /// collection gets its own receiver's device collection.
    /// </summary>
    private static IHidNode? DeviceInterfaceFor(IReadOnlyList<IHidNode> nodes, IHidNode control) =>
        nodes.FirstOrDefault(n => n is { SupportsShort: false, SupportsLong: true }
                                  && HidCollectionPath.AreSiblings(n.DevicePath, control.DevicePath));

    private static async Task<DeviceInventory?> BuildDirectInventoryAsync(HidppChannel channel)
    {
        // A directly-attached device answers at the HID++ self-index 0xff.
        HidppDevice device;
        try { device = await HidppDevice.NewAsync(channel, DeviceRoute.DirectDeviceIndex).ConfigureAwait(false); }
        catch { return null; }

        var paired = await ProbeOnDeviceAsync(device, DeviceRoute.DirectDeviceIndex, DeviceKind.Unknown, online: true, wpid: null, codename: null).ConfigureAwait(false);
        if (paired.Codename is not null)
            channel.Diagnostics.ReplaceUse(SweepUse, SweepUse with { DeviceName = paired.Codename, Kind = paired.Kind });
        return new DeviceInventory
        {
            // The "receiver" stands in for the direct node (no UID → Direct route).
            Receiver = new ReceiverInfo { Name = "Direct device", VendorId = channel.VendorId, ProductId = channel.ProductId, UniqueId = null },
            Paired = [paired],
        };
    }

    /// <param name="splitControl">
    /// When <paramref name="channel"/> is a split receiver's long-only device collection
    /// and the receiver can pair HID++ 1.0 devices: its short control channel. Pings
    /// also accept replies there (a 1.0 device's error and a sleeping slot's NACK are
    /// short), and an online slot first gets one short ping on it in case a 1.0 device
    /// ignores long ones.
    /// </param>
    private static async Task<PairedDevice> ProbeAsync(
        HidppChannel channel, byte slot, DeviceKind kind, bool online, ushort? wpid, string? codename,
        PostProbeHook? postProbe = null, HidppChannel? splitControl = null)
    {
        if (!online)
        {
            // The receiver's link-established flag is instantaneous radio state, and a
            // device that parked its RF link to save power announces "offline" while
            // fully awake — a G915 parks within ~1-2 s of the last keystroke
            // (HARDWARE-OBSERVED on 046d:c547), so the wake-triggered rescan would list
            // the keyboard as asleep right after the keypress that woke it. Pinging
            // settles it: the receiver re-establishes a parked link to deliver host
            // traffic, while a truly sleeping slot fast-NACKs (ResourceError → null) or
            // stays silent. Spaced retries, because delivery to a parked slot can lag
            // its polling cadence; the NACK path fails fast, so a sleeping slot costs
            // roughly just the delays.
            var reachable = false;
            for (var attempt = 0; attempt < 3 && !reachable; attempt++)
            {
                if (attempt > 0) await Task.Delay(400).ConfigureAwait(false);
                try { reachable = await V20.DetermineVersionAsync(channel, slot, pingAttempts: 1, replySibling: splitControl).ConfigureAwait(false) is not null; }
                catch { /* stays unreachable */ }
            }
            if (!reachable)
            {
                // A sleeping HID++ 1.0 device can still be named from its wpid (the
                // catalog lists 1.0 models only, so a hit also pins the protocol).
                var legacy = wpid is { } w ? LegacyDeviceCatalog.Lookup(w) : null;
                return new PairedDevice
                {
                    Slot = slot,
                    Codename = codename ?? legacy?.Name,
                    Wpid = wpid,
                    Kind = kind == DeviceKind.Unknown && legacy is not null ? legacy.Kind : kind,
                    Online = false,
                    IsHidpp10 = legacy is not null,
                };
            }
            DiagnosticLog.Info("sweep", $"  slot {slot}: announced offline but answers a ping — link parked, treating as online");
            online = true;
        }

        if (splitControl is not null)
        {
            // One short ping on the control side first, hearing replies on both
            // collections: a HID++ 1.0 device's error reply is short and it may never
            // answer the long pings below (issue #13's M705 on this receiver). A 2.0
            // device's answer, or silence, falls through to the device-collection probe.
            ProtocolVersion? version = null;
            try { version = await V20.DetermineVersionAsync(splitControl, slot, pingAttempts: 1, replySibling: channel).ConfigureAwait(false); }
            catch { /* stays unanswered */ }
            if (version is ProtocolVersion.V10)
                return await ProbeLegacyAsync(splitControl, slot, kind, online, wpid, codename).ConfigureAwait(false);
        }

        // A just-woken wireless device parks/unparks its link, so a probe attempt can
        // land in a parked moment and fast-NACK — retry a few times (the delays are
        // the dominant cost) instead of losing the whole identity for this sweep.
        HidppDevice? device = null;
        Exception? failure = null;
        for (var attempt = 0; attempt < 3 && device is null; attempt++)
        {
            if (attempt > 0) await Task.Delay(400).ConfigureAwait(false);
            try { device = await HidppDevice.NewAsync(channel, slot, splitControl).ConfigureAwait(false); }
            catch (DeviceException ex) when (ex.Kind == DeviceErrorKind.UnsupportedProtocolVersion)
            {
                // The device answered the ping with a HID++ 1.0 error — it's awake and
                // reachable, just register-based. No point retrying the 2.0 probe.
                // Its register reads are short, so they go over the control channel.
                return await ProbeLegacyAsync(splitControl ?? channel, slot, kind, online, wpid, codename).ConfigureAwait(false);
            }
            catch (Exception ex) { failure = ex; }
        }
        if (device is null)
        {
            DiagnosticLog.Warn("sweep", $"  slot {slot}: HID++ 2.0 probe failed ({failure?.Message}) — listed without capabilities");
            return new PairedDevice { Slot = slot, Codename = codename, Wpid = wpid, Kind = kind, Online = online, ProbeIncomplete = true };
        }
        var result = await ProbeOnDeviceAsync(device, slot, kind, online, wpid, codename).ConfigureAwait(false);
        // The probe just learned who is behind the slot: name it on the handle too.
        if (result.Codename is not null)
            channel.Diagnostics.AddUse(SweepUse with { DeviceName = result.Codename, Kind = result.Kind, Slot = slot });
        if (postProbe is not null)
        {
            try { await postProbe(result, channel, device).ConfigureAwait(false); }
            catch (Exception ex) { DiagnosticLog.Warn("sweep", $"  slot {slot}: post-probe hook failed: {ex.Message}"); }
        }
        return result;
    }

    /// <summary>
    /// Identity + battery for a HID++ 1.0 device (issue #13, Marathon M705 M-R0009 on a
    /// Unifying receiver). There's no feature table to enumerate: the name comes from
    /// the wpid catalog (the receiver's codename register wins when it answered) and
    /// the battery from register 0x07 / 0x0D on the device's slot — a short-register
    /// read with a short reply, which rides the control interface fine. Capabilities
    /// stay empty on purpose: nothing HID++ 2.0 applies, and the kind-presumed guess
    /// would offer panels that can't work.
    /// </summary>
    private static async Task<PairedDevice> ProbeLegacyAsync(
        HidppChannel channel, byte slot, DeviceKind kind, bool online, ushort? wpid, string? codename)
    {
        var legacy = wpid is { } w ? LegacyDeviceCatalog.Lookup(w) : null;
        var name = codename ?? legacy?.Name;
        if (kind == DeviceKind.Unknown && legacy is not null) kind = legacy.Kind;

        BatteryInfo? battery = null;
        try
        {
            if (await V10Battery.ReadAsync(channel, slot).ConfigureAwait(false) is { } b)
                battery = MapBattery(b);
        }
        catch (Exception ex)
        {
            DiagnosticLog.Debug("sweep", $"  slot {slot}: HID++ 1.0 battery read failed: {ex.Message}");
        }

        var wpidTag = wpid is { } id ? $"wpid {id:x4}" : "wpid unknown";
        DiagnosticLog.Info("sweep",
            $"  slot {slot}: HID++ 1.0 device ({wpidTag}{(name is null ? ", not in catalog" : "")}) — "
            + $"listed read-only, battery {(battery is { } bi ? $"{bi.Percentage}% ({bi.Level})" : "unavailable")}");

        return new PairedDevice
        {
            Slot = slot,
            Codename = name,
            Wpid = wpid,
            Kind = kind,
            Online = online,
            Battery = battery,
            Capabilities = new Capabilities(),
            IsHidpp10 = true,
        };
    }

    private static async Task<PairedDevice> ProbeOnDeviceAsync(
        HidppDevice device, byte slot, DeviceKind kind, bool online, ushort? wpid, string? codename)
    {
        Capabilities? capabilities = null;
        DeviceModelInfo? modelInfo = null;
        BatteryInfo? battery = null;

        // A null feature list is a definite answer (no FeatureSet); a throw is a read
        // that failed — typically a device switched on seconds ago — and marks the
        // probe incomplete so the app re-scans instead of keeping a blank tile.
        IReadOnlyList<FeatureInformation>? features = null;
        var incomplete = false;
        try { features = await device.EnumerateFeaturesAsync().ConfigureAwait(false); }
        catch (Exception ex)
        {
            incomplete = true;
            DiagnosticLog.Info("sweep", $"  slot {slot}: feature enumeration failed ({ex.Message})");
        }
        if (features is not null)
        {
            capabilities = Capabilities.FromFeatureIds([.. features.Select(f => f.Id)]);

            if (device.GetFeature<DeviceInformationFeature>() is { } info)
            {
                var di = await TryAsync(info.GetDeviceInfoAsync).ConfigureAwait(false);
                if (di is not null) modelInfo = MapModelInfo(di);
                else
                {
                    // Without the model there is no config key: the tile gets no image,
                    // no saved settings and a fallback button list. Name and battery can
                    // still read fine in the same probe (2026-11-15, a mouse probed while
                    // its captures were being armed), so this needs its own check.
                    incomplete = true;
                    DiagnosticLog.Info("sweep", $"  slot {slot}: model info read failed");
                }
            }
            if (device.GetFeature<DeviceTypeAndNameFeature>() is { } typeName)
            {
                codename ??= await TryAsync(typeName.GetWholeDeviceNameAsync).ConfigureAwait(false);
                if (kind == DeviceKind.Unknown
                    && await TryStructAsync(typeName.GetDeviceTypeAsync).ConfigureAwait(false) is { } dt)
                    kind = MapDeviceType(dt);
            }
            if (device.GetFeature<UnifiedBatteryFeature>() is { } batt)
            {
                using (batt)
                {
                    var bi = await TryStructAsync(batt.GetBatteryInfoAsync).ConfigureAwait(false);
                    if (bi is { } info2) battery = MapBattery(info2);
                }
            }
            // Fall back to BatteryVoltage (0x1001) — Logitech G keyboards expose this
            // instead of UnifiedBattery — so the gallery shows their charge immediately,
            // not only after the device page is opened.
            if (battery is null && device.GetFeature<BatteryVoltageFeature>() is { } volt)
            {
                var bv = await TryStructAsync(volt.GetBatteryInfoAsync).ConfigureAwait(false);
                if (bv is { } info3) battery = MapBattery(info3);
            }

            // The device advertised a name or battery feature but the read came back
            // empty: the same not-ready-yet failure, one step later.
            var hasName = device.FeatureIndex(DeviceTypeAndNameFeature.Id) is not null;
            var hasBattery = device.FeatureIndex(UnifiedBatteryFeature.Id) is not null
                || device.FeatureIndex(BatteryVoltageFeature.Id) is not null;
            if ((hasName && codename is null) || (hasBattery && battery is null))
            {
                incomplete = true;
                DiagnosticLog.Info("sweep",
                    $"  slot {slot}: {(hasName && codename is null ? "name" : "battery")} read failed");
            }
        }

        return new PairedDevice
        {
            Slot = slot,
            Codename = codename,
            Wpid = wpid,
            Kind = kind,
            Online = online,
            Battery = battery,
            ModelInfo = modelInfo,
            Capabilities = capabilities ?? Capabilities.PresumedFromKind(kind),
            ProbeIncomplete = incomplete,
        };
    }

    /// <summary>
    /// Log tag for a HID node, with the interface/collection part of the device
    /// path so a composite device's nodes are distinguishable in the log
    /// (e.g. "node 046d:c547 [mi_02&amp;col01]" — without it, two interfaces of
    /// the same receiver log identically).
    /// </summary>
    private static string NodeTag(IHidNode device)
    {
        var tag = $"node {device.VendorId:x4}:{device.ProductId:x4}";
        var detail = HidCollectionPath.InterfaceDetail(device.DevicePath);
        return detail.Length > 0 ? $"{tag} [{detail}]" : tag;
    }

    // ── Mapping helpers ──────────────────────────────────────────────────────

    private static DeviceKind MapBolt(BoltDeviceKind k) => k switch
    {
        BoltDeviceKind.Mouse => DeviceKind.Mouse,
        BoltDeviceKind.Keyboard => DeviceKind.Keyboard,
        BoltDeviceKind.Numpad => DeviceKind.Numpad,
        BoltDeviceKind.Presenter => DeviceKind.Presenter,
        BoltDeviceKind.Remote => DeviceKind.Remote,
        BoltDeviceKind.Trackball => DeviceKind.Trackball,
        BoltDeviceKind.Touchpad => DeviceKind.Touchpad,
        BoltDeviceKind.Tablet => DeviceKind.Tablet,
        BoltDeviceKind.Gamepad => DeviceKind.Gamepad,
        BoltDeviceKind.Joystick => DeviceKind.Joystick,
        BoltDeviceKind.Headset => DeviceKind.Headset,
        _ => DeviceKind.Unknown,
    };

    private static DeviceKind MapUnifying(UnifyingDeviceKind k) => k switch
    {
        UnifyingDeviceKind.Mouse => DeviceKind.Mouse,
        UnifyingDeviceKind.Keyboard => DeviceKind.Keyboard,
        UnifyingDeviceKind.Numpad => DeviceKind.Numpad,
        UnifyingDeviceKind.Presenter => DeviceKind.Presenter,
        UnifyingDeviceKind.Remote => DeviceKind.Remote,
        UnifyingDeviceKind.Trackball => DeviceKind.Trackball,
        UnifyingDeviceKind.Touchpad => DeviceKind.Touchpad,
        _ => DeviceKind.Unknown,
    };

    private static DeviceKind MapDeviceType(DeviceType t) => t switch
    {
        DeviceType.Mouse => DeviceKind.Mouse,
        DeviceType.Keyboard => DeviceKind.Keyboard,
        DeviceType.Numpad => DeviceKind.Numpad,
        DeviceType.Trackpad => DeviceKind.Touchpad,
        DeviceType.Trackball => DeviceKind.Trackball,
        DeviceType.Presenter => DeviceKind.Presenter,
        DeviceType.RemoteControl => DeviceKind.Remote,
        DeviceType.Headset => DeviceKind.Headset,
        DeviceType.Gamepad => DeviceKind.Gamepad,
        DeviceType.Joystick => DeviceKind.Joystick,
        _ => DeviceKind.Unknown,
    };

    private static DeviceModelInfo MapModelInfo(DeviceInformation di) => new()
    {
        EntityCount = di.EntityCount,
        SerialNumber = null,
        UnitId = di.UnitId,
        Transports = new DeviceTransports { Usb = di.Transport.Usb, Equad = di.Transport.EQuad, Btle = di.Transport.Btle, Bluetooth = di.Transport.Bluetooth },
        ModelIds = di.ModelId,
        ExtendedModelId = di.ExtendedModelId,
    };

    private static BatteryInfo MapBattery(HidppBatteryInfo b) => new()
    {
        Percentage = b.ChargingPercentage,
        Level = b.Level switch
        {
            HidppBatteryLevel.Critical => BatteryLevel.Critical,
            HidppBatteryLevel.Low => BatteryLevel.Low,
            HidppBatteryLevel.Good => BatteryLevel.Good,
            HidppBatteryLevel.Full => BatteryLevel.Full,
            _ => BatteryLevel.Unknown,
        },
        Status = b.Status switch
        {
            HidppBatteryStatus.Discharging => BatteryStatus.Discharging,
            HidppBatteryStatus.Charging => BatteryStatus.Charging,
            HidppBatteryStatus.ChargingSlow => BatteryStatus.ChargingSlow,
            HidppBatteryStatus.Full => BatteryStatus.Full,
            HidppBatteryStatus.Error => BatteryStatus.Error,
            _ => BatteryStatus.Unknown,
        },
    };

    private static async Task<T?> TryAsync<T>(Func<Task<T>> op) where T : class
    {
        try { return await op().ConfigureAwait(false); } catch { return null; }
    }

    private static async Task<T?> TryStructAsync<T>(Func<Task<T>> op) where T : struct
    {
        try { return await op().ConfigureAwait(false); } catch { return null; }
    }
}
