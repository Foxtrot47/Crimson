using System;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Net.Security;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Authentication;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using static Crimson.Providers.Ubisoft.Protocol.UbisoftWire;

namespace Crimson.Providers.Ubisoft.Protocol;

public enum UbisoftDemuxFailure { Expired, Banned, Rejected, Closed, Timeout }

public sealed class UbisoftDemuxException(UbisoftDemuxFailure reason, string message, Exception? inner = null,
    bool authenticationFailed = false)
    : Exception(message, inner)
{
    public UbisoftDemuxFailure Reason { get; } = reason;
    public bool AuthenticationFailed { get; } = authenticationFailed || reason is UbisoftDemuxFailure.Expired or UbisoftDemuxFailure.Banned;
    /// <summary>Ubisoft did not answer; every other failure is a refusal.</summary>
    public bool IsConnectionLost => !AuthenticationFailed && Reason is UbisoftDemuxFailure.Closed or UbisoftDemuxFailure.Timeout;
}

/// <summary>
/// One authenticated Demux ("Janus") socket. A single reader loop correlates top-level responses by
/// request id and routes <c>Push.data</c> to the service channel that owns its connection id. Writes are
/// serialised; reads are never cancelled mid-frame (a cancelled TLS read desynchronises the stream).
/// </summary>
internal sealed class UbisoftDemuxConnection : IAsyncDisposable
{
    internal const uint ClientVersion = 13389;
    internal const string Host = "dmx.upc.ubisoft.com";
    internal const string ClientId = "uplay_pc";
    internal static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(20);

    private readonly Stream _stream;
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly object _stateLock = new();
    private readonly CancellationTokenSource _lifetime = new();
    private readonly ConcurrentDictionary<uint, TaskCompletionSource<IReadOnlyList<Field>>> _pending = new();
    private readonly ConcurrentDictionary<uint, (string ServiceName, TaskCompletionSource<UbisoftDemuxChannel> Waiter)> _pendingOpens = new();
    private readonly ConcurrentDictionary<uint, UbisoftDemuxChannel> _channels = new();
    private Task _reader = Task.CompletedTask;
    private Task _inflightWrite = Task.CompletedTask;
    private int _nextRequestId; // 0 is the authentication request; Interlocked.Increment yields 1, 2, ...
    private int _disposed;
    private UbisoftDemuxException? _failure;

    internal event Action<uint>? ProductStarted;
    internal event Action<uint>? ProductEnded;

    private UbisoftDemuxConnection(Stream stream) => _stream = stream;

