using OpenLogi.Core.Logging;

namespace OpenLogi.HidPP.Channel;

/// <summary>
/// A HID communication channel supporting HID++. Maps incoming reports to
/// previously sent requests by predicate. Ported from Rust
/// <c>channel::HidppChannel</c>; the Rust read thread becomes an async read loop.
/// </summary>
[System.Diagnostics.DebuggerDisplay("{Diagnostics.Describe(),nq}")]
public sealed class HidppChannel : IAsyncDisposable
{
    /// <summary>Default time budget for <see cref="SendAsync"/> (write + response wait).</summary>
    public static readonly TimeSpan SendResponseTimeout = TimeSpan.FromSeconds(5);

    /// <summary>First pause after a failed read; doubles per consecutive failure.</summary>
    public static readonly TimeSpan InitialReadFailureBackoff = TimeSpan.FromMilliseconds(250);

    /// <summary>Ceiling for the read-failure backoff.</summary>
    public static readonly TimeSpan MaxReadFailureBackoff = TimeSpan.FromSeconds(1);

    /// <summary>
    /// How long reads must fail without a break before <see cref="ReadsDead"/> is
    /// raised. A napping BLE mouse never trips this: its reads merely time out
    /// (no report), they don't fail. Only a stale handle fails every read, and in
    /// two weeks of field logs such a handle never came back on its own — recovery
    /// always needed a fresh open, which until now only a PnP node change triggered.
    /// </summary>
    public static readonly TimeSpan DefaultDeadReadThreshold = TimeSpan.FromSeconds(10);

    /// <summary>
    /// Raised once (off the UI thread) when reads have failed continuously for the
    /// dead-read threshold: the OS handle is presumed stale and the owner should
    /// reopen the device. Re-armed if reads ever recover.
    /// </summary>
    public event Action? ReadsDead;

    public bool SupportsShort { get; }
    public bool SupportsLong { get; }
    public ushort VendorId { get; }
    public ushort ProductId { get; }

    /// <summary>Which handle this is, who uses it and why — for the log and the debugger.</summary>
    public ChannelDiagnostics Diagnostics { get; }

    private readonly IRawHidChannel _raw;
    private readonly object _swLock = new();
    private bool _rotateSwId;
    private byte _swId = 0x01;

    private readonly object _pendingLock = new();
    private readonly List<PendingMessage> _pending = [];
    private long _pendingId = 1;

    private readonly object _listenerLock = new();
    private readonly Dictionary<uint, Action<HidppMessage, bool>> _listeners = [];
    private readonly Random _rng = new();

    private readonly CancellationTokenSource _cts = new();
    private readonly Task _readLoop;
    private readonly TimeSpan _deadReadThreshold;

    private HidppChannel(IRawHidChannel raw, bool supportsShort, bool supportsLong, TimeSpan deadReadThreshold, ChannelUse? use)
    {
        _raw = raw;
        Diagnostics = new ChannelDiagnostics(raw.NodeDescription);
        if (use is not null) Diagnostics.AddUse(use);
        raw.AttachDiagnostics(Diagnostics);
        SupportsShort = supportsShort;
        SupportsLong = supportsLong;
        VendorId = raw.VendorId;
        ProductId = raw.ProductId;
        _deadReadThreshold = deadReadThreshold;
        _readLoop = Task.Run(() => ReadLoopAsync(_cts.Token));
    }

    /// <summary>
    /// Construct a HID++ channel from a raw channel, or throw if HID++ is
    /// unsupported. Takes ownership of <paramref name="raw"/> either way: a
    /// rejected channel is disposed here rather than leaking its HID handle.
    /// </summary>
    /// <param name="raw">The HID collection to own.</param>
    /// <param name="deadReadThreshold">Override of <see cref="DefaultDeadReadThreshold"/> (tests).</param>
    /// <param name="use">
    /// Who opens the channel and why, when the opener is its only user (the inventory
    /// sweep, a CLI command). Pooled channels get their users from the leases instead.
    /// </param>
    public static Task<HidppChannel> FromRawChannelAsync(
        IRawHidChannel raw, TimeSpan? deadReadThreshold = null, ChannelUse? use = null)
    {
        var support = raw.SupportsShortLongHidpp();
        if (support is null || (!support.Value.SupportsShort && !support.Value.SupportsLong))
        {
            (raw as IDisposable)?.Dispose();
            throw support is null
                ? new NotSupportedException(
                    "report-descriptor parsing is not implemented yet; the raw channel must report short/long support directly (section 4)")
                : new ChannelException(ChannelErrorKind.HidppNotSupported);
        }
        return Task.FromResult(new HidppChannel(raw, support.Value.SupportsShort, support.Value.SupportsLong,
            deadReadThreshold ?? DefaultDeadReadThreshold, use));
    }

