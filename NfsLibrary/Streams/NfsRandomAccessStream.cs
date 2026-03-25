using NfsLibrary.Nfs.V3;

namespace NfsLibrary.Streams;

/// <summary>
/// A bidirectional, randomly-seekable NFS stream for workloads that need both
/// reading and writing at arbitrary positions — database-style I/O, in-place editing,
/// partial file updates, etc.
///
/// This is NFS v3 only. The v2 protocol supports the same operations, but v2's
/// 32-bit offsets and lack of WCC data make random-access write patterns risky
/// for files larger than 4 GB or when concurrent writers are possible.
///
/// Design:
///   - Maintains separate read-ahead and write buffers
///   - A write-back buffer is flushed before any read whose range overlaps with it,
///     preventing stale reads after writes to the same region
///   - Seeking is free for reads (NFS is stateless); seeks that cross a write-buffer
///     boundary trigger an implicit flush to keep data coherent
///
/// For large sequential workloads (streaming ingest, streaming export), prefer the
/// dedicated <see cref="NfsReadStream"/> or <see cref="NfsWriteStream"/>, which have
/// less overhead.
/// </summary>
public sealed class NfsRandomAccessStream : Stream
{
    private readonly NfsV3Client  _v3;
    private readonly NfsFileHandle _handle;
    private readonly WriteStability _stability;

    private long _position;
    private long _length;

    // Read-ahead buffer
    private readonly byte[] _readBuffer;
    private long _readBufferStart  = -1;
    private int  _readBufferFilled = 0;

    // Write buffer
    private readonly byte[] _writeBuffer;
    private long _writeBufferStart = -1; // file offset of byte 0 in _writeBuffer
    private int  _writeBufferFilled = 0;

    /// <summary>Size of each read-ahead chunk. Default 1 MB.</summary>
    public int ReadAheadSize { get; }

    /// <summary>Size of the write-back buffer. Default 1 MB.</summary>
    public int WriteBufferSize { get; }

    private bool _disposed;

    // ── Constructor ───────────────────────────────────────────────────────────

    /// <summary>
    /// Creates a random-access stream over an existing NFS file.
    /// </summary>
    /// <param name="client">Connected NFS v3 client.</param>
    /// <param name="handle">Handle of the file to access.</param>
    /// <param name="fileLength">Current file length; use GETATTR to obtain this.</param>
    /// <param name="stability">
    ///   Write durability. For random-access patterns, <see cref="WriteStability.FileSync"/>
    ///   is safest. Use <see cref="WriteStability.Unstable"/> only when you call
    ///   <see cref="CommitAsync"/> explicitly at the end.
    /// </param>
    /// <param name="bufferSize">Read-ahead and write buffer size (same for both). Default 1 MB.</param>
    public NfsRandomAccessStream(
        NfsV3Client client,
        NfsFileHandle handle,
        long fileLength,
        WriteStability stability  = WriteStability.FileSync,
        int bufferSize = 16 * 1024 * 1024)
    {
        _v3           = client;
        _handle       = handle;
        _length       = fileLength;
        _stability    = stability;
        ReadAheadSize   = bufferSize;
        WriteBufferSize = bufferSize;
        _readBuffer   = new byte[bufferSize];
        _writeBuffer  = new byte[bufferSize];
    }

    // ── Stream capabilities ───────────────────────────────────────────────────

    public override bool CanRead  => true;
    public override bool CanWrite => true;
    public override bool CanSeek  => true;

    public override long Length   => _length;

    public override long Position
    {
        get => _position;
        set => Seek(value, SeekOrigin.Begin);
    }

    // ── Seek ──────────────────────────────────────────────────────────────────

    public override long Seek(long offset, SeekOrigin origin)
        => SeekAsync(offset, origin, CancellationToken.None).GetAwaiter().GetResult();

