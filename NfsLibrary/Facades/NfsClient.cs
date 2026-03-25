using NfsLibrary.Core.Rpc;
using NfsLibrary.Nfs.Mount;
using NfsLibrary.Nfs.V3;
using NfsLibrary.Streams;

namespace NfsLibrary.Facades;

/// <summary>
/// High-level NFS v3 client. Primary entry point for code that wants to interact
/// with an NFS server.
///
/// Example:
/// <code>
///   await using var client = await NfsClient.ConnectAsync("192.168.1.10", "/exports/data");
///   var files = await client.ListDirectoryAsync("/");
///   var data  = await client.ReadFileAsync("/reports/q4.pdf");
/// </code>
/// </summary>
public sealed class NfsClient : IAsyncDisposable
{
    private readonly NfsV3Client        _v3;
    private readonly MountClient        _mount;
    private readonly string             _exportPath;
    private readonly ILogger<NfsClient> _logger;

    /// <summary>The root file handle for this mount.</summary>
    public NfsFileHandle RootHandle { get; private init; }

    private NfsClient(NfsV3Client nfs, MountClient mount, string exportPath,
        NfsFileHandle root, ILogger<NfsClient> logger)
    {
        _v3         = nfs;
        _mount      = mount;
        _exportPath = exportPath;
        RootHandle  = root;
        _logger     = logger;
    }

    // ── Factory ───────────────────────────────────────────────────────────────

    /// <summary>
    /// Connects to an NFS v3 server, mounts the specified export, and returns a
    /// ready-to-use client. Automatically discovers ports via the portmapper
    /// (rpcbind on port 111).
    /// </summary>
    /// <param name="host">NFS server hostname or IP address.</param>
    /// <param name="exportPath">The server export path (e.g. "/exports/data").</param>
    /// <param name="credentials">
    ///   Authentication credentials. Defaults to the current OS user's UID/GID (AUTH_UNIX).
    ///   Pass <see cref="AuthCredentialFactory.CreateNone()"/> for anonymous access.
    /// </param>
    public static async Task<NfsClient> ConnectAsync(
        string host,
        string exportPath,
        OpaqueAuth? credentials = null,
        CancellationToken ct    = default,
        ILogger<NfsClient>? logger = null)
    {
        credentials ??= AuthCredentialFactory.CreateForCurrentUser();
        var log = logger ?? NullLogger<NfsClient>.Instance;

        // Resolve ports via portmapper; fall back to well-known defaults if unavailable.
        int mountPort = 635, nfsPort = 2049;
        try
        {
            await using var pm = await PortMapperClient.ConnectAsync(host, ct).ConfigureAwait(false);
            var mp = await pm.GetPortAsync(RpcProgramNumbers.NfsMount, version: 3, ct: ct).ConfigureAwait(false);
            var np = await pm.GetPortAsync(RpcProgramNumbers.Nfs,      version: 3, ct: ct).ConfigureAwait(false);
            if (mp != 0) mountPort = mp;
            if (np != 0) nfsPort   = np;
        }
        catch (Exception ex)
        {
            // Portmapper is unavailable or unreachable — fall back to well-known defaults.
            // This is expected on servers that pin NFS to fixed ports without rpcbind.
            log.LogDebug(ex, "Portmapper unavailable on {Host}; using default ports (nfs={NfsPort}, mount={MountPort})",
                host, nfsPort, mountPort);
        }

        return await ConnectCoreAsync(host, exportPath, credentials, mountPort, nfsPort, log, ct)
                        .ConfigureAwait(false);
    }

    /// <summary>
    /// Connects to an NFS v3 server, bypassing portmapper by using the supplied ports
    /// directly. Intended for integration testing against servers on non-standard ports.
    /// </summary>
    public static Task<NfsClient> ConnectAsync(
        string host,
        string exportPath,
        int nfsPort,
        int mountPort,
        OpaqueAuth? credentials = null,
        CancellationToken ct    = default,
        ILogger<NfsClient>? logger = null)
    {
        credentials ??= AuthCredentialFactory.CreateForCurrentUser();
        return ConnectCoreAsync(host, exportPath, credentials, mountPort, nfsPort,
            logger ?? NullLogger<NfsClient>.Instance, ct);
    }

