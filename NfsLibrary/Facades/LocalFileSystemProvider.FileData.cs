using NfsLibrary.Abstractions;
using NfsLibrary.Nfs.V3;

namespace NfsLibrary.Facades;

/// <summary>
/// File data procedures: READ and WRITE.
/// </summary>
public sealed partial class LocalFileSystemProvider
{
    public async Task<ReadResult> ReadAsync(NfsFileHandle handle, ulong offset, uint count,
        CancellationToken ct = default)
    {
        var path = ResolvePath(handle);
        await using var fs = File.OpenRead(path);
        fs.Seek((long)offset, SeekOrigin.Begin);

        var buf  = new byte[count];
        var read = await fs.ReadAsync(buf.AsMemory(0, (int)count), ct).ConfigureAwait(false);
        var eof  = (offset + (uint)read) >= (ulong)fs.Length;

        return new ReadResult(NfsStatus.Ok, GetAttrs(path), (uint)read, eof,
            read == buf.Length ? buf : buf[..read]);
    }

    public async Task<WriteResult> WriteAsync(NfsFileHandle handle, ulong offset, byte[] data,
        WriteStability stability, CancellationToken ct = default)
    {
        var path   = ResolvePath(handle);
        var before = TryGetWccAttr(path);

        var fileMode = File.Exists(path) ? FileMode.Open : FileMode.Create;
        await using var fs = File.Open(path, fileMode, FileAccess.Write, FileShare.Read);
        fs.Seek((long)offset, SeekOrigin.Begin);
        await fs.WriteAsync(data, ct).ConfigureAwait(false);

        if (stability >= WriteStability.DataSync)
            await fs.FlushAsync(ct).ConfigureAwait(false);

        var after = GetAttrs(path);
        return new WriteResult(NfsStatus.Ok,
            new WccData { Before = before, After = after },
            (uint)data.Length, stability, _writeVerifier);
    }
}
