using HidSharp;
using HidSharp.Reports;
using OpenLogi.HidPP.Channel;

namespace OpenLogi.Hid;

/// <summary>
/// A <see cref="IRawHidChannel"/> backed by HidSharp, for the Windows HID stack.
/// Replaces the Rust <c>async-hid</c> transport (<c>openlogi-hid::transport</c> +
/// <c>windows_hid.rs</c>); the multi-method write fallback there is a future
/// hardening step — this uses HidSharp's stream write.
/// </summary>
[System.Diagnostics.DebuggerDisplay("{DebuggerText,nq}")]
public sealed class WindowsRawHidChannel : IRawHidChannel, IDisposable
{
    // The Bluetooth HID-over-GATT service id, present in the device path of a BLE node.
    private const string BleHidServiceId = "00001812-0000-1000-8000-00805f9b34fb";

    private readonly HidStream _stream;
    private readonly int _maxInput;
    private readonly int _maxOutput;
    private readonly (bool SupportsShort, bool SupportsLong)? _support;
    private ChannelDiagnostics? _diagnostics;

    public ushort VendorId { get; }
    public ushort ProductId { get; }

    /// <summary>The full OS device path of the node this handle is open on.</summary>
    public string DevicePath { get; }

    /// <inheritdoc/>
    public string NodeDescription { get; }

    /// <inheritdoc/>
    public void AttachDiagnostics(ChannelDiagnostics diagnostics) => _diagnostics = diagnostics;

    // What the debugger shows for `this` when it stops inside a read or write: the
    // device, its users and the handle state once a HidppChannel owns this, else the node.
    private string DebuggerText => _diagnostics?.Describe() ?? NodeDescription;

    private WindowsRawHidChannel(HidDevice device, HidStream stream, (bool, bool)? support)
    {
        _stream = stream;
        // No read timeout: a HidSharp read blocks until a report arrives or the stream
        // is closed from another thread, which unblocks it within ~1 ms as an
        // ObjectDisposedException("Closed.") — HARDWARE-VERIFIED 2026-10-15 on the MX
        // Anywhere 3S over BLE. The former 250 ms timeout made HidSharp throw a
        // TimeoutException four times a second per idle channel (caught and ignored,
        // but a constant first-chance exception stream in the debugger). Cancellation
        // now closes the stream instead; see ReadReportAsync.
        _stream.ReadTimeout = Timeout.Infinite;
        _stream.WriteTimeout = 1000;
        _maxInput = Math.Max(device.GetMaxInputReportLength(), HidppMessage.LongReportLength);
        // Windows rejects HID writes that aren't exactly the interface's output
        // report length (Win32 error 87). Do NOT floor this to the long-report
        // size: LIGHTSPEED receivers expose a short-only interface (7-byte
        // reports) where a padded 20-byte write fails — HARDWARE-VERIFIED on a
        // G915 dongle (046d:c547). Combined Bolt/Unifying interfaces report 20
        // here, so their behavior is unchanged.
        _maxOutput = device.GetMaxOutputReportLength();
        _support = support;
        VendorId = (ushort)device.VendorID;
        ProductId = (ushort)device.ProductID;
        DevicePath = device.DevicePath;
        NodeDescription = DescribeNode(VendorId, ProductId, DevicePath, support);
    }

    /// <summary>
    /// The node in one phrase, built once per open: ids, interface/collection, transport
    /// when it is Bluetooth LE, which HID++ report sizes it carries and — on a receiver —
    /// which half of the split it is. E.g. <c>046d:c547 mi_02&amp;col01 short-only (receiver control)</c>.
    /// </summary>
    public static string DescribeNode(ushort vendorId, ushort productId, string devicePath, (bool Short, bool Long)? support)
    {
        var text = new System.Text.StringBuilder($"{vendorId:x4}:{productId:x4}");
        var detail = HidCollectionPath.InterfaceDetail(devicePath);
        if (detail.Length > 0) text.Append(' ').Append(detail);
        if (devicePath.Contains(BleHidServiceId, StringComparison.OrdinalIgnoreCase)) text.Append(" BLE");
        if (support is { } s)
        {
            text.Append(s switch
            {
                (true, true) => " short+long",
                (true, false) => " short-only",
                _ => " long-only",
            });
            if (OpenLogi.HidPP.Receiver.Receivers.IsReceiverPid(vendorId, productId))
                text.Append(s.Short ? " (receiver control)" : " (receiver device traffic)");
        }
        return text.ToString();
    }

