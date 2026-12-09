using OpenLogi.Agent;
using OpenLogi.Core;
using OpenLogi.Core.Actions;
using OpenLogi.Core.Config;
using OpenLogi.Core.Gestures;
using OpenLogi.HidPP.Feature;

namespace OpenLogi.Tests;

/// <summary>Thumb wheel rotation bindings (gh-21): 0x2150 decode, stepping, and when the wheel is diverted.</summary>
public class ThumbwheelTests
{
    private const string Dev = "0b034";
    private const string Chrome = "chrome.exe";

    // ── ThumbWheel 0x2150 wire format ────────────────────────────────────────

    [Fact]
    public void InfoParsesBigEndianResolutions()
    {
        // native 18, diverted 120, default-direction flag set, capabilities 0x0d
        var info = ThumbWheelInfo.FromPayload([0x00, 0x12, 0x00, 0x78, 0x01, 0x0d, 0x00, 0x00]);
        Assert.Equal(new ThumbWheelInfo(18, 120, true, 0x0d), info);
    }

    [Fact]
    public void ReportingRoundTripsDivertAndInvert()
    {
        Assert.Equal(new ThumbWheelReporting(true, false), ThumbWheelReporting.FromPayload([0x01, 0x00]));
        Assert.Equal(new ThumbWheelReporting(false, true), ThumbWheelReporting.FromPayload([0x00, 0x01]));
        Assert.Equal(new byte[] { 1, 1, 0 }, new ThumbWheelReporting(true, true).ToArgs());
        Assert.Equal(new byte[] { 0, 0, 0 }, new ThumbWheelReporting(false, false).ToArgs());
    }

    [Fact]
    public void DivertingPreservesTheInvertBit()
    {
        var reporting = ThumbWheelReporting.FromPayload([0x00, 0x01]);
        Assert.Equal(new byte[] { 1, 1, 0 }, (reporting with { Diverted = true }).ToArgs());
    }

    [Fact]
    public void RotationEventDecodesSignedDeltaTimestampAndStatus()
    {
        // rotation 0xfffb = -5, timestamp 0x0102, status 2 (active), flags 0x04
        var ev = ThumbWheelFeature.DecodeEventPayload(0, [0xff, 0xfb, 0x01, 0x02, 0x02, 0x04]);
        Assert.Equal(new ThumbWheelEvent(-5, 0x0102, ThumbWheelRotationStatus.Active, 0x04), ev);
        Assert.Equal(new ThumbWheelEvent(7, 0, ThumbWheelRotationStatus.Start, 0),
            ThumbWheelFeature.DecodeEventPayload(0, [0x00, 0x07, 0x00, 0x00, 0x01, 0x00]));
    }

    [Fact]
    public void UnknownEventSubIdDecodesToNull() =>
        Assert.Null(ThumbWheelFeature.DecodeEventPayload(1, [0, 0, 0, 0, 0, 0]));

    // ── Stepping ─────────────────────────────────────────────────────────────

    [Fact]
    public void OneRevolutionYieldsTheNativeStepCount()
    {
        var stepper = new ThumbwheelStepper(nativeResolution: 18, divertedResolution: 120);
        Assert.Equal(6, stepper.CountsPerStep);
        var steps = 0;
        for (var i = 0; i < 108; i++) steps += stepper.Add(1); // 18 steps' worth of travel
        Assert.Equal(18, steps);
    }

    [Fact]
    public void PartialTravelCarriesAndALargeEventYieldsSeveralSteps()
    {
        var stepper = new ThumbwheelStepper(18, 120);
        Assert.Equal(0, stepper.Add(5));
        Assert.Equal(1, stepper.Add(1));
        Assert.Equal(-3, stepper.Add(-18));
    }

    [Fact]
    public void ReversalDropsLeftoverTravel()
    {
        var stepper = new ThumbwheelStepper(18, 120);
        Assert.Equal(0, stepper.Add(5));
        // Without the drop this would need 11 counts back before the first step.
        Assert.Equal(-1, stepper.Add(-6));
    }