    // ── Software id ──────────────────────────────────────────────────────────

    /// <summary>Set the software id returned by the next <see cref="GetSwId"/>. Avoid 0 (device notifications).</summary>
    public void SetSwId(U4 swId)
    {
        lock (_swLock) _swId = swId.ToLo();
    }

    /// <summary>Set whether <see cref="GetSwId"/> increments after each call (eases response→request mapping).</summary>
    public void SetRotatingSwId(bool enable)
    {
        lock (_swLock) _rotateSwId = enable;
    }

    /// <summary>Provide a software id for the next message; may rotate (skipping 0, reserved for notifications).</summary>
    public U4 GetSwId()
    {
        lock (_swLock)
        {
            if (!_rotateSwId)
                return U4.FromLo(_swId);
            var current = _swId;
            _swId = (byte)((current & 0x0f) == 0x0f ? 0x01 : current + 1);
            return U4.FromLo(current);
        }
    }

    // ── Sending ──────────────────────────────────────────────────────────────

    /// <summary>Send a message and wait for a matching response, bounded by <see cref="SendResponseTimeout"/>.</summary>
    public Task<HidppMessage> SendAsync(HidppMessage msg, Func<HidppMessage, bool> responsePredicate) =>
        SendWithTimeoutAsync(msg, responsePredicate, SendResponseTimeout);

    /// <summary>Send a message and wait for a matching response, bounded by <paramref name="timeout"/>.</summary>
    public async Task<HidppMessage> SendWithTimeoutAsync(
        HidppMessage msg, Func<HidppMessage, bool> responsePredicate, TimeSpan timeout)
    {
        msg = NormalizeOutgoing(msg);
        if (!SupportsMsg(msg))
            throw new ChannelException(ChannelErrorKind.MessageTypeNotSupported);

        var tcs = new TaskCompletionSource<HidppMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var id = AddPending(responsePredicate, tcs);

        try
        {
            await SendAndForgetAsync(msg).ConfigureAwait(false);
        }
        catch
        {
            RemovePending(id);
            throw;
        }

        using var delayCts = new CancellationTokenSource();
        var completed = await Task.WhenAny(tcs.Task, Task.Delay(timeout, delayCts.Token)).ConfigureAwait(false);
        if (completed == tcs.Task)
        {
            delayCts.Cancel();
            return await tcs.Task.ConfigureAwait(false);
        }

        RemovePending(id);
        throw new ChannelException(ChannelErrorKind.Timeout);
    }

    /// <summary>
    /// Send on this channel and accept the matching response from this channel or
    /// from <paramref name="replySibling"/>, whichever sees it first. Windows splits
    /// some receivers' HID++ into a short-only and a long-only collection (col01 /
    /// col02 — LIGHTSPEED, newer Bolt, and the Unifying 046d:c52b in issue #19), and a
    /// reply arrives on the collection that owns its report id, not on the one the
    /// request went out on. With no sibling this is the plain single-channel send.
    /// </summary>
    public async Task<HidppMessage> SendWithTimeoutAsync(
        HidppMessage msg, Func<HidppMessage, bool> responsePredicate, TimeSpan timeout, HidppChannel? replySibling)
    {
        if (replySibling is null || ReferenceEquals(replySibling, this))
            return await SendWithTimeoutAsync(msg, responsePredicate, timeout).ConfigureAwait(false);

        msg = NormalizeOutgoing(msg);
        if (!SupportsMsg(msg))
            throw new ChannelException(ChannelErrorKind.MessageTypeNotSupported);

        // One completion shared by a pending entry on each channel: the first read
        // loop to see a match completes it, and both entries are withdrawn after.
        var tcs = new TaskCompletionSource<HidppMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var hereId = AddPending(responsePredicate, tcs);
        var thereId = replySibling.AddPending(responsePredicate, tcs);
        try
        {
            await SendAndForgetAsync(msg).ConfigureAwait(false);
            return await tcs.Task.WaitAsync(timeout).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            throw new ChannelException(ChannelErrorKind.Timeout);
        }
        finally
        {
            RemovePending(hereId);
            replySibling.RemovePending(thereId);
        }
    }