    private static async Task<NfsClient> ConnectCoreAsync(
        string host, string exportPath, OpaqueAuth credentials,
        int mountPort, int nfsPort, ILogger<NfsClient> logger, CancellationToken ct)
    {
        var mount  = await MountClient.ConnectAsync(host, mountPort, credentials, ct).ConfigureAwait(false);
        var root   = await mount.MountAsync(exportPath, ct).ConfigureAwait(false);
        var nfs    = await NfsV3Client.ConnectAsync(host, nfsPort, credentials, ct).ConfigureAwait(false);
        return new NfsClient(nfs, mount, exportPath, root, logger);
    }

    // ── Directory Operations ──────────────────────────────────────────────────

    /// <summary>
    /// Lists all entries in the directory at <paramref name="path"/>.
    /// Uses READDIRPLUS — returns attributes and handles in one round-trip.
    /// </summary>
    public async Task<IReadOnlyList<NfsEntry>> ListDirectoryAsync(
        string path, CancellationToken ct = default)
    {
        var handle  = await ResolvePathAsync(path, ct).ConfigureAwait(false);
        var entries = new List<NfsEntry>();
        ulong cookie = 0, verifier = 0;

        do
        {
            var page = await _v3.ReadDirPlusAsync(handle, cookie, verifier, ct: ct).ConfigureAwait(false);
            verifier = page.CookieVerifier;
            entries.AddRange(page.Entries
                .Where(e => e.Name is not ("." or ".."))
                .Select(e => new NfsEntry(e.Name, e.FileId, e.Handle, e.Attributes)));
            if (page.Eof) break;
            cookie = page.Entries.LastOrDefault()?.Cookie ?? 0;
        } while (true);

        return entries;
    }

    /// <summary>Creates a directory and any missing parent directories.</summary>
    public async Task CreateDirectoryAsync(
        string path,
        UnixMode mode = UnixMode.DefaultDirectory,
        CancellationToken ct = default)
    {
        var cur = RootHandle;
        foreach (var seg in SplitPath(path))
        {
            try   { cur = (await _v3.LookupAsync(cur, seg, ct).ConfigureAwait(false)).Handle!; }
            catch (NfsException ex) when (ex.Status == NfsStatus.NoEntity)
            {
                cur = (await _v3.MkDirAsync(cur, seg,
                           new NfsSettableAttributes { Mode = (uint)mode }, ct)
                           .ConfigureAwait(false)).Handle!;
            }
        }
    }

    // ── Stream Factory Methods ────────────────────────────────────────────────

    /// <summary>
    /// Opens a readable, seekable <see cref="NfsReadStream"/> over the file at
    /// <paramref name="path"/>. Suitable for large files — data is streamed and not
    /// buffered in memory beyond the read-ahead window.
    ///
    /// <paramref name="readAheadSize"/> controls bytes fetched per NFS READ call.
    /// Larger values (1–16 MB) improve throughput on fast links; smaller values
    /// reduce latency for random-access patterns.
    /// </summary>
    public async Task<NfsReadStream> OpenReadAsync(
        string path,
        int readAheadSize = 16 * 1024 * 1024,
        CancellationToken ct = default)
    {
        var handle = await ResolvePathAsync(path, ct).ConfigureAwait(false);
        var attrs  = await _v3.GetAttrAsync(handle, ct).ConfigureAwait(false);
        return new NfsReadStream(_v3, handle, (long)attrs.Size, readAheadSize);
    }

