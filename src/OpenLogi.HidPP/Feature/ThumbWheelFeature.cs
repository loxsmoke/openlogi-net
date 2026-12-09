using System.Buffers.Binary;
using System.Threading.Channels;
using OpenLogi.HidPP.Channel;

namespace OpenLogi.HidPP.Feature;

/// <summary>
/// Static thumb wheel description from getThumbwheelInfo (fn 0):
/// <see cref="NativeResolution"/> is the number of steps one revolution produces
/// in native (HID) mode, <see cref="DivertedResolution"/> the number of rotation
/// increments one revolution produces in diverted (HID++) mode.
/// </summary>
public readonly record struct ThumbWheelInfo(
    ushort NativeResolution, ushort DivertedResolution, bool DefaultDirectionFlag, byte Capabilities)
{
    public static ThumbWheelInfo FromPayload(ReadOnlySpan<byte> p) => new(
        BinaryPrimitives.ReadUInt16BigEndian(p[..2]),
        BinaryPrimitives.ReadUInt16BigEndian(p[2..4]),
        (p[4] & 0x01) != 0,
        p[5]);
}

/// <summary>
/// The thumb wheel's reporting state (get/setThumbwheelReporting, fn 1/2): byte 0
/// bit 0 is the report target (set = diverted to HID++ events, clear = native
/// HID horizontal scroll), byte 1 bit 0 inverts the rotation direction.
/// </summary>
public readonly record struct ThumbWheelReporting(bool Diverted, bool Inverted)
{
    public static ThumbWheelReporting FromPayload(ReadOnlySpan<byte> p) =>
        new((p[0] & 0x01) != 0, (p[1] & 0x01) != 0);

    public byte[] ToArgs() => [(byte)(Diverted ? 1 : 0), (byte)(Inverted ? 1 : 0), 0];
}

/// <summary>Where in a turn a diverted thumb wheel rotation event falls.</summary>
public enum ThumbWheelRotationStatus : byte
{
    Inactive = 0,
    Start = 1,
    Active = 2,
    Stop = 3,
}

/// <summary>
/// A diverted thumb wheel rotation (event 0). <see cref="Rotation"/> is the signed
/// increment since the previous event, in <see cref="ThumbWheelInfo.DivertedResolution"/> units.
/// </summary>
public readonly record struct ThumbWheelEvent(
    short Rotation, ushort Timestamp, ThumbWheelRotationStatus Status, byte Flags);

/// <summary>
/// The `ThumbWheel` / 0x2150 feature — the horizontal thumb wheel of the MX Master
/// family. Controls whether rotation reaches the OS as native horizontal scrolling
/// or is diverted to HID++ rotation events. Mirrors Solaar's THUMB_WHEEL. Dispose
/// to remove the event listener.
/// </summary>
public sealed class ThumbWheelFeature : ICreatableFeature<ThumbWheelFeature>, IDisposable
{
    public static ushort Id => 0x2150;
    public static byte StartingVersion => 0;

    private readonly FeatureEndpoint _endpoint;
    private readonly EventEmitter<ThumbWheelEvent> _emitter = new();
    private readonly IDisposable _listener;

    private ThumbWheelFeature(HidppChannel channel, byte deviceIndex, byte featureIndex)
    {
        _endpoint = new FeatureEndpoint(channel, deviceIndex, featureIndex);
        _listener = channel.AddMsgListenerGuarded((raw, matched) =>
        {
            var ev = FeatureEndpoint.EventPayload(raw, matched, deviceIndex, featureIndex);
            if (ev is null) return;
            var decoded = DecodeEventPayload(ev.Value.SubId.ToLo(), ev.Value.Payload);
            if (decoded is { } rotation) _emitter.Emit(rotation);
        });
    }

    public static ThumbWheelFeature Create(HidppChannel channel, byte deviceIndex, byte featureIndex) =>
        new(channel, deviceIndex, featureIndex);

    /// <summary>Subscribe to diverted rotation events.</summary>
    public ChannelReader<ThumbWheelEvent> Listen() => _emitter.CreateReceiver();

    /// <summary>The wheel's static description — resolutions and flags (getThumbwheelInfo, fn 0).</summary>
    public async Task<ThumbWheelInfo> GetInfoAsync() =>
        ThumbWheelInfo.FromPayload((await _endpoint.CallAsync(0, [0, 0, 0]).ConfigureAwait(false)).ExtendPayload());

    /// <summary>The current report target and direction (getThumbwheelReporting, fn 1).</summary>
    public async Task<ThumbWheelReporting> GetReportingAsync() =>
        ThumbWheelReporting.FromPayload((await _endpoint.CallAsync(1, [0, 0, 0]).ConfigureAwait(false)).ExtendPayload());

    /// <summary>Set the report target and direction (setThumbwheelReporting, fn 2).</summary>
    public async Task SetReportingAsync(ThumbWheelReporting reporting) =>
        await _endpoint.CallAsync(2, reporting.ToArgs()).ConfigureAwait(false);

    public void Dispose() => _listener.Dispose();

    /// <summary>
    /// Decode an unsolicited 0x2150 event payload by its sub-id. Rotation (0):
    /// bytes 0–1 are the signed big-endian rotation increment, bytes 2–3 a
    /// timestamp, byte 4 the rotation status, byte 5 touch/proximity/tap flags.
    /// </summary>
    public static ThumbWheelEvent? DecodeEventPayload(byte functionId, ReadOnlySpan<byte> p) => functionId switch
    {
        0 => new ThumbWheelEvent(
            BinaryPrimitives.ReadInt16BigEndian(p[..2]),
            BinaryPrimitives.ReadUInt16BigEndian(p[2..4]),
            p[4] <= (byte)ThumbWheelRotationStatus.Stop ? (ThumbWheelRotationStatus)p[4] : ThumbWheelRotationStatus.Active,
            p[5]),
        _ => null,
    };
}
