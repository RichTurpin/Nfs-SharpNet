using NfsLibrary.Nfs.V3;

namespace NfsLibrary.Streams;

/// <summary>
/// A buffered, writable <see cref="Stream"/> over an NFS v3 file.
///
/// Write buffering:
///   Writes are accumulated in an internal buffer (default 16 MB) and flushed to the
///   server in a single NFS WRITE call when the buffer is full or when
///   <see cref="FlushAsync"/> / <see cref="DisposeAsync"/> is called. This dramatically
///   reduces RPC round-trips for callers that write in small chunks.
///
/// Write stability:
///   By default, writes use <see cref="WriteStability.FileSync"/> — the server
///   guarantees data is on stable storage before replying. For maximum throughput,
///   pass <see cref="WriteStability.Unstable"/> at construction, then call
///   <see cref="CommitAsync"/> when you need durability. Unstable writes can be
///   2–10× faster over a LAN but are lost if the server reboots before COMMIT.
///
/// Seeking: <see cref="CanSeek"/> returns true. Seeking flushes the current buffer
/// first to avoid writing data out of order.
///
/// Thread-safety: NOT thread-safe. Use a single writer per stream instance.
/// </summary>
public sealed class NfsWriteStream : Stream
{
    private readonly NfsV3Client   _v3;
    private readonly NfsFileHandle _handle;
    private readonly WriteStability _stability;

    private long _position;
    private long _highWaterMark;

    private readonly byte[] _buffer;
    private int _buffered = 0;

    /// <summary>Size of the internal write buffer in bytes.</summary>
    public int BufferSize { get; }

    private bool _disposed;

    // ── Constructor ───────────────────────────────────────────────────────────

    /// <param name="client">The connected NFS v3 client.</param>
    /// <param name="handle">Handle of the file to write to.</param>
    /// <param name="startPosition">
    ///   Starting byte offset. Pass 0 to write from the beginning.
    ///   Pass the current file length to append.
    /// </param>
    /// <param name="stability">
    ///   Write durability guarantee. <see cref="WriteStability.Unstable"/> is fastest
    ///   but requires a subsequent <see cref="CommitAsync"/> to ensure persistence.
    /// </param>
    /// <param name="bufferSize">Internal write buffer size in bytes. Default 16 MB.</param>
    public NfsWriteStream(
        NfsV3Client client,
        NfsFileHandle handle,
        long startPosition = 0,
        WriteStability stability = WriteStability.FileSync,
        int bufferSize = 16 * 1024 * 1024)
    {
        _v3            = client;
        _handle        = handle;
        _position      = startPosition;
        _highWaterMark = startPosition;
        _stability     = stability;
        BufferSize     = bufferSize;
        _buffer        = new byte[bufferSize];
    }

    // ── Stream capabilities ───────────────────────────────────────────────────

    public override bool CanRead  => false;
    public override bool CanSeek  => true;
    public override bool CanWrite => true;

    // ── Length / Position ─────────────────────────────────────────────────────

    /// <summary>
    /// Tracks the highest byte offset written — equals the logical file size only
    /// if the file was truncated to zero before this stream was opened.
    /// </summary>
    public override long Length => _highWaterMark;

    public override long Position
    {
        get => _position;
        set => Seek(value, SeekOrigin.Begin);
    }

    // ── Seek ──────────────────────────────────────────────────────────────────

    /// <summary>Synchronous seek. Prefer <see cref="SeekAsync"/> in async contexts.</summary>
    public override long Seek(long offset, SeekOrigin origin)
        => SeekAsync(offset, origin, CancellationToken.None).GetAwaiter().GetResult();

    /// <summary>
    /// Asynchronously seeks, flushing the buffer first to preserve write ordering.
    /// </summary>
    public async Task<long> SeekAsync(long offset, SeekOrigin origin, CancellationToken ct = default)
    {
        ThrowIfDisposed();
        if (_buffered > 0) await FlushBufferAsync(ct).ConfigureAwait(false);

        var newPosition = origin switch
        {
            SeekOrigin.Begin   => offset,
            SeekOrigin.Current => _position + offset,
            SeekOrigin.End     => _highWaterMark + offset,
            _                  => throw new ArgumentOutOfRangeException(nameof(origin))
        };

        if (newPosition < 0)
            throw new IOException($"Cannot seek to negative position {newPosition}.");

        _position = newPosition;
        return _position;
    }

    // ── Write ─────────────────────────────────────────────────────────────────

    public override void Write(byte[] buffer, int offset, int count)
        => WriteAsync(buffer, offset, count, CancellationToken.None).GetAwaiter().GetResult();

