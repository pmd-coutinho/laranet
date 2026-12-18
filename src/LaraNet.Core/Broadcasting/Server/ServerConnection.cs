// Follows Laravel Reverb (laravel/reverb), MIT License, Copyright (c) Taylor Otwell: Connection.
// See THIRD-PARTY-NOTICES.md.
using System.Buffers;
using System.IO.Pipelines;
using System.Security.Cryptography;
using System.Text.Unicode;

namespace LaraNet.Core.Broadcasting.Server;

/// <summary>
/// One websocket connection: Reverb's <c>Connection</c>. It owns a bounded send queue drained by one writer loop,
/// and a reader loop that parses frames and hands complete messages to the server. A connection whose queue goes
/// over its byte or message bound is told it is over capacity (4100) and closed: memory per connection never grows
/// without limit.
/// <para>
/// The writer loop is the queue's only reader (<see cref="SendQueue"/> is single-reader: one waiter at a time). A close that drops the queue therefore never reads it:
/// it enqueues <see cref="DropMarker"/> and the writer discards every frame up to the marker, then sends the close
/// handshake and discards anything queued after the close frame.
/// </para>
/// </summary>
internal sealed class ServerConnection
{
    private const int StateOpen = 0;
    private const int StateClosing = 1;

    private static readonly TimeSpan CloseHandshakeTimeout = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan OverCapacityGrace = TimeSpan.FromSeconds(1);
    private static readonly StreamPipeReaderOptions ReaderOptions = new(bufferSize: 1024, minimumReadSize: 512, leaveOpen: true, useZeroByteReads: true);

    private readonly BroadcastServer _server;
    private readonly Stream _stream;
    private readonly Action _abortTransport;
    private readonly SendQueue _queue = new();
    private readonly CancellationTokenSource _abort = new();

    // A unique instance (never written to the wire): the writer drops every frame queued before it.
    private static readonly byte[] DropMarker = new byte[1];
    private int _dropping;
    private byte[]? _closeFrame;
    private string? _channel0;
    private HashSet<string>? _overflowChannels;
    private readonly Lock _channelsGate = new();
    private long _queuedBytes;
    private int _queuedCount;
    private int _state;
    private long _lastSeen;
    private int _pinged;
    private long _rateWindowEnd;
    private int _rateCount;

    public ServerConnection(BroadcastServer server, BroadcastApplication app, string? origin, Stream stream, Action abortTransport)
    {
        _server = server;
        App = app;
        Origin = origin;
        _stream = stream;
        _abortTransport = abortTransport;
        Id = GenerateId();
        _lastSeen = server.NowSeconds;
    }

    /// <summary>The socket id: two random integers from 1 to 1,000,000,000 (Reverb's <c>GeneratesIdentifiers</c>).</summary>
    public string Id { get; }

    public BroadcastApplication App { get; }

    public string? Origin { get; }

    /// <summary>The client has sent websocket ping or pong frames: ping it the same way.</summary>
    public bool UsesControlFrames { get; private set; }

    /// <summary>Set when the connection was counted in the registry (open passed its checks).</summary>
    private int _registered;

    /// <summary>Whether the server counts this connection (set once it is registered).</summary>
    public bool Registered
    {
        get => Volatile.Read(ref _registered) == 1;
        set => Volatile.Write(ref _registered, value ? 1 : 0);
    }

    /// <summary>Unregisters once: true for the one caller that did it (the read loop's end, or a server stop).</summary>
    public bool TryUnregister() => Interlocked.Exchange(ref _registered, 0) == 1;

    public bool IsOpen => Volatile.Read(ref _state) == StateOpen;

    /// <summary>Bytes waiting in the send queue (for tests and diagnostics).</summary>
    public long QueuedBytes => Interlocked.Read(ref _queuedBytes);

    private static string GenerateId()
        => $"{RandomNumberGenerator.GetInt32(1, 1_000_000_001)}.{RandomNumberGenerator.GetInt32(1, 1_000_000_001)}";

    // ---- activity (Reverb's touch / ping / isActive / isStale)

    public void Touch()
    {
        Volatile.Write(ref _lastSeen, _server.NowSeconds);
        Volatile.Write(ref _pinged, 0);
    }