    /// <summary>Open a HID device into a raw channel.</summary>
    public static WindowsRawHidChannel Open(HidDevice device)
    {
        var support = DetectSupport(device);
        var stream = device.Open();
        return new WindowsRawHidChannel(device, stream, support);
    }

    public Task<int> WriteReportAsync(ReadOnlyMemory<byte> src)
    {
        var buffer = new byte[Math.Max(src.Length, _maxOutput)];
        src.CopyTo(buffer);
        _stream.Write(buffer, 0, buffer.Length);
        return Task.FromResult(src.Length);
    }

    /// <summary>
    /// Reads the next HID input report into <paramref name="buf"/> and returns the byte count copied.
    ///
    /// Note1:
    /// Cancellation is only ever the channel being disposed, so closing the
    /// stream is the right way to unblock the read (the owner disposes the
    /// channel right after; a second Dispose is harmless). A token already
    /// cancelled fires the callback synchronously here, and the read below
    /// then fails as "Closed." straight away.
    /// Note2:
    /// Report the cancelled read as "no data": the read loop sees its token
    /// and exits. Throwing an OperationCanceledException here left our code
    /// through Task.Run, so the debugger stopped on it as user-unhandled on
    /// every channel close — each sweep at startup and on every power-on.
    /// Note3:
    /// Anything else (IOException from a stale handle, ObjectDisposedException
    /// from a close we did not request) is a failed read: the read loop backs
    /// off and, after sustained failure, asks for a reopen. HidSharp's own
    /// exception says nothing about which handle failed, and this is where the
    /// debugger stops (the exception leaves our code through Task.Run) — so
    /// rethrow it with the device, its users and the read history in the
    /// message, which is what the debugger's exception window shows. Only on
    /// failure, so it costs nothing while reads work.
    /// </summary>
    public Task<int> ReadReportAsync(Memory<byte> buf, CancellationToken cancellationToken) =>
        Task.Run(() =>
        {
            using var unblock = cancellationToken.Register(static s => ((HidStream)s!).Close(), _stream);
            var temp = new byte[_maxInput];
            try
            {
                var n = _stream.Read(temp, 0, temp.Length);
                var len = Math.Min(n, buf.Length);
                temp.AsSpan(0, len).CopyTo(buf.Span);
                return len;
            }
            catch (ObjectDisposedException) when (cancellationToken.IsCancellationRequested)
            {
                return 0;
            }
            catch (Exception e)
            {
                throw new ChannelException(ChannelErrorKind.Implementation,
                    $"HID read failed: {DebuggerText} — "
                    + $"{_diagnostics?.DescribeReads() ?? "no read history"} — {ChannelDiagnostics.DescribeException(e)}", e);
            }
        }, CancellationToken.None); // the token ends the read via the close above, never by cancelling the task

    public (bool SupportsShort, bool SupportsLong)? SupportsShortLongHidpp() => _support;

    public void Dispose()
    {
        // Idempotent: the read's cancellation callback may already have closed it.
        try { _stream.Dispose(); } catch (ObjectDisposedException) { /* already closed */ }
    }

    /// <summary>
    /// Detect HID++ short (report id 0x10) / long (0x11) support from the device's
    /// report descriptor, falling back to the max input report length if the
    /// descriptor can't be parsed. Returns <c>null</c> only when neither is present.
    /// </summary>
    public static (bool SupportsShort, bool SupportsLong)? DetectSupport(HidDevice device)
    {
        bool shortSup = false, longSup = false;
        try
        {
            var descriptor = device.GetReportDescriptor();
            foreach (var report in descriptor.Reports)
            {
                if (report.ReportType != ReportType.Input) continue;
                if (report.ReportID == HidppMessage.ShortReportId) shortSup = true;
                if (report.ReportID == HidppMessage.LongReportId) longSup = true;
            }
        }
        catch
        {
            var max = device.GetMaxInputReportLength();
            shortSup = max >= HidppMessage.ShortReportLength;
            longSup = max >= HidppMessage.LongReportLength;
        }
        return shortSup || longSup ? (shortSup, longSup) : null;
    }
}