    public async Task<long> SeekAsync(long offset, SeekOrigin origin,
        CancellationToken ct = default)
    {
        ThrowIfDisposed();

        var newPos = origin switch
        {
            SeekOrigin.Begin   => offset,
            SeekOrigin.Current => _position + offset,
            SeekOrigin.End     => _length + offset,
            _                  => throw new ArgumentOutOfRangeException(nameof(origin))
        };

        if (newPos < 0)
            throw new IOException($"Cannot seek to position {newPos}.");

        // If the new position falls outside the write-buffer range, flush first
        if (_writeBufferFilled > 0)
        {
            var wEnd = _writeBufferStart + _writeBufferFilled;
            if (newPos < _writeBufferStart || newPos > wEnd)
                await FlushWriteBufferAsync(ct).ConfigureAwait(false);
        }

        _position = newPos;
        return _position;
    }

    // ── Read ──────────────────────────────────────────────────────────────────

    public override int Read(byte[] buffer, int offset, int count)
        => ReadAsync(buffer, offset, count, CancellationToken.None).GetAwaiter().GetResult();

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count,
        CancellationToken ct)
        => ReadAsync(buffer.AsMemory(offset, count), ct).AsTask();

    public override async ValueTask<int> ReadAsync(
        Memory<byte> buffer, CancellationToken ct = default)
    {
        ThrowIfDisposed();
        if (_position >= _length) return 0;

        // Flush write buffer if our read range overlaps with pending writes
        if (_writeBufferFilled > 0)
        {
            var wEnd  = _writeBufferStart + _writeBufferFilled;
            var rEnd  = _position + buffer.Length;
            // Ranges overlap if one starts before the other ends
            if (_position < wEnd && rEnd > _writeBufferStart)
                await FlushWriteBufferAsync(ct).ConfigureAwait(false);
        }

        var toRead = (int)Math.Min(buffer.Length, _length - _position);

        // Serve from read-ahead buffer if possible
        if (_readBufferStart >= 0 &&
            _position >= _readBufferStart &&
            _position < _readBufferStart + _readBufferFilled)
        {
            var off   = (int)(_position - _readBufferStart);
            var avail = Math.Min(toRead, _readBufferFilled - off);
            _readBuffer.AsSpan(off, avail).CopyTo(buffer.Span);
            _position += avail;
            return avail;
        }

        // Fetch a new read-ahead chunk
        var fetchSize = (uint)Math.Min(ReadAheadSize, _length - _position);
        var result    = await _v3.ReadAsync(_handle, (ulong)_position, fetchSize, ct)
                                 .ConfigureAwait(false);

        var fetched = result.Data.Length;
        result.Data.CopyTo(_readBuffer, 0);
        _readBufferStart  = _position;
        _readBufferFilled = fetched;
        if (result.Eof && _position + fetched < _length)
            _length = _position + fetched;

        var copy = Math.Min(toRead, fetched);
        _readBuffer.AsSpan(0, copy).CopyTo(buffer.Span);
        _position += copy;
        return copy;
    }

    // ── Write ─────────────────────────────────────────────────────────────────

    public override void Write(byte[] buffer, int offset, int count)
        => WriteAsync(buffer, offset, count, CancellationToken.None).GetAwaiter().GetResult();

    public override Task WriteAsync(byte[] buffer, int offset, int count,
        CancellationToken ct)
        => WriteAsync(buffer.AsMemory(offset, count), ct).AsTask();

    public override async ValueTask WriteAsync(
        ReadOnlyMemory<byte> buffer, CancellationToken ct = default)
    {
        ThrowIfDisposed();

        // If this write doesn't start where the write buffer currently ends, flush first
        if (_writeBufferFilled > 0)
        {
            var expectedNext = _writeBufferStart + _writeBufferFilled;
            if (_position != expectedNext)
                await FlushWriteBufferAsync(ct).ConfigureAwait(false);
        }

        if (_writeBufferFilled == 0)
            _writeBufferStart = _position; // record where this buffer chunk begins

        var source = buffer;
        while (!source.IsEmpty)
        {
            var space = WriteBufferSize - _writeBufferFilled;
            if (source.Length <= space)
            {
                source.CopyTo(_writeBuffer.AsMemory(_writeBufferFilled));
                _writeBufferFilled += source.Length;
                _position += source.Length;
                _length = Math.Max(_length, _position);
                break;
            }
            else
            {
                source[..space].CopyTo(_writeBuffer.AsMemory(_writeBufferFilled));
                _writeBufferFilled += space;
                _position += space;
                _length = Math.Max(_length, _position);
                source = source[space..];
                await FlushWriteBufferAsync(ct).ConfigureAwait(false);
                _writeBufferStart = _position; // new chunk starts here
            }
        }

        // Invalidate any read-ahead that now overlaps with the written region
        if (_readBufferFilled > 0)
        {
            var rEnd = _readBufferStart + _readBufferFilled;
            var wEnd = _writeBufferStart + _writeBufferFilled;
            if (_writeBufferStart < rEnd && wEnd > _readBufferStart)
                _readBufferFilled = 0; // stale — will be re-fetched on next read
        }
    }

    // ── Flush / Commit ────────────────────────────────────────────────────────

    public override void Flush()
        => FlushAsync(CancellationToken.None).GetAwaiter().GetResult();

    public override async Task FlushAsync(CancellationToken ct = default)
    {
        ThrowIfDisposed();
        if (_writeBufferFilled > 0)
            await FlushWriteBufferAsync(ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Issues a COMMIT to flush UNSTABLE writes to stable storage.
    /// Only needed when constructed with <see cref="WriteStability.Unstable"/>.
    /// </summary>
    public async Task CommitAsync(CancellationToken ct = default)
    {
        if (_writeBufferFilled > 0)
            await FlushWriteBufferAsync(ct).ConfigureAwait(false);
        await _v3.CommitAsync(_handle, offset: 0, count: 0, ct).ConfigureAwait(false);
    }

    public override void SetLength(long value)
        => SetLengthAsync(value, CancellationToken.None).GetAwaiter().GetResult();

    public async Task SetLengthAsync(long value, CancellationToken ct = default)
    {
        if (_writeBufferFilled > 0)
            await FlushWriteBufferAsync(ct).ConfigureAwait(false);
        await _v3.SetAttrAsync(_handle, new NfsSettableAttributes { Size = (ulong)value }, ct: ct)
                 .ConfigureAwait(false);
        _length = value;
        _readBufferFilled = 0; // invalidate read cache after truncation
    }

    // ── Internal ──────────────────────────────────────────────────────────────

    private async Task FlushWriteBufferAsync(CancellationToken ct)
    {
        if (_writeBufferFilled == 0) return;
        var data = _writeBuffer[.._writeBufferFilled];
        await _v3.WriteAsync(_handle, (ulong)_writeBufferStart, data, _stability, ct)
                 .ConfigureAwait(false);
        _writeBufferFilled = 0;
        _writeBufferStart  = -1;
    }

    // ── Disposal ──────────────────────────────────────────────────────────────

    protected override void Dispose(bool disposing)
    {
        if (!_disposed && disposing && _writeBufferFilled > 0)
            try { FlushWriteBufferAsync(CancellationToken.None).GetAwaiter().GetResult(); } catch { }
        _disposed = true;
        base.Dispose(disposing);
    }

    public override async ValueTask DisposeAsync()
    {
        if (!_disposed)
        {
            if (_writeBufferFilled > 0)
                try { await FlushWriteBufferAsync(CancellationToken.None).ConfigureAwait(false); } catch { }
            _disposed = true;
        }
        await base.DisposeAsync().ConfigureAwait(false);
    }

    private void ThrowIfDisposed()
    {
        if (_disposed) throw new ObjectDisposedException(nameof(NfsRandomAccessStream));
    }
}
