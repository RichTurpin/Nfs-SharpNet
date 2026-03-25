using System.Net;
using System.Net.Sockets;
using NfsLibrary.Core.Xdr;

namespace NfsLibrary.Core.Rpc;

/// <summary>
/// Context passed to every RPC procedure handler, carrying the decoded
/// call header (program, version, procedure, credentials) and the
/// XDR reader positioned at the start of the procedure arguments.
/// </summary>
public sealed record RpcCallContext(
    uint             Xid,
    RpcCallBody      Call,
    XdrReader        ArgsReader,
    IPEndPoint       ClientEndPoint);

/// <summary>
/// Delegate signature for RPC procedure handlers.
/// Implementations should decode arguments from <see cref="RpcCallContext.ArgsReader"/>,
/// execute the procedure, then encode the result into <paramref name="resultWriter"/>.
/// Throw <see cref="RpcException"/> to send a GARBAGE_ARGS reply.
/// </summary>
public delegate Task RpcProcedureHandler(RpcCallContext ctx, XdrWriter resultWriter);

/// <summary>
/// ONC RPC server over TCP. Listens for client connections, reads call messages,
/// dispatches to registered procedure handlers, and sends replies.
///
/// Usage:
/// <code>
///   var server = new RpcServer(IPAddress.Any, 2049);
///   server.RegisterProgram(100003, 3, handlers);
///   await server.StartAsync(cts.Token);
/// </code>
/// </summary>
public sealed class RpcServer : IAsyncDisposable
{
    private readonly IPAddress _bindAddress;
    private readonly int       _port;
    private readonly int       _maxConnections;
    private readonly ILogger<RpcServer> _logger;

    // Key: (program, version) → array of procedure handlers indexed by procedure number
    private readonly Dictionary<(uint Program, uint Version), Dictionary<uint, RpcProcedureHandler>>
        _programs = [];

    private TcpListener? _listener;
    private CancellationTokenSource? _cts;
    private Task? _acceptLoop;

    // Semaphore that gates how many connections are active simultaneously.
    // Null means unlimited (maxConnections == 0).
    private SemaphoreSlim? _connectionSlots;

    public RpcServer(IPAddress bindAddress, int port, int maxConnections = 256,
        ILogger<RpcServer>? logger = null)
    {
        _bindAddress    = bindAddress;
        _port           = port;
        _maxConnections = maxConnections;
        _logger         = logger ?? NullLogger<RpcServer>.Instance;
    }

    public RpcServer(int port, int maxConnections = 256, ILogger<RpcServer>? logger = null)
        : this(IPAddress.Any, port, maxConnections, logger) { }

    // ── Registration ──────────────────────────────────────────────────────────

    /// <summary>
    /// Registers all procedure handlers for one (program, version) pair.
    /// <paramref name="procedures"/> maps procedure number → handler delegate.
    /// Call this before <see cref="StartAsync"/>.
    /// </summary>
    public void RegisterProgram(
        uint program,
        uint version,
        IReadOnlyDictionary<uint, RpcProcedureHandler> procedures)
    {
        _programs[(program, version)] = new Dictionary<uint, RpcProcedureHandler>(procedures);
    }

    // ── Lifecycle ─────────────────────────────────────────────────────────────

    /// <summary>Starts listening for connections. Returns immediately; runs in the background.</summary>
    public Task StartAsync(CancellationToken ct = default)
    {
        _connectionSlots = _maxConnections > 0
            ? new SemaphoreSlim(_maxConnections, _maxConnections)
            : null;

        _cts      = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _listener = new TcpListener(_bindAddress, _port);
        _listener.Start();
        _acceptLoop = Task.Run(() => AcceptLoopAsync(_cts.Token), _cts.Token);

        _logger.LogInformation("RPC server listening on {Address}:{Port} (max connections: {Max})",
            _bindAddress, _port,
            _maxConnections == 0 ? "unlimited" : _maxConnections.ToString());

        return Task.CompletedTask;
    }

    /// <summary>Stops the server and waits for all active connections to drain.</summary>
    public async Task StopAsync()
    {
        if (_cts is null) return;
        _logger.LogInformation("RPC server on port {Port} stopping", _port);
        await _cts.CancelAsync().ConfigureAwait(false);
        _listener?.Stop();
        if (_acceptLoop is not null)
            try { await _acceptLoop.ConfigureAwait(false); } catch { /* cancelled */ }
        _connectionSlots?.Dispose();
    }