    /// <summary><see cref="SendWithTimeoutAsync(HidppMessage, Func{HidppMessage, bool}, TimeSpan, HidppChannel?)"/> with the default <see cref="SendResponseTimeout"/>.</summary>
    public Task<HidppMessage> SendAsync(HidppMessage msg, Func<HidppMessage, bool> responsePredicate, HidppChannel? replySibling) =>
        SendWithTimeoutAsync(msg, responsePredicate, SendResponseTimeout, replySibling);

    /// <summary>Send a message without waiting for a response.</summary>
    public async Task SendAndForgetAsync(HidppMessage msg)
    {
        msg = NormalizeOutgoing(msg);
        if (!SupportsMsg(msg))
            throw new ChannelException(ChannelErrorKind.MessageTypeNotSupported);

        var buf = new byte[HidppMessage.LongReportLength];
        var len = msg.WriteRaw(buf);
        try
        {
            await _raw.WriteReportAsync(buf.AsMemory(0, len)).ConfigureAwait(false);
        }
        catch (Exception e)
        {
            throw new ChannelException(ChannelErrorKind.Implementation,
                $"raw write failed on {Diagnostics.Describe()} — {ChannelDiagnostics.DescribeException(e)}", e);
        }
    }

    /// <summary>Whether the channel supports the given message's report kind.</summary>
    public bool SupportsMsg(HidppMessage msg) =>
        msg.Kind == HidppReportKind.Short ? SupportsShort : SupportsLong;

    /// <summary>
    /// Re-frame a short message as long on a long-only channel. The HID++ header
    /// bytes sit at the same offsets in both widths, so only the report id and
    /// zero-padding change. A no-op on channels that advertise short support.
    /// </summary>
    private HidppMessage NormalizeOutgoing(HidppMessage msg)
    {
        if (msg.Kind == HidppReportKind.Short && !SupportsShort && SupportsLong)
        {
            var widened = new byte[HidppMessage.LongPayloadLength];
            msg.Payload.CopyTo(widened);
            return HidppMessage.Long(widened);
        }
        return msg;
    }

    private long AddPending(Func<HidppMessage, bool> responsePredicate, TaskCompletionSource<HidppMessage> tcs)
    {
        var id = Interlocked.Increment(ref _pendingId);
        lock (_pendingLock)
        {
            // Prune give-ups (an outer cancellation that abandoned the wait) so a
            // reused channel can't accumulate pending entries unboundedly.
            _pending.RemoveAll(p => p.Tcs.Task.IsCompleted);
            _pending.Add(new PendingMessage(id, responsePredicate, tcs));
        }
        return id;
    }

    private void RemovePending(long id)
    {
        lock (_pendingLock)
        {
            var pos = _pending.FindIndex(p => p.Id == id);
            if (pos >= 0) _pending.RemoveAt(pos);
        }
    }

    // ── Listeners ────────────────────────────────────────────────────────────

    /// <summary>Register a listener called for every incoming message (with whether it matched a request). Returns a handle.</summary>
    public uint AddMsgListener(Action<HidppMessage, bool> listener)
    {
        lock (_listenerLock)
        {
            uint hdl;
            do { hdl = (uint)_rng.Next(int.MinValue, int.MaxValue); } while (_listeners.ContainsKey(hdl));
            _listeners[hdl] = listener;
            return hdl;
        }
    }

    /// <summary>Register a listener removed automatically when the returned guard is disposed.</summary>
    public IDisposable AddMsgListenerGuarded(Action<HidppMessage, bool> listener)
    {
        var hdl = AddMsgListener(listener);
        return new ListenerGuard(this, hdl);
    }

    /// <summary>Remove a previously registered listener; returns whether one was found.</summary>
    public bool RemoveMsgListener(uint hdl)
    {
        lock (_listenerLock) return _listeners.Remove(hdl);
    }