    public void MarkPinged() => Volatile.Write(ref _pinged, 1);

    public bool IsActive => _server.NowSeconds < Volatile.Read(ref _lastSeen) + App.PingInterval;

    public bool IsStale => !IsActive && Volatile.Read(ref _pinged) == 1;

    /// <summary>A fixed window as Laravel's <c>RateLimiter</c>: false when this message is over the limit.</summary>
    public bool TryHitRateLimit()
    {
        var limits = App.RateLimiting;
        var now = _server.NowSeconds;
        lock (_channelsGate)
        {
            if (now >= _rateWindowEnd)
            {
                _rateCount = 0;
                _rateWindowEnd = now + Math.Max(1, limits.DecaySeconds);
            }
            if (_rateCount >= limits.MaxAttempts)
                return false;
            _rateCount++;
            return true;
        }
    }

    // ---- channels held by this connection

    public bool HasChannel(string channel)
    {
        lock (_channelsGate)
        {
            if (_channel0 is not null && string.Equals(_channel0, channel, StringComparison.Ordinal))
                return true;
            return _overflowChannels is not null && _overflowChannels.Contains(channel);
        }
    }

    /// <summary>Reverb's <c>canSubscribeTo</c>: already subscribed, or under <c>max_channels_per_connection</c>.</summary>
    public bool CanSubscribeTo(string channel)
    {
        lock (_channelsGate)
        {
            if (_channel0 is not null && string.Equals(_channel0, channel, StringComparison.Ordinal))
                return true;
            if (_overflowChannels is not null && _overflowChannels.Contains(channel))
                return true;
            var count = (_channel0 is not null ? 1 : 0) + (_overflowChannels?.Count ?? 0);
            return count < App.MaxChannelsPerConnection;
        }
    }

    /// <summary>True when the channel was new for this connection.</summary>
    public bool AddChannel(string channel)
    {
        lock (_channelsGate)
        {
            if (_channel0 is null)
            {
                if (_overflowChannels is not null && _overflowChannels.Contains(channel))
                    return false;
                _channel0 = channel;
                return true;
            }
            if (string.Equals(_channel0, channel, StringComparison.Ordinal))
                return false;
            _overflowChannels ??= new HashSet<string>(StringComparer.Ordinal);
            return _overflowChannels.Add(channel);
        }
    }

    public bool RemoveChannel(string channel)
    {
        lock (_channelsGate)
        {
            if (_channel0 is not null && string.Equals(_channel0, channel, StringComparison.Ordinal))
            {
                _channel0 = null;
                return true;
            }
            return _overflowChannels is not null && _overflowChannels.Remove(channel);
        }
    }

    public string[] ChannelsSnapshot()
    {
        lock (_channelsGate)
        {
            var count = (_channel0 is not null ? 1 : 0) + (_overflowChannels?.Count ?? 0);
            if (count == 0)
                return [];
            var result = new string[count];
            var idx = 0;
            if (_channel0 is not null)
                result[idx++] = _channel0;
            if (_overflowChannels is not null)
            {
                foreach (var ch in _overflowChannels)
                    result[idx++] = ch;
            }
            return result;
        }
    }

    // ---- sending

    /// <summary>Queues a text message.</summary>
    public bool Send(string json) => Send(WebSocketProtocol.TextFrame(json));

    /// <summary>
    /// Queues a complete frame (shared, never modified). Over the queue's bounds, the connection is closed as over
    /// capacity and false is returned.
    /// </summary>
    public bool Send(byte[] frame)
    {
        if (Volatile.Read(ref _state) != StateOpen)
            return false;
        var bytes = Interlocked.Add(ref _queuedBytes, frame.Length);
        var count = Interlocked.Increment(ref _queuedCount);
        if (bytes > App.MaxSendQueueBytes || count > App.MaxSendQueueMessages)
        {
            Interlocked.Add(ref _queuedBytes, -frame.Length);
            Interlocked.Decrement(ref _queuedCount);
            _server.Diagnostics.OverCapacity();
            Close(4100, BroadcastServer.ErrorMessage(4100, "Over capacity"), dropQueue: true, abortAfter: OverCapacityGrace);
            return false;
        }
        if (!_queue.TryWrite(frame))
        {
            Interlocked.Add(ref _queuedBytes, -frame.Length);
            Interlocked.Decrement(ref _queuedCount);
            return false;
        }
        return true;
    }