    internal static async Task<UbisoftDemuxConnection> ConnectAsync(string loginTicket, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrEmpty(loginTicket);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(ConnectTimeout);
        var tcp = new TcpClient();
        SslStream? tls = null;
        try
        {
            await tcp.ConnectAsync(Host, 443, deadline.Token);
            tls = new SslStream(new NetworkStream(tcp.Client, ownsSocket: true), leaveInnerStreamOpen: false);
            // The Demux service drops TLS 1.3 handshakes; it speaks TLS 1.2 only.
            await tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
            {
                TargetHost = Host,
                EnabledSslProtocols = SslProtocols.Tls12
            }, deadline.Token);
        }
        catch (Exception e)
        {
            if (tls is not null) await tls.DisposeAsync();
            tcp.Dispose();
            if (ct.IsCancellationRequested) throw;
            if (e is OperationCanceledException)
                throw new UbisoftDemuxException(UbisoftDemuxFailure.Timeout, "Timed out connecting to the Ubisoft Demux service.", e);
            if (e is IOException or SocketException or AuthenticationException)
                throw new UbisoftDemuxException(UbisoftDemuxFailure.Closed, $"Could not connect to the Ubisoft Demux service: {e.Message}", e);
            throw;
        }
        return await ConnectAsync(tls, loginTicket, ct);
    }

    /// <summary>Authenticates over an already-open transport. The connection owns <paramref name="transport"/>.</summary>
    internal static async Task<UbisoftDemuxConnection> ConnectAsync(Stream transport, string loginTicket, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrEmpty(loginTicket);
        var connection = new UbisoftDemuxConnection(transport);
        try
        {
            connection._reader = Task.Run(connection.ReadLoopAsync, CancellationToken.None);
            await connection.WriteAsync(ClientVersionPush(), ct);
            var response = await connection.RequestAsync(0, AuthenticateRequest(loginTicket), ct, DefaultTimeout);
            var auth = Read(response.Data(2));
            if (auth.Number(1) != 1)
            {
                var reason = auth.Number(3) == 1 ? UbisoftDemuxFailure.Banned
                    : auth.Number(2) == 1 ? UbisoftDemuxFailure.Expired : UbisoftDemuxFailure.Rejected;
                throw new UbisoftDemuxException(reason, $"Ubisoft Demux authentication failed ({reason}).", authenticationFailed: true);
            }
            return connection;
        }
        catch
        {
            await connection.DisposeAsync();
            throw;
        }
    }

    internal static byte[] ClientVersionPush() => Bytes(2, Bytes(4, Integer(1, ClientVersion)));

    // Byte-exact with the live-verified PoC: send_keep_alive is sent as an embedded {1:0}.
    internal static byte[] AuthenticateRequest(string loginTicket) => Bytes(1, Message(Integer(1, 0), Bytes(2, Message(
        Bytes(1, Bytes(3, Encoding.UTF8.GetBytes(loginTicket))), Text(2, ClientId), Bytes(4, Integer(1, 0))))));

    internal async Task<UbisoftDemuxChannel> OpenAsync(string serviceName, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrEmpty(serviceName);
        var id = (uint)Interlocked.Increment(ref _nextRequestId);
        var waiter = new TaskCompletionSource<UbisoftDemuxChannel>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!_pendingOpens.TryAdd(id, (serviceName, waiter))) throw new InvalidOperationException("Duplicate Demux request id.");
        try
        {
            ThrowIfFailed();
            await WriteAsync(Bytes(1, Message(Integer(1, id), Bytes(3, Text(2, serviceName)))), ct);
            return await AwaitAsync(waiter.Task, DefaultTimeout, ct, $"open '{serviceName}'");
        }
        finally { _pendingOpens.TryRemove(id, out _); }
    }

    private async Task<IReadOnlyList<Field>> RequestAsync(uint id, byte[] upstream, CancellationToken ct, TimeSpan timeout)
    {
        var pending = new TaskCompletionSource<IReadOnlyList<Field>>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!_pending.TryAdd(id, pending)) throw new InvalidOperationException("Duplicate Demux request id.");
        try
        {
            ThrowIfFailed();
            await WriteAsync(upstream, ct);
            return await AwaitAsync(pending.Task, timeout, ct, "Demux request");
        }
        finally { _pending.TryRemove(id, out _); }
    }

    internal static async Task<T> AwaitAsync<T>(Task<T> task, TimeSpan timeout, CancellationToken ct, string what)
    {
        try { return await task.WaitAsync(timeout, ct); }
        catch (TimeoutException e)
        {
            throw new UbisoftDemuxException(UbisoftDemuxFailure.Timeout, $"Ubisoft {what} timed out after {timeout.TotalSeconds:0} s.", e);
        }
    }

    internal async Task WriteAsync(byte[] upstream, CancellationToken ct)
    {
        ThrowIfFailed();
        var frame = Frame(upstream);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(DefaultTimeout);
        try
        {
            await _writeLock.WaitAsync(deadline.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            var timeout = WriteTimeout();
            Fail(timeout);
            throw timeout;
        }
        try
        {
            ThrowIfFailed();
            // The write itself is not cancelled: an interrupted TLS record would poison the stream.
            var write = WriteFrameAsync(frame);
            Volatile.Write(ref _inflightWrite, write);
            try { await write.WaitAsync(deadline.Token); }
            catch (OperationCanceledException)
            {
                _ = write.ContinueWith(static t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
                var failure = ct.IsCancellationRequested
                    ? new UbisoftDemuxException(UbisoftDemuxFailure.Closed, "Ubisoft Demux write was abandoned.")
                    : WriteTimeout();
                Fail(failure);
                if (!ct.IsCancellationRequested) throw failure;
                throw;
            }
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException or NotSupportedException)
        {
            var failure = new UbisoftDemuxException(UbisoftDemuxFailure.Closed, "Ubisoft Demux connection closed.", e);
            Fail(failure);
            throw failure;
        }
        finally { _writeLock.Release(); }
    }

    private static UbisoftDemuxException WriteTimeout() => new(
        UbisoftDemuxFailure.Timeout, $"Ubisoft Demux write timed out after {DefaultTimeout.TotalSeconds:0} s.");

    private async Task WriteFrameAsync(byte[] frame)
    {
        await _stream.WriteAsync(frame, CancellationToken.None);
        await _stream.FlushAsync(CancellationToken.None);
    }

    private async Task ReadLoopAsync()
    {
        try
        {
            while (!_lifetime.IsCancellationRequested)
                Dispatch(await ReadFrame(_stream, _lifetime.Token));
            Fail(new UbisoftDemuxException(UbisoftDemuxFailure.Closed, "Ubisoft Demux connection closed."));
        }
        catch (UbisoftDemuxException e) { Fail(e); }
        catch (Exception e)
        {
            Fail(new UbisoftDemuxException(UbisoftDemuxFailure.Closed, "Ubisoft Demux connection closed.", e));
        }
    }

    private void Dispatch(byte[] frame)
    {
        var downstream = Read(frame);
        if (downstream.Has(1)) DispatchResponse(Read(downstream.Data(1)));
        if (downstream.Has(2)) DispatchPush(Read(downstream.Data(2)));
    }

    private void DispatchResponse(IReadOnlyList<Field> response)
    {
        var rawId = response.Number(1); // absent request_id == 0
        if (rawId > uint.MaxValue) return;
        var id = (uint)rawId;
        if (_pendingOpens.TryRemove(id, out var opening))
        {
            var opened = Read(response.Data(3));
            var connectionId = opened.Number(1);
            if (opened.Number(2) != 1 || connectionId is 0 or > uint.MaxValue)
            {
                opening.Waiter.TrySetException(new UbisoftDemuxException(
                    UbisoftDemuxFailure.Rejected, $"Ubisoft refused to open '{opening.ServiceName}'."));
                return;
            }
            var channel = new UbisoftDemuxChannel(this, (uint)connectionId, opening.ServiceName);
            lock (_stateLock)
            {
                if (_failure is { } failure)
                {
                    channel.Close(failure);
                    opening.Waiter.TrySetException(failure);
                    return;
                }
                _channels[channel.ConnectionId] = channel;
            }
            opening.Waiter.TrySetResult(channel);
            return;
        }
        if (_pending.TryGetValue(id, out var waiter)) waiter.TrySetResult(response);
    }

    private void DispatchPush(IReadOnlyList<Field> push)
    {
        if (push.Has(1)) DeliverChannelData(Read(push.Data(1)));
        if (push.Has(2)) CloseChannel(Read(push.Data(2)));
        // keep_alive (3) needs no answer.
        if (push.Has(5))
            throw new UbisoftDemuxException(UbisoftDemuxFailure.Rejected, "Ubisoft reports this client version as outdated.");
        if (push.Has(6)) Raise(ProductStarted, Read(push.Data(6)).Number(1));
        if (push.Has(7)) Raise(ProductEnded, Read(push.Data(7)).Number(1));
    }

    private void DeliverChannelData(IReadOnlyList<Field> data)
    {
        var rawId = data.Number(1);
        if (rawId > uint.MaxValue) return;
        var chunk = data.Data(2);
        if (_channels.TryGetValue((uint)rawId, out var channel) && chunk.Length > 0)
            channel.ReceiveChunk(chunk);
    }

    private void CloseChannel(IReadOnlyList<Field> closed)
    {
        var rawId = closed.Number(1);
        if (rawId > uint.MaxValue) return;
        if (!_channels.TryRemove((uint)rawId, out var channel)) return;
        var reason = closed.Number(2) == 3 ? UbisoftDemuxFailure.Banned : UbisoftDemuxFailure.Closed;
        channel.Close(new UbisoftDemuxException(reason, $"Ubisoft closed the '{channel.ServiceName}' connection."));
    }

    private static void Raise(Action<uint>? handler, ulong productId)
    {
        if (productId > uint.MaxValue) return;
        try { handler?.Invoke((uint)productId); }
        catch { /* subscriber faults must not kill the reader loop */ }
    }

    private void ThrowIfFailed()
    {
        if (Volatile.Read(ref _failure) is { } failure)
            throw new UbisoftDemuxException(failure.Reason, failure.Message, failure);
    }

    private void Fail(UbisoftDemuxException failure)
    {
        List<UbisoftDemuxChannel> channels;
        lock (_stateLock)
        {
            _failure ??= failure;
            failure = _failure;
            channels = [.. _channels.Values];
            _channels.Clear();
        }
        foreach (var waiter in _pending.Values) waiter.TrySetException(failure);
        foreach (var opening in _pendingOpens.Values) opening.Waiter.TrySetException(failure);
        foreach (var channel in channels) channel.Close(failure);
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        Fail(new UbisoftDemuxException(UbisoftDemuxFailure.Closed, "Ubisoft Demux connection was disposed."));
        _lifetime.Cancel();
        await _stream.DisposeAsync();
        try { await _reader; } catch { /* already surfaced through Fail */ }
        try { await Volatile.Read(ref _inflightWrite); } catch { /* already surfaced or closed */ }
        _lifetime.Dispose();
    }
}

/// <summary>A service connection on a Demux socket. Service request ids start at 1 (proto3 omits 0).</summary>
internal sealed class UbisoftDemuxChannel
{
    private readonly UbisoftDemuxConnection _connection;
    private readonly ConcurrentDictionary<uint, TaskCompletionSource<IReadOnlyList<Field>>> _pending = new();
    private readonly List<byte> _receiveBuffer = [];
    private int _nextRequestId;
    private UbisoftDemuxException? _closed;

    internal UbisoftDemuxChannel(UbisoftDemuxConnection connection, uint connectionId, string serviceName)
    {
        _connection = connection;
        ConnectionId = connectionId;
        ServiceName = serviceName;
    }

    internal uint ConnectionId { get; }
    internal string ServiceName { get; }

    internal async Task<IReadOnlyList<Field>> CallAsync(byte[] requestFields, CancellationToken ct, TimeSpan? timeout = null)
    {
        var id = (uint)Interlocked.Increment(ref _nextRequestId);
        var pending = new TaskCompletionSource<IReadOnlyList<Field>>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[id] = pending;
        if (Volatile.Read(ref _closed) is { } closed)
        {
            _pending.TryRemove(id, out _);
            throw new UbisoftDemuxException(closed.Reason, closed.Message, closed);
        }
        try
        {
            var service = Frame(Bytes(1, Message(Integer(1, id), requestFields)));
            await _connection.WriteAsync(Bytes(2, Bytes(1, Message(Integer(1, ConnectionId), Bytes(2, service)))), ct);
            return await UbisoftDemuxConnection.AwaitAsync(pending.Task, timeout ?? UbisoftDemuxConnection.DefaultTimeout, ct,
                $"'{ServiceName}' request");
        }
        finally { _pending.TryRemove(id, out _); }
    }

    /// <summary>Reassembles fragmented or coalesced <c>Push.data</c> chunks into complete service frames.</summary>
    internal void ReceiveChunk(byte[] chunk)
    {
        if (_receiveBuffer.Count + chunk.Length > (MaximumFrameSize + 4) * 2)
            throw new InvalidDataException("Ubisoft channel buffer exceeded maximum frame size.");
        _receiveBuffer.AddRange(chunk);

        var consumed = 0;
        while (_receiveBuffer.Count - consumed >= 4)
        {
            var span = CollectionsMarshal.AsSpan(_receiveBuffer)[consumed..];
            var size = BinaryPrimitives.ReadInt32BigEndian(span);
            if (size is <= 0 or > MaximumFrameSize)
                throw new InvalidDataException("Invalid nested frame size.");
            if (span.Length - 4 < size) break;

            var payload = span.Slice(4, size).ToArray();
            consumed += 4 + size;
            Deliver(payload);
        }

        if (consumed > 0) _receiveBuffer.RemoveRange(0, consumed);
        if (_receiveBuffer.Count > MaximumFrameSize + 4)
            throw new InvalidDataException("Ubisoft channel buffer exceeded maximum frame size.");
    }

    /// <summary>Handles one service Downstream (<c>{1: Rsp}</c> or <c>{2: Push}</c>). Service pushes are ignored.</summary>
    internal void Deliver(byte[] serviceDownstream)
    {
        var downstream = Read(serviceDownstream);
        if (!downstream.Has(1)) return;
        var response = Read(downstream.Data(1));
        var rawId = response.Number(1);
        if (rawId <= uint.MaxValue && _pending.TryGetValue((uint)rawId, out var waiter)) waiter.TrySetResult(response);
    }

    internal void Close(UbisoftDemuxException reason)
    {
        Interlocked.CompareExchange(ref _closed, reason, null);
        foreach (var waiter in _pending.Values) waiter.TrySetException(reason);
    }
}