    /// <summary>
    /// Opens a writable <see cref="NfsWriteStream"/> over the file at
    /// <paramref name="path"/>. Creates the file if it does not exist; truncates it
    /// to zero if it does.
    ///
    /// For maximum write throughput, use <paramref name="stability"/> = Unstable and
    /// call <see cref="NfsWriteStream.CommitAsync"/> after all writes are done.
    /// </summary>
    public async Task<NfsWriteStream> OpenWriteAsync(
        string path,
        WriteStability stability = WriteStability.FileSync,
        UnixMode mode = UnixMode.DefaultFile,
        int bufferSize = 16 * 1024 * 1024,
        CancellationToken ct = default)
    {
        var (parent, name) = await ResolveParentAsync(path, ct).ConfigureAwait(false);
        var created = await _v3.CreateAsync(parent, name, CreateMode.Unchecked,
            new NfsSettableAttributes { Mode = (uint)mode, Size = 0 }, ct: ct).ConfigureAwait(false);
        return new NfsWriteStream(_v3, created.Handle!, startPosition: 0, stability, bufferSize);
    }

    /// <summary>
    /// Opens a writable <see cref="NfsWriteStream"/> positioned at the end of the
    /// file for appending. Creates the file if it does not exist.
    /// </summary>
    public async Task<NfsWriteStream> OpenAppendAsync(
        string path,
        WriteStability stability = WriteStability.FileSync,
        int bufferSize = 16 * 1024 * 1024,
        CancellationToken ct = default)
    {
        NfsFileHandle handle;
        long startPos;
        try
        {
            handle   = await ResolvePathAsync(path, ct).ConfigureAwait(false);
            var attrs = await _v3.GetAttrAsync(handle, ct).ConfigureAwait(false);
            startPos = (long)attrs.Size;
        }
        catch (NfsException ex) when (ex.Status == NfsStatus.NoEntity)
        {
            var (parent, name) = await ResolveParentAsync(path, ct).ConfigureAwait(false);
            var created = await _v3.CreateAsync(parent, name, CreateMode.Unchecked,
                new NfsSettableAttributes { Size = 0 }, ct: ct).ConfigureAwait(false);
            handle   = created.Handle!;
            startPos = 0;
        }
        return new NfsWriteStream(_v3, handle, startPos, stability, bufferSize);
    }

    /// <summary>
    /// Opens an <see cref="NfsRandomAccessStream"/> for bidirectional read/write at
    /// arbitrary positions. Use for database-style workloads: reading headers, writing
    /// in-place, updating checksums, etc.
    ///
    /// For purely sequential reads or writes, prefer <see cref="OpenReadAsync"/> or
    /// <see cref="OpenWriteAsync"/> — they are lighter-weight.
    /// </summary>
    public async Task<NfsRandomAccessStream> OpenRandomAccessAsync(
        string path,
        WriteStability stability = WriteStability.FileSync,
        int bufferSize = 16 * 1024 * 1024,
        CancellationToken ct = default)
    {
        NfsFileHandle handle;
        long length;
        try
        {
            handle = await ResolvePathAsync(path, ct).ConfigureAwait(false);
            var attrs = await _v3.GetAttrAsync(handle, ct).ConfigureAwait(false);
            length = (long)attrs.Size;
        }
        catch (NfsException ex) when (ex.Status == NfsStatus.NoEntity)
        {
            var (parent, name) = await ResolveParentAsync(path, ct).ConfigureAwait(false);
            var created = await _v3.CreateAsync(parent, name, CreateMode.Unchecked,
                new NfsSettableAttributes { Size = 0 }, ct: ct).ConfigureAwait(false);
            handle = created.Handle!;
            length = 0;
        }
        return new NfsRandomAccessStream(_v3, handle, length, stability, bufferSize);
    }

    // ── Convenience byte-array methods ────────────────────────────────────────