    /// <summary>
    /// Starts the close handshake: optionally an error message, then a close frame with <paramref name="code"/>. The
    /// transport is aborted if the client has not closed after the handshake timeout (or <paramref name="abortAfter"/>).
    /// With <paramref name="dropQueue"/>, the frames still queued are discarded by the writer loop instead of sent.
    /// </summary>
    public void Close(int code, string? errorJson = null, bool dropQueue = false, TimeSpan? abortAfter = null)
    {
        if (Interlocked.CompareExchange(ref _state, StateClosing, StateOpen) != StateOpen)
            return;
        if (dropQueue)
        {
            // Only the writer loop reads the queue: it discards the frames ahead of the marker and releases them.
            Volatile.Write(ref _dropping, 1);
            Enqueue(DropMarker);
        }
        if (errorJson is not null)
            Enqueue(WebSocketProtocol.TextFrame(errorJson));
        var closeFrame = WebSocketProtocol.CloseFrame(code);
        Volatile.Write(ref _closeFrame, closeFrame);
        Enqueue(closeFrame);
        _queue.TryComplete();
        try
        {
            _abort.CancelAfter(abortAfter ?? CloseHandshakeTimeout + App.SendTimeout);
        }
        catch (ObjectDisposedException)
        {
        }
    }

    // Frames of the close handshake go past the bounds, so the client can still be told why.
    private void Enqueue(byte[] frame)
    {
        Interlocked.Add(ref _queuedBytes, frame.Length);
        Interlocked.Increment(ref _queuedCount);
        if (!_queue.TryWrite(frame))
        {
            Interlocked.Add(ref _queuedBytes, -frame.Length);
            Interlocked.Decrement(ref _queuedCount);
        }
    }