    // ── Accept Loop ───────────────────────────────────────────────────────────

    private async Task AcceptLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                // If we're at the connection limit, wait until a slot opens before
                // accepting the next connection. The client sees a TCP accept delay
                // rather than a refused connection.
                if (_connectionSlots is not null)
                {
                    var available = _connectionSlots.CurrentCount;
                    if (available == 0)
                        _logger.LogWarning(
                            "RPC server on port {Port} at connection limit ({Max}); " +
                            "next accept will block until a slot is released",
                            _port, _maxConnections);

                    await _connectionSlots.WaitAsync(ct).ConfigureAwait(false);
                }

                var tcp = await _listener!.AcceptTcpClientAsync(ct).ConfigureAwait(false);
                tcp.NoDelay = true;

                var endpoint = (IPEndPoint)tcp.Client.RemoteEndPoint!;
                _logger.LogDebug("Client connected from {Endpoint}", endpoint);

                _ = Task.Run(() => HandleClientAsync(tcp, endpoint, ct), ct);
            }
            catch (OperationCanceledException) { break; }
            catch (Exception ex)
            {
                // Release the slot if AcceptTcpClientAsync threw before we got a client
                _connectionSlots?.Release();
                _logger.LogWarning(ex, "Error in accept loop on port {Port}", _port);
            }
        }
    }

    // ── Per-Client Loop ───────────────────────────────────────────────────────

    private async Task HandleClientAsync(TcpClient tcp, IPEndPoint endpoint, CancellationToken ct)
    {
        try
        {
            await using var conn = new TcpClientConnection(tcp);
            while (!ct.IsCancellationRequested)
            {
                byte[] raw;
                try
                {
                    raw = await conn.ReceiveAsync(ct).ConfigureAwait(false);
                }
                catch (InvalidDataException ex)
                {
                    // Oversized message — security guard triggered (Issue 2)
                    _logger.LogWarning(
                        "Rejected oversized RPC frame from {Endpoint}: {Message}",
                        endpoint, ex.Message);
                    break;
                }
                catch (EndOfStreamException)
                {
                    _logger.LogDebug("Client {Endpoint} disconnected", endpoint);
                    break;
                }
                catch (OperationCanceledException) { break; }

                _ = Task.Run(() => DispatchCallAsync(raw, conn, endpoint, ct), ct);
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Connection from {Endpoint} closed unexpectedly", endpoint);
        }
        finally
        {
            // Return this connection's slot so the accept loop can take the next client.
            _connectionSlots?.Release();
        }
    }

    // ── Dispatch ──────────────────────────────────────────────────────────────

    private async Task DispatchCallAsync(
        byte[] raw,
        TcpClientConnection conn,
        IPEndPoint endpoint,
        CancellationToken ct)
    {
        uint xid = 0;
        try
        {
            var (msgXid, msgType, call, argsReader) = RpcMessage.DecodeHeader(raw);
            xid = msgXid;

            if (msgType != RpcMessageType.Call || call is null)
                return; // ignore non-call messages

            // Check RPC version — must be exactly 2
            if (call.RpcVersion != 2)
            {
                _logger.LogWarning(
                    "Client {Endpoint} sent unsupported RPC version {Version}; sending GarbageArgs",
                    endpoint, call.RpcVersion);
                var reply = RpcMessage.EncodeErrorReply(xid, RpcAcceptStatus.GarbageArgs);
                await conn.SendAsync(reply, ct).ConfigureAwait(false);
                return;
            }

            // Look up the program/version
            if (!_programs.TryGetValue((call.Program, call.Version), out var procedures))
            {
                _logger.LogDebug(
                    "Client {Endpoint} called unknown program {Program} version {Version}",
                    endpoint, call.Program, call.Version);
                var reply = RpcMessage.EncodeErrorReply(xid, RpcAcceptStatus.ProgramUnavailable);
                await conn.SendAsync(reply, ct).ConfigureAwait(false);
                return;
            }

            // Look up the procedure
            if (!procedures.TryGetValue(call.Procedure, out var handler))
            {
                _logger.LogDebug(
                    "Client {Endpoint} called unknown procedure {Procedure} " +
                    "in program {Program} version {Version}",
                    endpoint, call.Procedure, call.Program, call.Version);
                var reply = RpcMessage.EncodeErrorReply(xid, RpcAcceptStatus.ProcedureUnavailable);
                await conn.SendAsync(reply, ct).ConfigureAwait(false);
                return;
            }

            // Execute the procedure
            var ctx = new RpcCallContext(xid, call, argsReader, endpoint);
            var resultWriter = new XdrWriter();
            await handler(ctx, resultWriter).ConfigureAwait(false);

            var successReply = RpcMessage.EncodeSuccessReply(xid, w =>
            {
                var resultMemory = resultWriter.GetMemory();
                if (resultMemory.Length > 0)
                    w.WriteRawBytes(resultMemory.Span);
            });

            await conn.SendAsync(successReply, ct).ConfigureAwait(false);
        }
        catch (XdrException ex)
        {
            _logger.LogWarning(
                "XDR decode error from {Endpoint} (xid={Xid}): {Message}",
                endpoint, xid, ex.Message);
            if (xid != 0)
            {
                var reply = RpcMessage.EncodeErrorReply(xid, RpcAcceptStatus.GarbageArgs);
                try { await conn.SendAsync(reply, ct).ConfigureAwait(false); } catch { }
            }
        }
        catch (Exception ex) when (xid != 0)
        {
            _logger.LogError(ex,
                "Unhandled exception dispatching RPC call from {Endpoint} (xid={Xid})",
                endpoint, xid);
            var reply = RpcMessage.EncodeErrorReply(xid, RpcAcceptStatus.SystemError);
            try { await conn.SendAsync(reply, ct).ConfigureAwait(false); } catch { }
        }
    }

    // ── Disposal ──────────────────────────────────────────────────────────────

    public async ValueTask DisposeAsync()
    {
        await StopAsync().ConfigureAwait(false);
        _cts?.Dispose();
    }
}