    private async Task ReadLoopAsync(CancellationToken ct)
    {
        // Sized past the longest HID++ report: receiver interfaces also carry DJ
        // reports (ids 0x20/0x21, up to 32 bytes) and Windows reads always return
        // the collection maximum, so a 20-byte buffer would truncate real traffic.
        var buf = new byte[64];
        var backoff = TimeSpan.Zero;
        var firstBurst = true;
        var failingSince = DateTime.MinValue;
        var deadRaised = false;
        while (!ct.IsCancellationRequested)
        {
            int len;
            try
            {
                len = await _raw.ReadReportAsync(buf, ct).ConfigureAwait(false);
                if (len > 0) Diagnostics.OnRead();
                if (backoff != TimeSpan.Zero)
                {
                    backoff = TimeSpan.Zero;
                    deadRaised = false;
                    Log(firstBurst, "reads recovered");
                    firstBurst = false;
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception e)
            {
                // A stale HID handle (BLE device napping, unplug, sleep/resume
                // re-enumeration) fails INSTANTLY on every read — no timeout wait —
                // so a bare retry spun a full core per such channel. Back off
                // instead of giving up: a BLE device's handle starts working again
                // when it wakes (LIVE-OBSERVED via the capture keepalive), and for
                // a handle that never recovers one failed read per second is noise.
                if (backoff == TimeSpan.Zero)
                {
                    backoff = InitialReadFailureBackoff;
                    failingSince = DateTime.UtcNow;
                    // A raw channel may already have wrapped the failure with this
                    // channel's description (for the debugger); log the cause, not the wrapper.
                    var cause = e is ChannelException { InnerException: { } inner } ? inner : e;
                    Log(firstBurst,
                        $"read failed ({Diagnostics.DescribeReads()}) — {ChannelDiagnostics.DescribeException(cause)} — retrying with backoff");
                }
                else if (backoff < MaxReadFailureBackoff)
                {
                    backoff = TimeSpan.FromTicks(Math.Min(backoff.Ticks * 2, MaxReadFailureBackoff.Ticks));
                }
                if (!deadRaised && DateTime.UtcNow - failingSince >= _deadReadThreshold)
                {
                    // Sustained failure = stale handle (the device node may well still be
                    // present, so no PnP event will come): tell the owner to reopen.
                    deadRaised = true;
                    Log(firstBurst, $"reads failing for {_deadReadThreshold.TotalSeconds:0} s — handle presumed dead, asking owner to reopen");
                    try { ReadsDead?.Invoke(); }
                    catch (Exception ex) { DiagnosticLog.Warn("channel", $"ReadsDead handler threw: {ex.Message}"); }
                }
                try { await Task.Delay(backoff, ct).ConfigureAwait(false); }
                catch (OperationCanceledException) { break; }
                continue;
            }

            var msg = HidppMessage.ReadRaw(buf.AsSpan(0, len));
            if (msg is null) continue;

            var matched = false;
            lock (_pendingLock)
            {
                var pos = _pending.FindIndex(p => p.Predicate(msg));
                if (pos >= 0)
                {
                    var waiting = _pending[pos];
                    _pending.RemoveAt(pos);
                    waiting.Tcs.TrySetResult(msg);
                    matched = true;
                }
            }

            List<Action<HidppMessage, bool>> snapshot;
            lock (_listenerLock) snapshot = [.. _listeners.Values];
            foreach (var listener in snapshot)
                listener(msg, matched);
        }
    }

    /// <summary>
    /// A channel's first failure burst is the interesting one — log it at Info.
    /// Later bursts are routine (a BLE device naps between every use) and would
    /// flood the log, so they drop to Debug.
    /// </summary>
    private void Log(bool firstBurst, string text)
    {
        if (firstBurst) DiagnosticLog.Info("channel", $"{Diagnostics.Describe()}: {text}");
        else DiagnosticLog.Debug("channel", $"{Diagnostics.Describe()}: {text}");
    }

    private int _disposed;

    public async ValueTask DisposeAsync()
    {
        // Idempotent: a session shared between the device page and the persistent
        // captures can be disposed by both owners, and CancelAsync on the disposed
        // source throws — which once killed the capture re-activation mid-way and left
        // every diverted button dead (2026-11-12).
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        Diagnostics.MarkRetired("closed"); // keeps an earlier, more specific reason
        await _cts.CancelAsync().ConfigureAwait(false);
        try { await _readLoop.ConfigureAwait(false); }
        catch (OperationCanceledException) { /* expected */ }
        _cts.Dispose();
        // The channel owns its raw channel (see FromRawChannelAsync) — close it
        // here, or the HID handle stays open for the rest of the process.
        switch (_raw)
        {
            case IAsyncDisposable ad: await ad.DisposeAsync().ConfigureAwait(false); break;
            case IDisposable d: d.Dispose(); break;
        }
    }

    private sealed record PendingMessage(long Id, Func<HidppMessage, bool> Predicate, TaskCompletionSource<HidppMessage> Tcs);

    private sealed class ListenerGuard(HidppChannel channel, uint hdl) : IDisposable
    {
        private HidppChannel? _channel = channel;
        public void Dispose()
        {
            _channel?.RemoveMsgListener(hdl);
            _channel = null;
        }
    }
}