    /// <summary>
    /// Reads the entire file into a byte array. Convenient for small files.
    /// For files in the GB range, prefer <see cref="OpenReadAsync"/> and pipe
    /// the stream to its destination without materialising it in memory.
    /// </summary>
    public async Task<byte[]> ReadFileAsync(string path, CancellationToken ct = default)
    {
        await using var stream = await OpenReadAsync(path, ct: ct).ConfigureAwait(false);
        var ms = new MemoryStream(stream.Length > 0 ? (int)Math.Min(stream.Length, int.MaxValue) : 4096);
        await stream.CopyToAsync(ms, ct).ConfigureAwait(false);
        return ms.ToArray();
    }

    /// <summary>
    /// Writes a byte array to a file. Convenient for small payloads.
    /// For large data, prefer <see cref="OpenWriteAsync"/> and pipe from another stream.
    /// </summary>
    public async Task WriteFileAsync(
        string path,
        byte[] data,
        UnixMode mode = UnixMode.DefaultFile,
        CancellationToken ct = default)
    {
        await using var stream = await OpenWriteAsync(path, mode: mode, ct: ct).ConfigureAwait(false);
        await stream.WriteAsync(data, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Copies a local file to NFS efficiently. No intermediate byte[] allocation —
    /// data flows directly from disk to NFS.
    /// </summary>
    public async Task UploadFileAsync(
        string localPath,
        string remotePath,
        WriteStability stability = WriteStability.FileSync,
        int bufferSize = 16 * 1024 * 1024,
        CancellationToken ct = default)
    {
        await using var src = File.OpenRead(localPath);
        await using var dst = await OpenWriteAsync(remotePath,
            stability: stability, bufferSize: bufferSize, ct: ct).ConfigureAwait(false);
        await src.CopyToAsync(dst, ct).ConfigureAwait(false);
        if (stability == WriteStability.Unstable)
            await dst.CommitAsync(ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Downloads an NFS file to a local path efficiently. No intermediate byte[]
    /// allocation — data flows directly from NFS to disk.
    /// </summary>
    public async Task DownloadFileAsync(
        string remotePath,
        string localPath,
        int bufferSize = 16 * 1024 * 1024,
        CancellationToken ct = default)
    {
        await using var src = await OpenReadAsync(remotePath, bufferSize, ct).ConfigureAwait(false);
        await using var dst = File.Create(localPath);
        await src.CopyToAsync(dst, ct).ConfigureAwait(false);
    }

    // ── Attributes (chmod / chown / stat) ─────────────────────────────────────

    /// <summary>
    /// Returns the full Unix attributes (mode, uid, gid, size, timestamps) of a
    /// file or directory. Wraps the NFS GETATTR procedure.
    /// </summary>
    public async Task<NfsEntryAttributes> GetAttributesAsync(
        string path, CancellationToken ct = default)
    {
        var handle = await ResolvePathAsync(path, ct).ConfigureAwait(false);
        var attrs  = await _v3.GetAttrAsync(handle, ct).ConfigureAwait(false);
        return NfsEntryAttributes.From(attrs);
    }

    /// <summary>
    /// Sets any combination of permissions, ownership, size, and timestamps.
    /// Only non-null fields in <paramref name="metadata"/> are sent — null fields
    /// are left unchanged. Wraps the NFS SETATTR procedure.
    ///
    /// Example — chmod 755:
    /// <code>
    ///   await client.SetMetadataAsync("/bin/myscript", NfsFileMetadata.Chmod(UnixMode.DefaultDirectory));
    /// </code>
    /// </summary>
    public async Task SetMetadataAsync(
        string path, NfsFileMetadata metadata, CancellationToken ct = default)
    {
        var handle = await ResolvePathAsync(path, ct).ConfigureAwait(false);

        NfsTime? ToNfsTime(DateTimeOffset? dt) => dt.HasValue
            ? new NfsTime((uint)dt.Value.ToUnixTimeSeconds(),
                          (uint)((dt.Value.ToUnixTimeMilliseconds() % 1000) * 1_000_000))
            : null;

        var sattr = new NfsSettableAttributes
        {
            Mode           = metadata.Mode.HasValue  ? (uint?)metadata.Mode.Value : null,
            Uid            = metadata.Owner?.Uid,
            Gid            = metadata.Owner?.Gid,
            Size           = metadata.Size,
            AccessTimeHow  = metadata.AccessTime.HasValue ? TimeHow.SetToClientTime : TimeHow.DontChange,
            AccessTime     = ToNfsTime(metadata.AccessTime),
            ModifyTimeHow  = metadata.ModifyTime.HasValue ? TimeHow.SetToClientTime : TimeHow.DontChange,
            ModifyTime     = ToNfsTime(metadata.ModifyTime),
        };
        await _v3.SetAttrAsync(handle, sattr, ct: ct).ConfigureAwait(false);
    }

    // ── Symbolic Links ────────────────────────────────────────────────────────

    /// <summary>
    /// Creates a symbolic link at <paramref name="linkPath"/> pointing to
    /// <paramref name="target"/>. The target is stored as-is — it may be absolute
    /// or relative to the directory containing the link.
    /// </summary>
    public async Task CreateSymlinkAsync(
        string linkPath,
        string target,
        UnixMode mode = UnixMode.DefaultFile,
        CancellationToken ct = default)
    {
        var (parent, name) = await ResolveParentAsync(linkPath, ct).ConfigureAwait(false);
        await _v3.SymLinkAsync(parent, name, target,
            new NfsSettableAttributes { Mode = (uint)mode }, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Reads the target of a symbolic link without following it.
    /// The returned path is exactly what the server stored.
    /// </summary>
    public async Task<string> ReadSymlinkAsync(string path, CancellationToken ct = default)
    {
        var handle = await ResolvePathAsync(path, ct).ConfigureAwait(false);
        return await _v3.ReadLinkAsync(handle, ct).ConfigureAwait(false);
    }

    // ── Hard Links ────────────────────────────────────────────────────────────

    /// <summary>
    /// Creates a hard link at <paramref name="linkPath"/> pointing to the same
    /// inode as <paramref name="existingFilePath"/>. Both paths must be within
    /// the same server export.
    /// </summary>
    public async Task CreateHardLinkAsync(
        string existingFilePath,
        string linkPath,
        CancellationToken ct = default)
    {
        var fileHandle     = await ResolvePathAsync(existingFilePath, ct).ConfigureAwait(false);
        var (parent, name) = await ResolveParentAsync(linkPath, ct).ConfigureAwait(false);
        await _v3.LinkAsync(fileHandle, parent, name, ct).ConfigureAwait(false);
    }

    // ── Access Check ──────────────────────────────────────────────────────────

    /// <summary>
    /// Checks what operations the current credential is permitted to perform on a
    /// path. The server evaluates the request against the file's mode bits and the
    /// uid/gid in the RPC credential.
    /// </summary>
    public async Task<NfsAccessFlags> CheckAccessAsync(
        string path,
        NfsAccessFlags requested = NfsAccessFlags.Read | NfsAccessFlags.Lookup |
                                   NfsAccessFlags.Modify | NfsAccessFlags.Extend |
                                   NfsAccessFlags.Delete | NfsAccessFlags.Execute,
        CancellationToken ct = default)
    {
        var handle = await ResolvePathAsync(path, ct).ConfigureAwait(false);
        var (_, granted) = await _v3.AccessAsync(handle, requested, ct).ConfigureAwait(false);
        return granted;
    }

    // ── File Info ─────────────────────────────────────────────────────────────

    /// <summary>Returns true if the path exists on the server.</summary>
    public async Task<bool> ExistsAsync(string path, CancellationToken ct = default)
    {
        try   { await ResolvePathAsync(path, ct).ConfigureAwait(false); return true; }
        catch (NfsException ex) when (ex.Status == NfsStatus.NoEntity)  { return false; }
    }

    // ── Delete ────────────────────────────────────────────────────────────────

    /// <summary>Deletes a file (not a directory).</summary>
    public async Task DeleteFileAsync(string path, CancellationToken ct = default)
    {
        var (p, n) = await ResolveParentAsync(path, ct).ConfigureAwait(false);
        await _v3.RemoveAsync(p, n, ct).ConfigureAwait(false);
    }

    /// <summary>Deletes an empty directory.</summary>
    public async Task DeleteDirectoryAsync(string path, CancellationToken ct = default)
    {
        var (p, n) = await ResolveParentAsync(path, ct).ConfigureAwait(false);
        await _v3.RmDirAsync(p, n, ct).ConfigureAwait(false);
    }

    /// <summary>Recursively deletes a directory and all its contents.</summary>
    public async Task DeleteDirectoryRecursiveAsync(string path, CancellationToken ct = default)
    {
        foreach (var entry in await ListDirectoryAsync(path, ct).ConfigureAwait(false))
        {
            var child = JoinPath(path, entry.Name);
            if (entry.IsDirectory)
                await DeleteDirectoryRecursiveAsync(child, ct).ConfigureAwait(false);
            else
                await DeleteFileAsync(child, ct).ConfigureAwait(false);
        }
        await DeleteDirectoryAsync(path, ct).ConfigureAwait(false);
    }

    // ── Move ──────────────────────────────────────────────────────────────────

    /// <summary>Renames or moves a file or directory.</summary>
    public async Task MoveAsync(string fromPath, string toPath, CancellationToken ct = default)
    {
        var (fp, fn) = await ResolveParentAsync(fromPath, ct).ConfigureAwait(false);
        var (tp, tn) = await ResolveParentAsync(toPath,   ct).ConfigureAwait(false);
        await _v3.RenameAsync(fp, fn, tp, tn, ct).ConfigureAwait(false);
    }

    // ── Server Info ───────────────────────────────────────────────────────────

    /// <summary>Returns disk space statistics for this mount.</summary>
    public async Task<NfsDiskInfo> GetDiskInfoAsync(CancellationToken ct = default)
    {
        var r = await _v3.FsStatAsync(RootHandle, ct).ConfigureAwait(false);
        return new NfsDiskInfo(r.TotalBytes, r.FreeBytes, r.AvailableBytes,
                               r.TotalFiles, r.FreeFiles, r.AvailableFiles);
    }

    /// <summary>Returns the list of exports available on the server.</summary>
    public Task<MountExportEntry[]> GetExportsAsync(CancellationToken ct = default)
        => _mount.GetExportsAsync(ct);

    // ── Low-Level Access ──────────────────────────────────────────────────────

    /// <summary>Direct access to the underlying NFS v3 client.</summary>
    public NfsV3Client RawClient => _v3;

    // ── Path Resolution ───────────────────────────────────────────────────────

    private async Task<NfsFileHandle> ResolvePathAsync(string path, CancellationToken ct)
    {
        var current = RootHandle;
        foreach (var seg in SplitPath(path))
            current = (await _v3.LookupAsync(current, seg, ct).ConfigureAwait(false)).Handle!;
        return current;
    }

    private async Task<(NfsFileHandle Parent, string Name)> ResolveParentAsync(
        string path, CancellationToken ct)
    {
        var segs = SplitPath(path);

        if (segs.Length == 0)
            throw new NfsException(NfsStatus.InvalidArgument,
                $"Path '{path}' has no filename component — cannot resolve parent.");

        var name = segs[^1];

        // segs[..^1] is empty for root-level paths like "/file.txt"; joining an
        // empty array produces "" which ResolvePathAsync correctly maps to RootHandle.
        var parentPath = string.Join("/", segs[..^1]);
        var parent     = await ResolvePathAsync(parentPath, ct).ConfigureAwait(false);
        return (parent, name);
    }

    // ── Helpers ───────────────────────────────────────────────────────────────

    private static string[] SplitPath(string path)
        => path.Split('/', StringSplitOptions.RemoveEmptyEntries);

    private static string JoinPath(string dir, string name)
        => dir.TrimEnd('/') + "/" + name;

    // ── Disposal ──────────────────────────────────────────────────────────────

    public async ValueTask DisposeAsync()
    {
        try
        {
            await _mount.UnmountAsync(_exportPath).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // UMNT is best-effort — the server will eventually time out the mount.
            // Log at debug so operators can see it without it being alarming.
            _logger.LogDebug(ex, "UMNT for {ExportPath} failed during dispose; server will expire the mount", _exportPath);
        }
        await _v3.DisposeAsync().ConfigureAwait(false);
        await _mount.DisposeAsync().ConfigureAwait(false);
    }
}

// ── Result Types ──────────────────────────────────────────────────────────────

/// <summary>A directory entry as returned by <see cref="NfsClient.ListDirectoryAsync"/>.</summary>
public sealed record NfsEntry(
    string             Name,
    ulong              FileId,
    NfsFileHandle?     Handle,
    NfsFileAttributes? Attributes)
{
    public bool  IsDirectory => Attributes?.IsDirectory ?? false;
    public bool  IsFile      => Attributes?.IsFile      ?? false;
    public bool  IsSymlink   => Attributes?.IsSymlink   ?? false;
    public ulong SizeBytes   => Attributes?.Size        ?? 0;
}

/// <summary>Disk space statistics returned by <see cref="NfsClient.GetDiskInfoAsync"/>.</summary>
public sealed record NfsDiskInfo(
    ulong TotalBytes, ulong FreeBytes, ulong AvailableBytes,
    ulong TotalFiles, ulong FreeFiles, ulong AvailableFiles)
{
    public ulong  UsedBytes   => TotalBytes - FreeBytes;
    public double UsedPercent => TotalBytes == 0 ? 0 : (double)UsedBytes / TotalBytes * 100.0;
}

/// <summary>
/// Full Unix file attributes as returned by <see cref="NfsClient.GetAttributesAsync"/>.
/// </summary>
public sealed record NfsEntryAttributes
{
    public UnixMode       Mode        { get; init; }
    public uint           Uid         { get; init; }
    public uint           Gid         { get; init; }
    public ulong          Size        { get; init; }
    public uint           LinkCount   { get; init; }
    public DateTimeOffset AccessTime  { get; init; }
    public DateTimeOffset ModifyTime  { get; init; }
    public DateTimeOffset ChangeTime  { get; init; }

    public bool IsDirectory => (Mode & UnixMode.Directory)    == UnixMode.Directory;
    public bool IsFile      => (Mode & UnixMode.RegularFile)  == UnixMode.RegularFile;
    public bool IsSymlink   => (Mode & UnixMode.SymbolicLink) == UnixMode.SymbolicLink;

    /// <summary>Permission bits only (strips the file type bits).</summary>
    public UnixMode Permissions => Mode.PermissionBits();

    /// <summary>ls-style permission string, e.g. "-rwxr-xr-x".</summary>
    public string PermissionString => Mode.ToSymbolicString();

    /// <summary>Octal permission string, e.g. "0755".</summary>
    public string OctalPermissions => Mode.ToOctalString();

    public static NfsEntryAttributes From(NfsFileAttributes a) => new()
    {
        Mode       = (UnixMode)a.Mode,
        Uid        = a.Uid,
        Gid        = a.Gid,
        Size       = a.Size,
        LinkCount  = a.NLink,
        AccessTime = DateTimeOffset.FromUnixTimeSeconds(a.AccessTime.Seconds)
                         .AddMicroseconds(a.AccessTime.NanoSeconds / 1000.0),
        ModifyTime = DateTimeOffset.FromUnixTimeSeconds(a.ModifyTime.Seconds)
                         .AddMicroseconds(a.ModifyTime.NanoSeconds / 1000.0),
        ChangeTime = DateTimeOffset.FromUnixTimeSeconds(a.ChangeTime.Seconds)
                         .AddMicroseconds(a.ChangeTime.NanoSeconds / 1000.0),
    };
}
