using System.Buffers.Binary;
using System.Net.Sockets;

namespace NfsLibrary.Core.Rpc;

/// <summary>
/// ONC RPC transport layer for TCP connections.
///
/// TCP is a stream protocol, so ONC RPC uses "record marking" (RFC 5531 §11)
/// to delineate message boundaries. Each message is preceded by one or more
/// 4-byte "record mark" headers. The high bit of each mark indicates whether
/// it is the LAST fragment in the record. The remaining 31 bits give the
/// fragment byte length.
///
///   [31-bit length | last-fragment bit][... fragment bytes ...]
///
/// Most implementations send the entire message as one fragment, which this
/// code does: last-fragment bit is always set.
/// </summary>
public sealed class TcpRpcTransport : IAsyncDisposable
{
    private readonly TcpClient _tcp;
    private readonly NetworkStream _stream;

    // Single-write lock: prevents interleaved frames if multiple callers share one transport.
    private readonly SemaphoreSlim _writeLock = new(1, 1);

    // Reusable 4-byte buffer for record mark header reads.
    private readonly byte[] _markBuffer = new byte[4];

    private TcpRpcTransport(TcpClient tcp)
    {
        _tcp    = tcp;
        _stream = tcp.GetStream();
    }

    // ── Factory ───────────────────────────────────────────────────────────────

    /// <summary>Opens a TCP connection to the given host and port.</summary>
    public static async Task<TcpRpcTransport> ConnectAsync(
        string host,
        int port,
        CancellationToken ct = default)
    {
        var tcp = new TcpClient();

        // TCP_NODELAY disables Nagle's algorithm — essential for RPC to avoid
        // 40 ms delays when small call/response messages are batched by the kernel.
        tcp.NoDelay = true;

        await tcp.ConnectAsync(host, port, ct).ConfigureAwait(false);
        return new TcpRpcTransport(tcp);
    }

    // ── Send ──────────────────────────────────────────────────────────────────

    /// <summary>
    /// Writes a complete RPC message to the TCP stream using a single record-mark fragment.
    /// Thread-safe via an internal write lock.
    /// </summary>
    public async Task SendAsync(ReadOnlyMemory<byte> message, CancellationToken ct = default)
    {
        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            // Build the 4-byte record mark: length | 0x80000000 (last-fragment bit)
            Span<byte> mark = stackalloc byte[4];
            BinaryPrimitives.WriteUInt32BigEndian(mark, (uint)message.Length | 0x8000_0000u);

            await _stream.WriteAsync(mark.ToArray(), ct).ConfigureAwait(false);
            await _stream.WriteAsync(message, ct).ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    // ── Receive ───────────────────────────────────────────────────────────────

    /// <summary>
    /// Maximum allowed RPC message size (all fragments combined). 64 MB is generous
    /// for any legitimate NFS payload (max write chunk is typically 1 MB).
    /// A client claiming more than this is either buggy or malicious.
    /// </summary>
    public const int MaxMessageSize = 64 * 1024 * 1024; // 64 MB

    /// <summary>
    /// Reads a complete RPC record from the TCP stream, reassembling multiple
    /// fragments if the sender split the message (rare in practice).
    /// Returns the concatenated payload bytes.
    /// </summary>
    public async Task<byte[]> ReceiveAsync(CancellationToken ct = default)
    {
        // Accumulate all fragments into one buffer.
        // Most messages arrive as a single fragment, but the protocol allows multi-fragment.
        using var assembled = new MemoryStream();
        bool lastFragment;

        do
        {
            // Read the 4-byte record mark
            await ReadExactlyAsync(_stream, _markBuffer, ct).ConfigureAwait(false);
            var mark = BinaryPrimitives.ReadUInt32BigEndian(_markBuffer);

            lastFragment = (mark & 0x8000_0000u) != 0;    // high bit = last fragment
            var fragmentLength = (int)(mark & 0x7FFF_FFFFu); // lower 31 bits = byte count

            if (fragmentLength == 0)
                continue; // empty fragment — skip

            // Guard against oversized messages (DoS / OOM attack vector)
            if (assembled.Length + fragmentLength > MaxMessageSize)
                throw new InvalidDataException(
                    $"RPC message exceeds maximum allowed size of {MaxMessageSize} bytes.");

            var fragment = new byte[fragmentLength];
            await ReadExactlyAsync(_stream, fragment, ct).ConfigureAwait(false);
            await assembled.WriteAsync(fragment, ct).ConfigureAwait(false);

        } while (!lastFragment);

        return assembled.ToArray();
    }

    // ── Helpers ───────────────────────────────────────────────────────────────

    /// <summary>
    /// Reads exactly <paramref name="buffer"/>.Length bytes from <paramref name="stream"/>,
    /// blocking until all bytes are available. Throws on EOF or cancellation.
    /// </summary>
    private static async Task ReadExactlyAsync(
        Stream stream,
        byte[] buffer,
        CancellationToken ct)
    {
        int offset = 0;
        while (offset < buffer.Length)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(offset), ct).ConfigureAwait(false);
            if (read == 0)
                throw new EndOfStreamException("TCP connection closed while reading RPC record.");
            offset += read;
        }
    }

    // ── Disposal ──────────────────────────────────────────────────────────────

    public async ValueTask DisposeAsync()
    {
        _writeLock.Dispose();
        await _stream.DisposeAsync().ConfigureAwait(false);
        _tcp.Dispose();
    }
}

// ──────────────────────────────────────────────────────────────────────────────

/// <summary>
/// ONC RPC transport layer for UDP datagrams.
/// UDP requires no framing — each datagram is one complete RPC message.
/// Use UDP only for small messages that fit within a single datagram (typically ≤8 KB).
/// NFS over UDP is deprecated in v3 and not recommended for production use.
/// </summary>
public sealed class UdpRpcTransport : IAsyncDisposable
{
    private readonly UdpClient _udp;
    private readonly System.Net.IPEndPoint _remote;

    public UdpRpcTransport(string host, int port)
    {
        _remote = new System.Net.IPEndPoint(
            System.Net.Dns.GetHostAddresses(host)[0], port);
        _udp = new UdpClient();
        _udp.Connect(_remote);
    }

    public async Task SendAsync(ReadOnlyMemory<byte> message, CancellationToken ct = default)
        => await _udp.SendAsync(message, ct).ConfigureAwait(false);

    public async Task<byte[]> ReceiveAsync(CancellationToken ct = default)
    {
        // Discard datagrams that didn't come from the server we sent to.
        // Without this check, any host on the LAN could inject a spoofed RPC reply
        // and cause the client to act on fabricated data.
        while (true)
        {
            var result = await _udp.ReceiveAsync(ct).ConfigureAwait(false);
            if (result.RemoteEndPoint.Address.Equals(_remote.Address) &&
                result.RemoteEndPoint.Port == _remote.Port)
                return result.Buffer;
            // Silently discard datagrams from unexpected sources and keep waiting.
        }
    }

    public ValueTask DisposeAsync()
    {
        _udp.Dispose();
        return ValueTask.CompletedTask;
    }
}
