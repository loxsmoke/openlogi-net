using System.Threading.Channels;
using OpenLogi.HidPP.Feature;
using DiagnosticLog = OpenLogi.Core.Logging.DiagnosticLog;

namespace OpenLogi.Hid;

public sealed partial class DeviceSession
{
    // ── Thumb wheel rotation (ThumbWheel 0x2150, diverted) ───────────────────

    /// <summary>
    /// Divert the thumb wheel so its rotation stops reaching the OS as native
    /// horizontal scrolling and arrives as 0x2150 rotation events instead, reduced
    /// to discrete steps (<see cref="OpenLogi.Core.ThumbwheelStepper"/>) and handed
    /// to <paramref name="onSteps"/>: positive for "up" rotation, negative for
    /// "down". Returns a handle that restores native reporting on dispose, or
    /// <c>null</c> if the device has no 0x2150. The invert bit is preserved both
    /// ways. Mirrors the smooth-scroll capture in <c>DeviceSession.Scrolling.cs</c>.
    ///
    /// HARDWARE-UNVERIFIED: the live divert→event→dispatch path (and which way the
    /// wheel reports as positive) needs a mouse with a thumb wheel; the event
    /// decode and stepping are pure + tested.
    /// </summary>
    public async Task<IAsyncDisposable?> StartThumbwheelCaptureAsync(System.Action<int> onSteps)
    {
        if (_device.GetFeature<ThumbWheelFeature>() is not { } wheel) return null;
        try
        {
            var info = await wheel.GetInfoAsync().ConfigureAwait(false);
            if (info.NativeResolution == 0 || info.DivertedResolution == 0)
            {
                DiagnosticLog.Warn("capture",
                    $"thumb wheel: device reports unusable resolutions (native {info.NativeResolution}, diverted {info.DivertedResolution}) — not diverting");
                wheel.Dispose();
                return null;
            }
            var stepper = new OpenLogi.Core.ThumbwheelStepper(info.NativeResolution, info.DivertedResolution);
            var reporting = await wheel.GetReportingAsync().ConfigureAwait(false);
            await wheel.SetReportingAsync(reporting with { Diverted = true }).ConfigureAwait(false);
            DiagnosticLog.Info("capture",
                $"thumb wheel diverted (native {info.NativeResolution}, diverted {info.DivertedResolution}, {stepper.CountsPerStep} per step)");
            return new ThumbwheelCapture(wheel, _device.GetFeature<WirelessDeviceStatusFeature>(), stepper, onSteps);
        }
        catch (Exception ex)
        {
            DiagnosticLog.Warn("capture", $"thumb wheel: divert failed: {ex.Message}");
            CaptureArmFailed = true;
            wheel.Dispose();
            return null;
        }
    }

    /// <summary>
    /// Pumps diverted thumb wheel rotation through the stepper into the dispatch
    /// callback, and restores native horizontal scrolling on dispose (a diverted
    /// wheel does nothing once no one listens).
    /// </summary>
    private sealed class ThumbwheelCapture : IAsyncDisposable
    {
        private readonly ThumbWheelFeature _wheel;
        private readonly WirelessDeviceStatusFeature? _wireless;
        private readonly CancellationTokenSource _cts = new();
        private readonly Task _pump;
        private readonly Task _keepalive;

        public ThumbwheelCapture(
            ThumbWheelFeature wheel, WirelessDeviceStatusFeature? wireless,
            OpenLogi.Core.ThumbwheelStepper stepper, System.Action<int> onSteps)
        {
            _wheel = wheel;
            _wireless = wireless;
            _pump = PumpAsync(wheel.Listen(), stepper, onSteps, _cts.Token);
            _keepalive = ReassertDivertLoopAsync(wireless?.Listen(), async () =>
            {
                var reporting = await _wheel.GetReportingAsync().ConfigureAwait(false);
                if (!reporting.Diverted)
                    await _wheel.SetReportingAsync(reporting with { Diverted = true }).ConfigureAwait(false);
                return true;
            }, "thumb wheel", _cts.Token);
        }

        private static async Task PumpAsync(
            ChannelReader<ThumbWheelEvent> reader, OpenLogi.Core.ThumbwheelStepper stepper,
            System.Action<int> onSteps, CancellationToken ct)
        {
            try
            {
                await foreach (var ev in reader.ReadAllAsync(ct).ConfigureAwait(false))
                {
                    // Each turn starts clean: a partial step left from the last one is stale.
                    if (ev.Status == ThumbWheelRotationStatus.Start) stepper.Reset();
                    var steps = stepper.Add(ev.Rotation);
                    if (steps != 0) onSteps(steps);
                }
            }
            catch (OperationCanceledException) { /* shutting down */ }
            catch (Exception ex)
            {
                // A dead pump means a diverted wheel that does nothing — make it visible.
                DiagnosticLog.Warn("capture", $"thumb wheel pump ended: {ex.Message}");
            }
        }

        public async ValueTask DisposeAsync()
        {
            _cts.Cancel();
            try { await _pump.ConfigureAwait(false); } catch { /* already faulted/cancelled */ }
            try { await _keepalive.ConfigureAwait(false); } catch { /* cancellation */ }
            try
            {
                var reporting = await _wheel.GetReportingAsync().ConfigureAwait(false);
                await _wheel.SetReportingAsync(reporting with { Diverted = false }).ConfigureAwait(false);
                DiagnosticLog.Info("capture", "thumb wheel: restored native reporting");
            }
            catch { DiagnosticLog.Info("capture", "thumb wheel: released (device gone, nothing to restore)"); }
            _wireless?.Dispose();
            _wheel.Dispose();
            _cts.Dispose();
        }
    }
}