/// <summary>
/// Thin wrapper around TcpClient that provides ONC TCP record-marking
/// send/receive for the server side.
/// </summary>
internal sealed class TcpClientConnection(TcpClient tcp) : IAsyncDisposable
{
    private readonly NetworkStream _stream    = tcp.GetStream();
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly byte[]        _markBuf   = new byte[4];

    public async Task SendAsync(byte[] message, CancellationToken ct)
    {
        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(
                _markBuf, (uint)message.Length | 0x8000_0000u);
            await _stream.WriteAsync(_markBuf, ct).ConfigureAwait(false);
            await _stream.WriteAsync(message,  ct).ConfigureAwait(false);
        }
        finally { _writeLock.Release(); }
    }

    public async Task<byte[]> ReceiveAsync(CancellationToken ct)
    {
        using var ms = new MemoryStream();
        bool last;
        do
        {
            await ReadExactlyAsync(_markBuf, ct).ConfigureAwait(false);
            var mark = System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(_markBuf);
            last = (mark & 0x8000_0000u) != 0;
            var len = (int)(mark & 0x7FFF_FFFFu);
            if (len == 0) continue;

            // Guard against oversized messages (DoS / OOM — Issue 2)
            if (ms.Length + len > TcpRpcTransport.MaxMessageSize)
                throw new InvalidDataException(
                    $"RPC message size {ms.Length + len} exceeds maximum of " +
                    $"{TcpRpcTransport.MaxMessageSize} bytes.");

            var frag = new byte[len];
            await ReadExactlyAsync(frag, ct).ConfigureAwait(false);
            await ms.WriteAsync(frag, ct).ConfigureAwait(false);
        } while (!last);
        return ms.ToArray();
    }

    private async Task ReadExactlyAsync(byte[] buffer, CancellationToken ct)
    {
        int off = 0;
        while (off < buffer.Length)
        {
            var n = await _stream.ReadAsync(buffer.AsMemory(off), ct).ConfigureAwait(false);
            if (n == 0) throw new EndOfStreamException();
            off += n;
        }
    }

    public async ValueTask DisposeAsync()
    {
        _writeLock.Dispose();
        await _stream.DisposeAsync().ConfigureAwait(false);
        tcp.Dispose();
    }
}
