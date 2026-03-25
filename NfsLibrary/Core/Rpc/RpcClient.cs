using System.Collections.Concurrent;
using NfsLibrary.Core.Xdr;

namespace NfsLibrary.Core.Rpc;

/// <summary>
/// ONC RPC client. Manages a single TCP connection to one RPC server,
/// serializes calls, matches replies by XID, and supports concurrent callers.
///
/// Thread-safety: multiple threads may call <see cref="CallAsync"/> simultaneously.
/// Each call is assigned a unique XID and its reply is routed back via a
/// <see cref="TaskCompletionSource{T}"/> stored in <see cref="_pending"/>.
/// A dedicated receive loop runs on a background task.
/// </summary>
public sealed class RpcClient : IAsyncDisposable
{
    private readonly TcpRpcTransport _transport;
    private readonly OpaqueAuth _credentials;

    // Maps outstanding call XIDs → completion sources for their replies.
    // ConcurrentDictionary is safe for the writer (caller thread) and
    // the single reader (receive loop).
    private readonly ConcurrentDictionary<uint, TaskCompletionSource<byte[]>> _pending = new();

    // Monotonically increasing XID counter.  Interlocked ensures atomicity across threads.
    private uint _nextXid = (uint)Random.Shared.Next();

    // Background receive loop task
    private readonly Task _receiveLoop;
    private readonly CancellationTokenSource _cts = new();

    private RpcClient(TcpRpcTransport transport, OpaqueAuth credentials)
    {
        _transport   = transport;
        _credentials = credentials;
        _receiveLoop = Task.Run(ReceiveLoopAsync);
    }

    // ── Factory ───────────────────────────────────────────────────────────────

    /// <summary>
    /// Connects to an ONC RPC server at <paramref name="host"/>:<paramref name="port"/>
    /// and starts the background reply-receive loop.
    /// </summary>
    public static async Task<RpcClient> ConnectAsync(
        string host,
        int port,
        OpaqueAuth? credentials = null,
        CancellationToken ct = default)
    {
        var transport = await TcpRpcTransport.ConnectAsync(host, port, ct).ConfigureAwait(false);
        return new RpcClient(transport, credentials ?? OpaqueAuth.None);
    }

    // ── Public API ─────────────────────────────────────────────────────────────

    /// <summary>
    /// Executes a remote procedure call and returns an XdrReader positioned at
    /// the start of the procedure's result payload.
    ///
    /// <paramref name="writeArgs"/> is an action that encodes the procedure arguments
    /// into the provided XdrWriter. For zero-argument calls (e.g. NULL procedures),
    /// pass <c>_ => {}</c>.
    /// </summary>
    public async Task<XdrReader> CallAsync(
        uint program,
        uint version,
        uint procedure,
        Action<XdrWriter> writeArgs,
        CancellationToken ct = default)
    {
        var xid = GetNextXid();

        // Register a completion source BEFORE sending to avoid a race where
        // the reply arrives before we've registered the handler.
        var tcs = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[xid] = tcs;

        try
        {
            var message = RpcMessage.EncodeCall(xid, program, version, procedure, _credentials, writeArgs);
            await _transport.SendAsync(message, ct).ConfigureAwait(false);

            // Wait for the receive loop to deliver the reply
            var replyBytes = await tcs.Task.WaitAsync(ct).ConfigureAwait(false);

            // Parse the reply envelope and return the payload reader
            var r = new XdrReader(replyBytes);
            r.ReadUInt32(); // skip XID — we already matched it
            r.ReadUInt32(); // skip message type (Reply = 1)
            return RpcMessage.DecodeReply(r);
        }
        catch
        {
            _pending.TryRemove(xid, out _);
            throw;
        }
    }

    // ── Receive Loop ──────────────────────────────────────────────────────────

    /// <summary>
    /// Background loop that continuously reads incoming RPC messages from the
    /// transport and routes them to the matching pending call by XID.
    /// If the XID is unknown (e.g. server-sent spurious reply), the message is discarded.
    /// </summary>
    private async Task ReceiveLoopAsync()
    {
        var ct = _cts.Token;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var raw = await _transport.ReceiveAsync(ct).ConfigureAwait(false);

                if (raw.Length < 8)
                    continue; // too short to contain a valid reply envelope

                // Peek at the XID (first 4 bytes) without fully parsing
                var xid = System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(raw.AsSpan(0, 4));

                if (_pending.TryRemove(xid, out var tcs))
                    tcs.TrySetResult(raw);
                // else: spurious/unsolicited message — discard silently
            }
        }
        catch (OperationCanceledException) { /* normal shutdown */ }
        catch (Exception ex)
        {
            // Fail all outstanding calls so their awaiters don't hang indefinitely
            foreach (var (_, tcs) in _pending)
                tcs.TrySetException(ex);
            _pending.Clear();
        }
    }

    // ── Helpers ───────────────────────────────────────────────────────────────

    private uint GetNextXid() => System.Threading.Interlocked.Increment(ref _nextXid);

    // ── Disposal ──────────────────────────────────────────────────────────────

    public async ValueTask DisposeAsync()
    {
        await _cts.CancelAsync().ConfigureAwait(false);
        try { await _receiveLoop.ConfigureAwait(false); }
        catch (OperationCanceledException) { /* expected — receive loop exits on cancellation */ }
        await _transport.DisposeAsync().ConfigureAwait(false);
        _cts.Dispose();
    }
}