    /// <summary>Drops the transport now, without a close handshake.</summary>
    public void Abort()
    {
        Interlocked.Exchange(ref _state, StateClosing);
        _queue.TryComplete();
        try
        {
            _abort.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
        try
        {
            _abortTransport();
        }
        catch
        {
            // The transport may already be gone.
        }
    }

    // ---- the connection's lifetime

    /// <summary>Runs the connection until it closes: the writer loop and the reader loop.</summary>
    public async Task RunAsync()
    {
        // Started directly, not through Task.Run: the loop only runs here until its first wait (the queue holds at most
        // connection_established, a write that completes at once), and a connection then keeps no Task.Run wrapper,
        // delegate or unwrap promise alive for its lifetime.
        var writer = WriteLoopAsync();
        try
        {
            await ReadLoopAsync().ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception error) when (error is IOException or ObjectDisposedException or InvalidOperationException)
        {
            // The client went away.
        }
        catch (Exception error)
        {
            // Anything else ends this connection only; CloseAsync below still cleans it up.
            _server.LogError($"Connection [{Id}] failed", error);
        }
        finally
        {
            _queue.TryComplete();
            try
            {
                await _server.CloseAsync(this).ConfigureAwait(false);
            }
            catch (Exception error)
            {
                _server.LogError("Closing a connection failed", error);
            }
            // Give the writer a moment to send what is queued (the close frame), then drop the transport.
            var finished = await Task.WhenAny(writer, Task.Delay(CloseHandshakeTimeout)).ConfigureAwait(false);
            if (finished != writer)
                Abort();
            try
            {
                await writer.ConfigureAwait(false);
            }
            catch
            {
            }
            _abort.Dispose();
        }
    }

    private async Task WriteLoopAsync()
    {
        // The queue's only reader: Close never reads it (see the class remarks).
        var reader = _queue;
        var closeSent = false;
        try
        {
            while (await reader.WaitToReadAsync().ConfigureAwait(false))
            {
                while (reader.TryRead(out var frame))
                {
                    if (Volatile.Read(ref _dropping) == 1)
                    {
                        // Over capacity: frames queued before the marker are dropped, not sent.
                        if (ReferenceEquals(frame, DropMarker))
                            Volatile.Write(ref _dropping, 0);
                        Release(frame);
                        continue;
                    }
                    if (closeSent || ReferenceEquals(frame, DropMarker))
                    {
                        // Nothing goes on the wire after the close frame (a send that raced the close).
                        Release(frame);
                        continue;
                    }
                    try
                    {
                        // A write to the upgraded stream usually completes at once (it is copied into the transport's
                        // pipe). Only a write that is still pending arms the send timeout, so the common case neither
                        // touches a timer nor keeps one per connection.
                        var write = _stream.WriteAsync(frame, _abort.Token);
                        if (write.IsCompleted)
                        {
                            write.GetAwaiter().GetResult();
                        }
                        else
                        {
                            ArmSendTimeout();
                            try
                            {
                                await write.ConfigureAwait(false);
                            }
                            finally
                            {
                                DisarmSendTimeout();
                            }
                        }
                    }
                    finally
                    {
                        // Out of the queue either way: a write that fails must not leave its bytes counted.
                        Release(frame);
                    }
                    if (Volatile.Read(ref _sendTimedOut) == 1)
                        throw new OperationCanceledException();
                    closeSent = ReferenceEquals(frame, Volatile.Read(ref _closeFrame));
                }
            }
            await _stream.FlushAsync(_abort.Token).ConfigureAwait(false);
        }
        catch (Exception error) when (error is OperationCanceledException or IOException or ObjectDisposedException or InvalidOperationException)
        {
            // A write that took longer than the send timeout (OnSendTimeout counted it and aborted), or a dropped socket.
            Abort();
        }
        finally
        {
            _sendTimer?.Dispose();
            // Release what is left (Abort has completed the queue, so nothing more is accepted).
            _queue.TryComplete();
            while (reader.TryRead(out var frame))
                Release(frame);
        }
    }

    // The send timeout of a pending write: one timer, created by the connection's first write that does not complete
    // at once, re-armed for each such write. It fires OnSendTimeout, which counts the timeout and aborts the
    // connection: the pending write then fails, and the writer loop ends.
    private Timer? _sendTimer;
    private int _sendTimedOut;

    private void ArmSendTimeout()
    {
        _sendTimer ??= new Timer(static state => ((ServerConnection)state!).OnSendTimeout(), this, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        _sendTimer.Change(App.SendTimeout, Timeout.InfiniteTimeSpan);
    }

    private void DisarmSendTimeout() => _sendTimer!.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);

    private void OnSendTimeout()
    {
        // A close that cancels the connection (its handshake timeout) is not a send timeout.
        if (_abort.IsCancellationRequested || Interlocked.Exchange(ref _sendTimedOut, 1) != 0)
            return;
        _server.Diagnostics.SendTimeout();
        Abort();
    }

    private void Release(byte[] frame)
    {
        Interlocked.Add(ref _queuedBytes, -frame.Length);
        Interlocked.Decrement(ref _queuedCount);
    }

    private async Task ReadLoopAsync()
    {
        // Zero-byte reads: an idle socket waits for data before a buffer is rented, so a connection holds no read buffer
        // between messages (Kestrel's upgraded stream supports them, as its own transport does).
        var reader = PipeReader.Create(_stream, ReaderOptions);
        byte[]? message = null;
        var messageLength = 0;
        var messageOpcode = WebSocketOpcode.Text;
        try
        {
            while (true)
            {
                var result = await reader.ReadAsync(_abort.Token).ConfigureAwait(false);
                var buffer = result.Buffer;
                var stop = false;
                while (WebSocketProtocol.TryReadHeader(buffer, out var header))
                {
                    if (!header.Masked || header.Rsv)
                    {
                        Close(WebSocketProtocol.CloseProtocolError);
                        stop = true;
                        break;
                    }
                    var isControl = (byte)header.Opcode >= 0x8;
                    if (isControl)
                    {
                        if (!header.Fin || header.PayloadLength > 125 || header.Opcode is not (WebSocketOpcode.Close or WebSocketOpcode.Ping or WebSocketOpcode.Pong))
                        {
                            Close(WebSocketProtocol.CloseProtocolError);
                            stop = true;
                            break;
                        }
                    }
                    else
                    {
                        var continuation = header.Opcode == WebSocketOpcode.Continuation;
                        if (header.Opcode is not (WebSocketOpcode.Continuation or WebSocketOpcode.Text or WebSocketOpcode.Binary)
                            || continuation != (message is not null))
                        {
                            Close(WebSocketProtocol.CloseProtocolError);
                            stop = true;
                            break;
                        }
                        if (messageLength + header.PayloadLength > App.MaxMessageSize)
                        {
                            Close(WebSocketProtocol.CloseMessageTooBig);
                            stop = true;
                            break;
                        }
                    }
                    var frameLength = header.HeaderLength + header.PayloadLength;
                    if (buffer.Length < frameLength)
                        break;
                    var payload = buffer.Slice(header.HeaderLength, header.PayloadLength);
                    var length = (int)header.PayloadLength;

                    if (isControl)
                    {
                        buffer = buffer.Slice(frameLength);
                        if (!CopyAndHandleControl(payload, length, header.Opcode, header.Mask))
                        {
                            stop = true;
                            break;
                        }
                        continue;
                    }

                    if (message is null)
                    {
                        message = ArrayPool<byte>.Shared.Rent(Math.Max(256, Math.Min(App.MaxMessageSize, length)));
                        messageLength = 0;
                        messageOpcode = header.Opcode;
                    }
                    if (message.Length < messageLength + length)
                    {
                        var larger = ArrayPool<byte>.Shared.Rent(Math.Min(App.MaxMessageSize, Math.Max(message.Length * 2, messageLength + length)));
                        message.AsSpan(0, messageLength).CopyTo(larger);
                        ArrayPool<byte>.Shared.Return(message);
                        message = larger;
                    }
                    var target = message.AsSpan(messageLength, length);
                    payload.CopyTo(target);
                    WebSocketProtocol.Unmask(target, header.Mask, 0);
                    messageLength += length;
                    buffer = buffer.Slice(frameLength);

                    if (header.Fin)
                    {
                        var complete = message.AsSpan(0, messageLength);
                        if (messageOpcode == WebSocketOpcode.Text && !Utf8.IsValid(complete))
                        {
                            Close(WebSocketProtocol.CloseInvalidPayload);
                            stop = true;
                            break;
                        }
                        Touch();
                        await _server.HandleMessageAsync(this, message.AsMemory(0, messageLength)).ConfigureAwait(false);
                        ArrayPool<byte>.Shared.Return(message);
                        message = null;
                        messageLength = 0;
                    }
                }
                reader.AdvanceTo(buffer.Start, buffer.End);
                if (stop || result.IsCompleted)
                    break;
            }
        }
        finally
        {
            if (message is not null)
                ArrayPool<byte>.Shared.Return(message);
            await reader.CompleteAsync().ConfigureAwait(false);
        }
    }

    private bool CopyAndHandleControl(in ReadOnlySequence<byte> payload, int length, WebSocketOpcode opcode, uint mask)
    {
        Span<byte> controlPayload = stackalloc byte[length];
        payload.CopyTo(controlPayload);
        WebSocketProtocol.Unmask(controlPayload, mask, 0);
        return HandleControl(opcode, controlPayload);
    }

    /// <summary>Handles a control frame. False when the connection should stop reading.</summary>
    private bool HandleControl(WebSocketOpcode opcode, ReadOnlySpan<byte> payload)
    {
        UsesControlFrames = true;
        switch (opcode)
        {
            case WebSocketOpcode.Ping:
                Touch();
                Send(WebSocketProtocol.BuildFrame(WebSocketOpcode.Pong, payload));
                return true;
            case WebSocketOpcode.Pong:
                Touch();
                return true;
            default:
            {
                // Close: answer with the client's code (unless we started the close), then stop reading.
                var code = WebSocketProtocol.ReadCloseCode(payload);
                if (payload.Length == 1 || (payload.Length >= 2 && !WebSocketProtocol.IsValidCloseCode(code)) || (payload.Length > 2 && !Utf8.IsValid(payload[2..])))
                    Close(WebSocketProtocol.CloseProtocolError);
                else
                    Close(payload.Length >= 2 ? code : WebSocketProtocol.CloseNormal);
                return false;
            }
        }
    }

    /// <summary>Sends a websocket ping frame (Reverb's <c>control()</c>).</summary>
    public void SendPingFrame() => Send(WebSocketProtocol.BuildFrame(WebSocketOpcode.Ping, []));
}
