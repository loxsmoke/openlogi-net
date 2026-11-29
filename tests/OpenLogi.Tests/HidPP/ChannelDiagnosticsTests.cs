using OpenLogi.Core.DeviceInfo;
using OpenLogi.Hid;
using OpenLogi.HidPP.Channel;

namespace OpenLogi.Tests.HidPP;

/// <summary>
/// The text the debugger and the log show for an open HID handle has to answer
/// "which device, and why is this handle open" on its own — a failing read is usually
/// looked at with nothing else to go on.
/// </summary>
public class ChannelDiagnosticsTests
{
    [Fact]
    public void EveryPurposeHasDisplayText()
    {
        foreach (var purpose in Enum.GetValues<ChannelPurpose>())
            Assert.False(string.IsNullOrWhiteSpace(purpose.Label()));
    }

    [Fact]
    public void NamesTheDeviceItsKindAndEveryUser()
    {
        var d = new ChannelDiagnostics("046d:b034 BLE short+long");
        d.AddUse(new ChannelUse(ChannelPurpose.Capture, "MX Anywhere 3S", DeviceKind.Mouse));
        d.AddUse(new ChannelUse(ChannelPurpose.DevicePage, "MX Anywhere 3S", DeviceKind.Mouse));

        var text = d.Describe();

        Assert.StartsWith("MX Anywhere 3S (Mouse) · 046d:b034 BLE short+long · #", text);
        Assert.EndsWith("used by: button/gesture capture, device page", text);
    }

    [Fact]
    public void AReceiverHandleSaysWhichUserServesWhichDevice()
    {
        var d = new ChannelDiagnostics("046d:c548 short+long (receiver control)");
        d.AddUse(new ChannelUse(ChannelPurpose.ReceiverWatch));
        d.AddUse(new ChannelUse(ChannelPurpose.Capture, "MX Master 3S", DeviceKind.Mouse, 2));
        d.AddUse(new ChannelUse(ChannelPurpose.LightingKeepalive, "MX Keys", DeviceKind.Keyboard, 1));

        var text = d.Describe();

        Assert.StartsWith("MX Master 3S (Mouse) slot 2 + MX Keys (Keyboard) slot 1 · ", text);
        Assert.EndsWith(
            "used by: receiver watch, button/gesture capture [MX Master 3S], lighting keepalive [MX Keys]", text);
    }

    [Fact]
    public void AnExpiredHandleStillSaysWhoseItWasAndWhy()
    {
        var d = new ChannelDiagnostics("046d:b034");
        var use = new ChannelUse(ChannelPurpose.Capture, "MX Anywhere 3S", DeviceKind.Mouse);
        d.AddUse(use);

        d.MarkRetired("reads dead");
        d.RemoveUse(use);       // the holder lets go after being told
        d.MarkRetired("closed"); // the close that follows must not overwrite the reason

        var text = d.Describe();
        Assert.True(d.IsRetired);
        Assert.StartsWith("MX Anywhere 3S (Mouse) · 046d:b034 · #", text);
        Assert.Contains("EXPIRED", text);
        Assert.Contains("(reads dead)", text);
        Assert.EndsWith("was: button/gesture capture", text);
    }

    [Fact]
    public void AHandleReleasedByItsLastUserRemembersThatUser()
    {
        var d = new ChannelDiagnostics("046d:b034");
        var use = new ChannelUse(ChannelPurpose.DevicePage, "MX Anywhere 3S", DeviceKind.Mouse);
        d.AddUse(use);
        d.RemoveUse(use);
        d.MarkRetired("last user released it");

        Assert.EndsWith("(last user released it) · was: device page", d.Describe());
    }

    [Fact]
    public void ReadHistoryTellsANeverWorkingHandleFromOneThatWentQuiet()
    {
        var d = new ChannelDiagnostics("046d:b034");
        Assert.Equal("no report ever read", d.DescribeReads());

        d.OnRead();
        d.OnRead();
        Assert.StartsWith("2 read(s), last ok ", d.DescribeReads());
    }

    [Fact]
    public void EachOpenGetsItsOwnNumber()
    {
        var first = new ChannelDiagnostics("046d:b034");
        var second = new ChannelDiagnostics("046d:b034");
        Assert.NotEqual(first.Sequence, second.Sequence);
    }

    [Fact]
    public void ExceptionTextKeepsTypeAndWin32Code()
    {
        var e = new IOException("The device is not connected", new System.ComponentModel.Win32Exception(1167));
        var text = ChannelDiagnostics.DescribeException(e);
        Assert.StartsWith("IOException 0x", text);
        Assert.Contains("(Win32 1167)", text);
        Assert.EndsWith("The device is not connected", text);
    }

    [Theory]
    [InlineData(0xc547, @"\\?\hid#vid_046d&pid_c547&mi_02&col01#8&2de4abc&0&0000#{guid}", true, false,
        "046d:c547 mi_02&col01 short-only (receiver control)")]
    [InlineData(0xc547, @"\\?\hid#vid_046d&pid_c547&mi_02&col02#8&2de4abc&0&0001#{guid}", false, true,
        "046d:c547 mi_02&col02 long-only (receiver device traffic)")]
    [InlineData(0xb034, @"\\?\hid#{00001812-0000-1000-8000-00805f9b34fb}_dev_vid&02046d_pid&b034&col02#9&1&0&0001#{guid}", true, true,
        "046d:b034 col02 BLE short+long")]
    public void NodeDescriptionTellsSiblingCollectionsApart(
        ushort pid, string path, bool supportsShort, bool supportsLong, string expected)
    {
        Assert.Equal(expected, WindowsRawHidChannel.DescribeNode(0x046d, pid, path, (supportsShort, supportsLong)));
    }

    [Fact]
    public async Task ChannelReportsReadFailuresAgainstItsDiagnostics()
    {
        var raw = new MockRawHidChannel { VendorId = 0x046d, ProductId = 0xb034, Support = (true, true) };
        await using var channel = await HidppChannel.FromRawChannelAsync(
            raw, use: new ChannelUse(ChannelPurpose.InventorySweep, "MX Anywhere 3S", DeviceKind.Mouse));

        Assert.Equal("046d:b034", channel.Diagnostics.Node);
        Assert.StartsWith("MX Anywhere 3S (Mouse) · 046d:b034 · #", channel.Diagnostics.Describe());
        Assert.EndsWith("used by: inventory sweep", channel.Diagnostics.Describe());
    }
}