    [Fact]
    public void ResetDropsAPartialStep()
    {
        var stepper = new ThumbwheelStepper(18, 120);
        stepper.Add(5);
        stepper.Reset();
        Assert.Equal(0, stepper.Add(5));
    }

    [Fact]
    public void CoarseDivertedResolutionStepsOnEveryCount()
    {
        var stepper = new ThumbwheelStepper(nativeResolution: 24, divertedResolution: 12);
        Assert.Equal(1, stepper.CountsPerStep);
        Assert.Equal(2, stepper.Add(2));
    }

    [Fact]
    public void ZeroResolutionIsRejected()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new ThumbwheelStepper(0, 120));
        Assert.Throws<ArgumentOutOfRangeException>(() => new ThumbwheelStepper(18, 0));
    }

    // ── When the wheel is diverted, and what a step fires ────────────────────

    [Fact]
    public void UnconfiguredWheelStaysNative()
    {
        Assert.False(new Config().ThumbwheelRotationRemapped(Dev));
    }

    [Fact]
    public void RemappingEitherDirectionDivertsTheWheel()
    {
        var cfg = new Config();
        cfg.SetBinding(Dev, ButtonId.ThumbwheelScrollUp, new Binding.Single(MouseAction.VolumeUp));
        Assert.True(cfg.ThumbwheelRotationRemapped(Dev));

        // Explicitly storing the built-in action is not a remap.
        cfg.SetBinding(Dev, ButtonId.ThumbwheelScrollUp,
            new Binding.Single(Bindings.DefaultBinding(ButtonId.ThumbwheelScrollUp)));
        Assert.False(cfg.ThumbwheelRotationRemapped(Dev));
    }

    [Fact]
    public void AnAppProfileRemapDivertsTheWheelToo()
    {
        var cfg = new Config();
        cfg.AddAppProfile(Dev, Chrome, "Google Chrome", null);
        Assert.False(cfg.ThumbwheelRotationRemapped(Dev));

        cfg.SetAppOverride(Dev, Chrome, ButtonId.ThumbwheelScrollDown, GestureDirection.Click, MouseAction.PrevTab);
        Assert.True(cfg.ThumbwheelRotationRemapped(Dev));

        cfg.DeleteAppProfile(Dev, Chrome);
        Assert.False(cfg.ThumbwheelRotationRemapped(Dev));
    }

    [Fact]
    public void StepsResolveToTheBoundActionPerDirection()
    {
        // The configuration from gh-21.
        var cfg = new Config();
        cfg.SetBinding(Dev, ButtonId.ThumbwheelScrollUp, new Binding.Single(MouseAction.VolumeUp));
        cfg.SetBinding(Dev, ButtonId.ThumbwheelScrollDown, new Binding.Single(MouseAction.VolumeDown));
        var bindings = BindingMaps.BindingsFor(cfg, Dev, null);

        Assert.Equal(ButtonId.ThumbwheelScrollUp, AgentRuntime.ThumbwheelButton(3));
        Assert.Equal(ButtonId.ThumbwheelScrollDown, AgentRuntime.ThumbwheelButton(-1));
        Assert.Equal(MouseAction.VolumeUp, bindings[AgentRuntime.ThumbwheelButton(1)]);
        Assert.Equal(MouseAction.VolumeDown, bindings[AgentRuntime.ThumbwheelButton(-1)]);
    }

    [Fact]
    public void ADivertedWheelStillScrollsWhereItIsNotRemapped()
    {
        // Only Chrome remaps it; elsewhere each step re-injects the horizontal scroll.
        var cfg = new Config();
        cfg.AddAppProfile(Dev, Chrome, "Google Chrome", null);
        cfg.SetAppOverride(Dev, Chrome, ButtonId.ThumbwheelScrollUp, GestureDirection.Click, MouseAction.NextTab);

        Assert.Equal(MouseAction.NextTab, BindingMaps.BindingsFor(cfg, Dev, Chrome)[ButtonId.ThumbwheelScrollUp]);
        Assert.Equal(MouseAction.HorizontalScrollRight, BindingMaps.BindingsFor(cfg, Dev, null)[ButtonId.ThumbwheelScrollUp]);
    }
}