    public override void Write(ReadOnlySpan<byte> buffer)
        => WriteAsync(buffer.ToArray(), 0, buffer.Length, CancellationToken.None)
               .GetAwaiter().GetResult();

    public override Task WriteAsync(byte[] buffer, int offset, int count,
        CancellationToken cancellationToken)
        => WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    /// <summary>
    /// Buffers data for writing. Data is NOT sent to the server until the buffer fills
    /// or <see cref="FlushAsync"/> / <see cref="DisposeAsync"/> is called.
    /// </summary>
    public override async ValueTask WriteAsync(
        ReadOnlyMemory<byte> buffer,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();

        var source = buffer;
        while (!source.IsEmpty)
        {
            var space = BufferSize - _buffered;
            if (source.Length <= space)
            {
                source.CopyTo(_buffer.AsMemory(_buffered));
                _buffered += source.Length;
                _position += source.Length;
                _highWaterMark = Math.Max(_highWaterMark, _position);
                break;
            }
            else
            {
                source[..space].CopyTo(_buffer.AsMemory(_buffered));
                _buffered += space;
                _position += space;
                _highWaterMark = Math.Max(_highWaterMark, _position);
                source = source[space..];
                await FlushBufferAsync(cancellationToken).ConfigureAwait(false);
            }
        }
    }

    // ── Flush ─────────────────────────────────────────────────────────────────

    public override void Flush()
        => FlushAsync(CancellationToken.None).GetAwaiter().GetResult();

    /// <summary>
    /// Flushes the internal write buffer to the server. Under
    /// <see cref="WriteStability.Unstable"/>, data may not yet be on stable storage —
    /// call <see cref="CommitAsync"/> afterward.
    /// </summary>
    public override async Task FlushAsync(CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        if (_buffered > 0) await FlushBufferAsync(cancellationToken).ConfigureAwait(false);
    }

    // ── Commit ────────────────────────────────────────────────────────────────

    /// <summary>
    /// Issues an NFS COMMIT call to flush any UNSTABLE writes to stable storage.
    /// Only meaningful when constructed with <see cref="WriteStability.Unstable"/>.
    /// Call once after all writes are done to guarantee durability.
    /// </summary>
    public async Task CommitAsync(CancellationToken ct = default)
    {
        ThrowIfDisposed();
        if (_buffered > 0) await FlushBufferAsync(ct).ConfigureAwait(false);
        // COMMIT with offset=0, count=0 means "commit all pending writes on this file"
        await _v3.CommitAsync(_handle, offset: 0, count: 0, ct).ConfigureAwait(false);
    }

    // ── SetLength ─────────────────────────────────────────────────────────────

    public override void SetLength(long value)
        => SetLengthAsync(value, CancellationToken.None).GetAwaiter().GetResult();

    /// <summary>Truncates or extends the file via SETATTR.</summary>
    public async Task SetLengthAsync(long value, CancellationToken ct = default)
    {
        ThrowIfDisposed();
        if (_buffered > 0) await FlushBufferAsync(ct).ConfigureAwait(false);
        await _v3.SetAttrAsync(_handle,
            new NfsSettableAttributes { Size = (ulong)value }, ct: ct).ConfigureAwait(false);
        _highWaterMark = value;
    }

    // ── Internal flush ────────────────────────────────────────────────────────

    private async Task FlushBufferAsync(CancellationToken ct)
    {
        if (_buffered == 0) return;
        var writeOffset = _position - _buffered;
        var data        = _buffer[.._buffered];
        await _v3.WriteAsync(_handle, (ulong)writeOffset, data, _stability, ct)
                 .ConfigureAwait(false);
        _buffered = 0;
    }

    // ── Unsupported ───────────────────────────────────────────────────────────

    public override int Read(byte[] buffer, int offset, int count)
        => throw new NotSupportedException("NfsWriteStream does not support reading. Use NfsReadStream.");

    // ── Disposal ──────────────────────────────────────────────────────────────

    protected override void Dispose(bool disposing)
    {
        if (!_disposed && disposing && _buffered > 0)
        {
            try { FlushBufferAsync(CancellationToken.None).GetAwaiter().GetResult(); }
            catch { /* best-effort on dispose */ }
        }
        _disposed = true;
        base.Dispose(disposing);
    }

    public override async ValueTask DisposeAsync()
    {
        if (!_disposed)
        {
            if (_buffered > 0)
            {
                try { await FlushBufferAsync(CancellationToken.None).ConfigureAwait(false); }
                catch { /* best-effort on dispose */ }
            }
            _disposed = true;
        }
        await base.DisposeAsync().ConfigureAwait(false);
    }

    private void ThrowIfDisposed()
    {
        if (_disposed) throw new ObjectDisposedException(nameof(NfsWriteStream));
    }
}
