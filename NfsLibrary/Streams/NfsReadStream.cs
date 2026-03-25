using NfsLibrary.Nfs.V3;

namespace NfsLibrary.Streams;

/// <summary>
/// A forward-readable, randomly-seekable <see cref="Stream"/> over an NFS v3 file.
///
/// NFS has no concept of "open" or file descriptors — every READ call is stateless
/// and carries an explicit byte offset. This makes seeking essentially free:
/// it just changes the internal position counter, and the next Read issues
/// a fresh RPC at the new offset.
///
/// Read-ahead buffering:
///   Each call to <see cref="ReadAsync"/> fetches a full <see cref="ReadAheadSize"/>
///   chunk from the server and caches it. Subsequent reads within the same chunk are
///   served from the buffer without any network I/O, amortising RPC overhead for
///   callers that read in small increments.
///
/// Thread-safety: NOT thread-safe. Do not share an instance across threads without
/// external synchronization.
/// </summary>
public sealed class NfsReadStream : Stream
{
    private readonly NfsV3Client  _v3;
    private readonly NfsFileHandle _handle;

    /// <summary>Total file length in bytes.</summary>
    private long _length;

    /// <summary>Current logical read position.</summary>
    private long _position;

    // ── Read-ahead buffer ─────────────────────────────────────────────────────

    private byte[] _buffer;
    private long   _bufferStart  = -1; // file offset of the first byte in _buffer
    private int    _bufferFilled = 0;  // number of valid bytes

    /// <summary>
    /// Size of each read-ahead chunk in bytes. Larger values reduce RPC round-trips
    /// but increase per-call latency. Default 16 MB is suitable for LAN workloads.
    /// </summary>
    public int ReadAheadSize { get; }

    private bool _disposed;

    // ── Constructor ───────────────────────────────────────────────────────────

    public NfsReadStream(
        NfsV3Client client,
        NfsFileHandle handle,
        long fileLength,
        int readAheadSize = 16 * 1024 * 1024)
    {
        _v3           = client;
        _handle       = handle;
        _length       = fileLength;
        ReadAheadSize = readAheadSize;
        _buffer       = new byte[readAheadSize];
    }

    // ── Stream capabilities ───────────────────────────────────────────────────

    public override bool CanRead  => true;
    public override bool CanSeek  => true;
    public override bool CanWrite => false;

    // ── Length / Position ─────────────────────────────────────────────────────

    public override long Length => _length;

    public override long Position
    {
        get => _position;
        set => Seek(value, SeekOrigin.Begin);
    }

    // ── Seek ──────────────────────────────────────────────────────────────────

    /// <summary>
    /// Moves the read position. Does not issue any network I/O.
    /// Seeks within the current read-ahead window are entirely local.
    /// </summary>
    public override long Seek(long offset, SeekOrigin origin)
    {
        ThrowIfDisposed();

        var newPosition = origin switch
        {
            SeekOrigin.Begin   => offset,
            SeekOrigin.Current => _position + offset,
            SeekOrigin.End     => _length + offset,
            _                  => throw new ArgumentOutOfRangeException(nameof(origin))
        };

        if (newPosition < 0)
            throw new IOException($"Cannot seek to negative position {newPosition}.");

        _position = newPosition;
        return _position;
    }

    // ── Read (sync wrapper) ───────────────────────────────────────────────────

    public override int Read(byte[] buffer, int offset, int count)
        => ReadAsync(buffer, offset, count, CancellationToken.None).GetAwaiter().GetResult();

    public override int Read(Span<byte> buffer)
        => ReadAsync(buffer.ToArray(), 0, buffer.Length, CancellationToken.None)
               .GetAwaiter().GetResult();

    // ── ReadAsync ─────────────────────────────────────────────────────────────

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count,
        CancellationToken cancellationToken)
        => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    /// <summary>
    /// Reads up to <paramref name="buffer"/>.Length bytes from the current position.
    ///
    /// Returns 0 at end-of-file. May return fewer bytes than requested (short read)
    /// if the read-ahead chunk ends before the requested count — callers that need
    /// exactly N bytes should loop, which is standard .NET Stream contract behaviour.
    /// </summary>
    public override async ValueTask<int> ReadAsync(
        Memory<byte> buffer,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();

        if (_position >= _length) return 0;

        var toRead = (int)Math.Min(buffer.Length, _length - _position);

        // Serve from the read-ahead buffer if the current position is within it
        if (_bufferStart >= 0 && _position >= _bufferStart &&
            _position < _bufferStart + _bufferFilled)
        {
            var bufOffset  = (int)(_position - _bufferStart);
            var available  = _bufferFilled - bufOffset;
            var fromBuffer = Math.Min(toRead, available);
            _buffer.AsSpan(bufOffset, fromBuffer).CopyTo(buffer.Span);
            _position += fromBuffer;
            return fromBuffer;
        }

        // Fetch a fresh chunk from the server
        var fetchSize   = (uint)Math.Min(ReadAheadSize, _length - _position);
        var fetchOffset = _position;

        var result  = await _v3.ReadAsync(_handle, (ulong)fetchOffset, fetchSize,
                          cancellationToken).ConfigureAwait(false);
        var fetched = result.Data.Length;
        result.Data.CopyTo(_buffer, 0);

        // Update our cached length if the server reports a smaller file
        if (result.Eof && fetchOffset + fetched < _length)
            _length = fetchOffset + fetched;

        if (fetched == 0) return 0;

        _bufferStart  = fetchOffset;
        _bufferFilled = fetched;

        var copyCount = Math.Min(toRead, fetched);
        _buffer.AsSpan(0, copyCount).CopyTo(buffer.Span);
        _position += copyCount;
        return copyCount;
    }

    // ── Helpers ───────────────────────────────────────────────────────────────

    /// <summary>
    /// Reads exactly <paramref name="buffer"/>.Length bytes, retrying until the full
    /// count is read or EOF is reached. Throws <see cref="EndOfStreamException"/> on
    /// premature EOF. Use when you need a guaranteed number of bytes (e.g. a fixed-size header).
    /// </summary>
    public new async Task ReadExactlyAsync(Memory<byte> buffer, CancellationToken ct = default)
    {
        int offset = 0;
        while (offset < buffer.Length)
        {
            var read = await ReadAsync(buffer[offset..], ct).ConfigureAwait(false);
            if (read == 0)
                throw new EndOfStreamException(
                    $"NFS stream ended after {offset} bytes; expected {buffer.Length}.");
            offset += read;
        }
    }

    // ── Unsupported operations ────────────────────────────────────────────────

    public override void Write(byte[] buffer, int offset, int count)
        => throw new NotSupportedException("NfsReadStream does not support writing. Use NfsWriteStream.");

    public override void SetLength(long value)
        => throw new NotSupportedException("NfsReadStream does not support SetLength.");

    public override void Flush() { /* no-op: read streams have no write buffer */ }

    // ── Disposal ──────────────────────────────────────────────────────────────

    protected override void Dispose(bool disposing)
    {
        _disposed = true;
        // No NFS "close" call needed — NFS v3 is stateless (no file descriptors)
        base.Dispose(disposing);
    }

    private void ThrowIfDisposed()
    {
        if (_disposed) throw new ObjectDisposedException(nameof(NfsReadStream));
    }
}
