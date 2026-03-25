using NfsLibrary.Core.Rpc;
using NfsLibrary.Core.Xdr;

namespace NfsLibrary.Nfs.V3;

/// <summary>
/// Low-level NFS v3 client. Implements all 22 NFS procedures from RFC 1813
/// as strongly-typed async methods.
///
/// Prefer using the high-level <see cref="NfsLibrary.Facades.NfsClient"/> facade,
/// which adds mount/unmount lifecycle management and path-based navigation.
/// Use this class directly when you need fine-grained control over individual calls.
/// </summary>
public sealed class NfsV3Client : IAsyncDisposable
{
    private readonly RpcClient _rpc;

    // NFS v3: program 100003, version 3
    private const uint Program = 100003;
    private const uint Version = 3;

    public NfsV3Client(RpcClient rpc) => _rpc = rpc;

    /// <summary>Connects directly to an NFS server, bypassing the portmapper.</summary>
    public static async Task<NfsV3Client> ConnectAsync(
        string host,
        int port = 2049,
        OpaqueAuth? credentials = null,
        CancellationToken ct = default)
    {
        var rpc = await RpcClient.ConnectAsync(host, port, credentials, ct).ConfigureAwait(false);
        return new NfsV3Client(rpc);
    }

    // ── Procedure 0: NULL ─────────────────────────────────────────────────────

    /// <summary>
    /// Sends a NULL call to the server to verify connectivity.
    /// No arguments, no results — purely a ping.
    /// </summary>
    public Task NullAsync(CancellationToken ct = default)
        => _rpc.CallAsync(Program, Version, NfsV3Procedures.Null, _ => { }, ct);

    // ── Procedure 1: GETATTR ──────────────────────────────────────────────────

    /// <summary>
    /// Returns the current file attributes for the given file handle.
    /// Equivalent to stat(2) on the remote file.
    /// </summary>
    public async Task<NfsFileAttributes> GetAttrAsync(
        NfsFileHandle handle,
        CancellationToken ct = default)
    {
        var r = await CallAsync(NfsV3Procedures.GetAttr, w => handle.Write(w), ct)
                     .ConfigureAwait(false);

        var status = (NfsStatus)r.ReadUInt32();
        if (status != NfsStatus.Ok)
            throw new NfsException(status);

        return NfsFileAttributes.Read(r);
    }

    // ── Procedure 2: SETATTR ──────────────────────────────────────────────────

    /// <summary>
    /// Sets one or more attributes on the specified file.
    /// Only non-null fields in <paramref name="attrs"/> are changed.
    /// <paramref name="guardTime"/> enables optimistic concurrency: the call fails
    /// with NOT_SYNC if the server's ctime does not match.
    /// </summary>
    public async Task<WccData> SetAttrAsync(
        NfsFileHandle handle,
        NfsSettableAttributes attrs,
        NfsTime? guardTime = null,
        CancellationToken ct = default)
    {
        var r = await CallAsync(NfsV3Procedures.SetAttr, w =>
        {
            handle.Write(w);
            attrs.Write(w);
            // Guard ctime check (optional)
            if (guardTime.HasValue)
            {
                w.WriteBool(true);
                guardTime.Value.Write(w);
            }
            else
            {
                w.WriteBool(false);
            }
        }, ct).ConfigureAwait(false);

        var status = (NfsStatus)r.ReadUInt32();
        var wcc    = WccData.Read(r);

        if (status != NfsStatus.Ok)
            throw new NfsException(status);

        return wcc;
    }

    // ── Procedure 3: LOOKUP ───────────────────────────────────────────────────

    /// <summary>
    /// Looks up a name within a directory and returns the file handle and
    /// attributes for the named object and its parent directory.
    /// Equivalent to a single path component resolution.
    /// </summary>
    public async Task<LookupResult> LookupAsync(
        NfsFileHandle directoryHandle,
        string name,
        CancellationToken ct = default)
    {
        var r = await CallAsync(NfsV3Procedures.Lookup, w =>
        {
            directoryHandle.Write(w);
            w.WriteString(name);
        }, ct).ConfigureAwait(false);

        var status = (NfsStatus)r.ReadUInt32();

        if (status != NfsStatus.Ok)
        {
            // Even on error, the server may return directory post-op attributes
            var dirAttrs = r.ReadOptional(NfsFileAttributes.Read);
            throw new NfsException(status);
        }

        return new LookupResult(
            Status:              NfsStatus.Ok,
            Handle:              NfsFileHandle.Read(r),
            ObjectAttributes:    r.ReadOptional(NfsFileAttributes.Read),
            DirectoryAttributes: r.ReadOptional(NfsFileAttributes.Read));
    }

    // ── Procedure 4: ACCESS ───────────────────────────────────────────────────

    /// <summary>
    /// Checks access permissions for the authenticated user on the given file.
    /// Returns the subset of <paramref name="requested"/> flags that are permitted.
    /// </summary>
    public async Task<(NfsFileAttributes? Attrs, NfsAccessFlags Granted)> AccessAsync(
        NfsFileHandle handle,
        NfsAccessFlags requested,
        CancellationToken ct = default)
    {
        var r = await CallAsync(NfsV3Procedures.Access, w =>
        {
            handle.Write(w);
            w.WriteUInt32((uint)requested);
        }, ct).ConfigureAwait(false);

        var status = (NfsStatus)r.ReadUInt32();
        var attrs  = r.ReadOptional(NfsFileAttributes.Read);

        if (status != NfsStatus.Ok)
            throw new NfsException(status);

        return (attrs, (NfsAccessFlags)r.ReadUInt32());
    }

    // ── Procedure 5: READLINK ─────────────────────────────────────────────────

    /// <summary>
    /// Reads the target path from a symbolic link. The handle must refer to a symlink.
    /// </summary>
    public async Task<string> ReadLinkAsync(
        NfsFileHandle handle,
        CancellationToken ct = default)
    {
        var r = await CallAsync(NfsV3Procedures.ReadLink, w => handle.Write(w), ct)
                     .ConfigureAwait(false);

        var status = (NfsStatus)r.ReadUInt32();
        var attrs  = r.ReadOptional(NfsFileAttributes.Read);

        if (status != NfsStatus.Ok)
            throw new NfsException(status);

        return r.ReadString();
    }

    // ── Procedure 6: READ ─────────────────────────────────────────────────────

    /// <summary>
    /// Reads up to <paramref name="count"/> bytes from a file starting at <paramref name="offset"/>.
    /// NFS servers may return fewer bytes than requested (a "short read") even before EOF;
    /// callers should loop until <see cref="ReadResult.Eof"/> is true or needed bytes are gathered.
    /// </summary>
    public async Task<ReadResult> ReadAsync(
        NfsFileHandle handle,
        ulong offset,
        uint count,
        CancellationToken ct = default)
    {
        var r = await CallAsync(NfsV3Procedures.Read, w =>
        {
            handle.Write(w);
            w.WriteUInt64(offset);
            w.WriteUInt32(count);
        }, ct).ConfigureAwait(false);

        var status = (NfsStatus)r.ReadUInt32();
        var attrs  = r.ReadOptional(NfsFileAttributes.Read);

        if (status != NfsStatus.Ok)
            throw new NfsException(status);

        var readCount = r.ReadUInt32();
        var eof       = r.ReadBool();
        var data      = r.ReadOpaqueVariable();

        return new ReadResult(NfsStatus.Ok, attrs, readCount, eof, data);
    }

    // ── Procedure 7: WRITE ────────────────────────────────────────────────────

    /// <summary>
    /// Writes <paramref name="data"/> to a file at <paramref name="offset"/>.
    /// <paramref name="stability"/> controls whether the write must be committed to
    /// stable storage before the server replies.
    /// </summary>
    public async Task<WriteResult> WriteAsync(
        NfsFileHandle handle,
        ulong offset,
        byte[] data,
        WriteStability stability = WriteStability.FileSync,
        CancellationToken ct = default)
    {
        var r = await CallAsync(NfsV3Procedures.Write, w =>
        {
            handle.Write(w);
            w.WriteUInt64(offset);
            w.WriteUInt32((uint)data.Length);
            w.WriteUInt32((uint)stability);
            w.WriteOpaqueVariable(data);
        }, ct).ConfigureAwait(false);

        var status = (NfsStatus)r.ReadUInt32();
        var wcc    = WccData.Read(r);

        if (status != NfsStatus.Ok)
            throw new NfsException(status);

        var count     = r.ReadUInt32();
        var committed = (WriteStability)r.ReadUInt32();
        var verifier  = r.ReadUInt64(); // write verifier (for UNSTABLE write verification)

        return new WriteResult(NfsStatus.Ok, wcc, count, committed, verifier);
    }

    // ── Procedure 8: CREATE ───────────────────────────────────────────────────

    /// <summary>
    /// Creates a new file in the given directory.
    /// Use <see cref="CreateMode.Guarded"/> to prevent overwriting an existing file.
    /// Use <see cref="CreateMode.Exclusive"/> for idempotent creation (retry-safe).
    /// </summary>
    public async Task<CreateResult> CreateAsync(
        NfsFileHandle directoryHandle,
        string name,
        CreateMode mode,
        NfsSettableAttributes attrs,
        ulong exclusiveVerifier = 0,
        CancellationToken ct = default)
    {
        var r = await CallAsync(NfsV3Procedures.Create, w =>
        {
            directoryHandle.Write(w);
            w.WriteString(name);
            w.WriteUInt32((uint)mode);

            if (mode == CreateMode.Exclusive)
            {
                // Exclusive mode uses a 64-bit verifier instead of attributes
                w.WriteUInt64(exclusiveVerifier);
            }
            else
            {
                attrs.Write(w);
            }
        }, ct).ConfigureAwait(false);

        var status = (NfsStatus)r.ReadUInt32();
        var handle = r.ReadOptional(NfsFileHandle.Read);
        var objAttrs = r.ReadOptional(NfsFileAttributes.Read);
        var dirWcc   = WccData.Read(r);

        if (status != NfsStatus.Ok)
            throw new NfsException(status);

        return new CreateResult(NfsStatus.Ok, handle, objAttrs, dirWcc);
    }

    // ── Procedure 9: MKDIR ────────────────────────────────────────────────────

    /// <summary>Creates a new directory within the given parent directory.</summary>
    public async Task<LookupDirResult> MkDirAsync(
        NfsFileHandle parentHandle,
        string name,
        NfsSettableAttributes attrs,
        CancellationToken ct = default)
    {
        var r = await CallAsync(NfsV3Procedures.MkDir, w =>
        {
            parentHandle.Write(w);
            w.WriteString(name);
            attrs.Write(w);
        }, ct).ConfigureAwait(false);

        var status   = (NfsStatus)r.ReadUInt32();
        var handle   = r.ReadOptional(NfsFileHandle.Read);
        var objAttrs = r.ReadOptional(NfsFileAttributes.Read);
        var dirWcc   = WccData.Read(r);

        if (status != NfsStatus.Ok)
            throw new NfsException(status);

        return new LookupDirResult(NfsStatus.Ok, handle, objAttrs, dirWcc);
    }

    // ── Procedure 10: SYMLINK ─────────────────────────────────────────────────

    /// <summary>Creates a symbolic link in the given directory.</summary>
    public async Task<LookupDirResult> SymLinkAsync(
        NfsFileHandle parentHandle,
        string linkName,
        string target,
        NfsSettableAttributes attrs,
        CancellationToken ct = default)
    {
        var r = await CallAsync(NfsV3Procedures.SymLink, w =>
        {
            parentHandle.Write(w);
            w.WriteString(linkName);
            attrs.Write(w);
            w.WriteString(target);
        }, ct).ConfigureAwait(false);

        var status   = (NfsStatus)r.ReadUInt32();
        var handle   = r.ReadOptional(NfsFileHandle.Read);
        var objAttrs = r.ReadOptional(NfsFileAttributes.Read);
        var dirWcc   = WccData.Read(r);

        if (status != NfsStatus.Ok)
            throw new NfsException(status);

        return new LookupDirResult(NfsStatus.Ok, handle, objAttrs, dirWcc);
    }

    // ── Procedure 11: MKNOD ───────────────────────────────────────────────────

    /// <summary>
    /// Creates a special device node (block device, character device, socket, or FIFO)
    /// in the given directory. Most servers restrict this to the root user.
    /// </summary>
    public async Task<LookupDirResult> MkNodAsync(
        NfsFileHandle parentHandle,
        string name,
        NfsFileType type,
        NfsSettableAttributes attrs,
        uint rdevMajor = 0,
        uint rdevMinor = 0,
        CancellationToken ct = default)
    {
        var r = await CallAsync(NfsV3Procedures.MkNod, w =>
        {
            parentHandle.Write(w);
            w.WriteString(name);
            w.WriteUInt32((uint)type);

            if (type == NfsFileType.CharDevice || type == NfsFileType.BlockDevice)
            {
                attrs.Write(w);
                w.WriteUInt32(rdevMajor);
                w.WriteUInt32(rdevMinor);
            }
            else if (type == NfsFileType.Socket || type == NfsFileType.Fifo)
            {
                attrs.Write(w);
            }
        }, ct).ConfigureAwait(false);

        var status   = (NfsStatus)r.ReadUInt32();
        var handle   = r.ReadOptional(NfsFileHandle.Read);
        var objAttrs = r.ReadOptional(NfsFileAttributes.Read);
        var dirWcc   = WccData.Read(r);

        if (status != NfsStatus.Ok)
            throw new NfsException(status);

        return new LookupDirResult(NfsStatus.Ok, handle, objAttrs, dirWcc);
    }

    // ── Procedure 12: REMOVE ──────────────────────────────────────────────────

    /// <summary>Removes a file from a directory. The file must not be a directory.</summary>
    public async Task<WccData> RemoveAsync(
        NfsFileHandle directoryHandle,
        string name,
        CancellationToken ct = default)
    {
        var r = await CallAsync(NfsV3Procedures.Remove, w =>
        {
            directoryHandle.Write(w);
            w.WriteString(name);
        }, ct).ConfigureAwait(false);

        var status = (NfsStatus)r.ReadUInt32();
        var wcc    = WccData.Read(r);

        if (status != NfsStatus.Ok)
            throw new NfsException(status);

        return wcc;
    }

    // ── Procedure 13: RMDIR ───────────────────────────────────────────────────

    /// <summary>Removes an empty directory. Fails with DIRECTORY_NOT_EMPTY if non-empty.</summary>
    public async Task<WccData> RmDirAsync(
        NfsFileHandle parentHandle,
        string name,
        CancellationToken ct = default)
    {
        var r = await CallAsync(NfsV3Procedures.RmDir, w =>
        {
            parentHandle.Write(w);
            w.WriteString(name);
        }, ct).ConfigureAwait(false);

        var status = (NfsStatus)r.ReadUInt32();
        var wcc    = WccData.Read(r);

        if (status != NfsStatus.Ok)
            throw new NfsException(status);

        return wcc;
    }

    // ── Procedure 14: RENAME ─────────────────────────────────────────────────

    /// <summary>
    /// Renames (moves) a file or directory.  Source and destination may be in
    /// different directories, but must be on the same file system.
    /// </summary>
    public async Task<(WccData FromWcc, WccData ToWcc)> RenameAsync(
        NfsFileHandle fromDir, string fromName,
        NfsFileHandle toDir,   string toName,
        CancellationToken ct = default)
    {
        var r = await CallAsync(NfsV3Procedures.Rename, w =>
        {
            fromDir.Write(w); w.WriteString(fromName);
            toDir.Write(w);   w.WriteString(toName);
        }, ct).ConfigureAwait(false);

        var status  = (NfsStatus)r.ReadUInt32();
        var fromWcc = WccData.Read(r);
        var toWcc   = WccData.Read(r);

        if (status != NfsStatus.Ok)
            throw new NfsException(status);

        return (fromWcc, toWcc);
    }

    // ── Procedure 15: LINK ───────────────────────────────────────────────────

    /// <summary>
    /// Creates a hard link named <paramref name="linkName"/> inside <paramref name="parentDir"/>
    /// pointing to the same inode as <paramref name="fileHandle"/>.
    /// Both handles must refer to objects on the same server file system.
    /// </summary>
    public async Task<(NfsFileAttributes? FileAttrs, WccData ParentWcc)> LinkAsync(
        NfsFileHandle fileHandle,
        NfsFileHandle parentDir,
        string linkName,
        CancellationToken ct = default)
    {
        var r = await CallAsync(NfsV3Procedures.Link, w =>
        {
            fileHandle.Write(w);
            parentDir.Write(w);
            w.WriteString(linkName);
        }, ct).ConfigureAwait(false);

        var status    = (NfsStatus)r.ReadUInt32();
        var fileAttrs = r.ReadOptional(NfsFileAttributes.Read); // post_op_attr
        var parentWcc = WccData.Read(r);                        // wcc_data

        if (status != NfsStatus.Ok)
            throw new NfsException(status);

        return (fileAttrs, parentWcc);
    }

    // ── Procedure 16: READDIR ─────────────────────────────────────────────────

    /// <summary>
    /// Reads a chunk of directory entries.
    /// Pass <paramref name="cookie"/>=0 and <paramref name="cookieVerifier"/>=0 for the first call.
    /// Subsequent calls pass the last <see cref="NfsDirEntry.Cookie"/> and the returned verifier.
    /// Continue calling until <see cref="ReadDirResult.Eof"/> is true.
    /// </summary>
    public async Task<ReadDirResult> ReadDirAsync(
        NfsFileHandle directoryHandle,
        ulong cookie,
        ulong cookieVerifier,
        uint count = 4096,
        CancellationToken ct = default)
    {
        var r = await CallAsync(NfsV3Procedures.ReadDir, w =>
        {
            directoryHandle.Write(w);
            w.WriteUInt64(cookie);
            w.WriteUInt64(cookieVerifier);
            w.WriteUInt32(count);
        }, ct).ConfigureAwait(false);

        var status = (NfsStatus)r.ReadUInt32();
        var attrs  = r.ReadOptional(NfsFileAttributes.Read);

        if (status != NfsStatus.Ok)
            throw new NfsException(status);

        var verifier = r.ReadUInt64();
        var entries  = ReadDirEntries(r).ToArray(); // eager: must consume list before reading eof
        var eof      = r.ReadBool();

        return new ReadDirResult(NfsStatus.Ok, attrs, verifier, entries, eof);
    }

    // ── Procedure 17: READDIRPLUS ─────────────────────────────────────────────

    /// <summary>
    /// Like READDIR but returns full attributes and file handles for each entry,
    /// saving a round-trip per entry compared to READDIR + LOOKUP.
    /// <paramref name="maxCount"/> is the total reply size limit in bytes.
    /// </summary>
    public async Task<ReadDirPlusResult> ReadDirPlusAsync(
        NfsFileHandle directoryHandle,
        ulong cookie,
        ulong cookieVerifier,
        uint dirCount  = 4096,  // size limit for just name/cookie data
        uint maxCount  = 32768, // size limit for the entire reply including attributes
        CancellationToken ct = default)
    {
        var r = await CallAsync(NfsV3Procedures.ReadDirPlus, w =>
        {
            directoryHandle.Write(w);
            w.WriteUInt64(cookie);
            w.WriteUInt64(cookieVerifier);
            w.WriteUInt32(dirCount);
            w.WriteUInt32(maxCount);
        }, ct).ConfigureAwait(false);

        var status = (NfsStatus)r.ReadUInt32();
        var attrs  = r.ReadOptional(NfsFileAttributes.Read);

        if (status != NfsStatus.Ok)
            throw new NfsException(status);

        var verifier = r.ReadUInt64();
        var entries  = ReadDirPlusEntries(r).ToArray(); // eager: must consume list before reading eof
        var eof      = r.ReadBool();

        return new ReadDirPlusResult(NfsStatus.Ok, attrs, verifier, entries, eof);
    }

    // ── Procedure 18: FSSTAT ──────────────────────────────────────────────────

    /// <summary>
    /// Returns dynamic file system statistics (free space, inode counts).
    /// Equivalent to statfs(2) / statvfs(2).
    /// </summary>
    public async Task<FsStatResult> FsStatAsync(
        NfsFileHandle handle,
        CancellationToken ct = default)
    {
        var r = await CallAsync(NfsV3Procedures.FsStat, w => handle.Write(w), ct)
                     .ConfigureAwait(false);

        var status = (NfsStatus)r.ReadUInt32();
        var attrs  = r.ReadOptional(NfsFileAttributes.Read);

        if (status != NfsStatus.Ok)
            throw new NfsException(status);

        return new FsStatResult(
            Status:           NfsStatus.Ok,
            Attributes:       attrs,
            TotalBytes:       r.ReadUInt64(),
            FreeBytes:        r.ReadUInt64(),
            AvailableBytes:   r.ReadUInt64(),
            TotalFiles:       r.ReadUInt64(),
            FreeFiles:        r.ReadUInt64(),
            AvailableFiles:   r.ReadUInt64(),
            InvariantSeconds: r.ReadUInt32());
    }

    // ── Procedure 19: FSINFO ──────────────────────────────────────────────────

    /// <summary>
    /// Returns static filesystem information including maximum read/write sizes,
    /// preferred transfer sizes, and filesystem capabilities.
    /// </summary>
    public async Task<FsInfoResult> FsInfoAsync(
        NfsFileHandle handle,
        CancellationToken ct = default)
    {
        var r = await CallAsync(NfsV3Procedures.FsInfo, w => handle.Write(w), ct)
                     .ConfigureAwait(false);

        var status = (NfsStatus)r.ReadUInt32();
        var attrs  = r.ReadOptional(NfsFileAttributes.Read);

        if (status != NfsStatus.Ok)
            throw new NfsException(status);

        return new FsInfoResult(
            Status:       NfsStatus.Ok,
            Attributes:   attrs,
            RtMax:        r.ReadUInt32(),
            RtPref:       r.ReadUInt32(),
            RtMult:       r.ReadUInt32(),
            WtMax:        r.ReadUInt32(),
            WtPref:       r.ReadUInt32(),
            WtMult:       r.ReadUInt32(),
            DtPref:       r.ReadUInt32(),
            MaxFileSize:  r.ReadUInt64(),
            TimeDelta:    NfsTime.Read(r),
            Properties:   r.ReadUInt32());
    }

    // ── Procedure 20: PATHCONF ──────────────────────────────────────────────────

    /// <summary>
    /// Returns POSIX pathconf(2) information for the filesystem containing
    /// the given file handle. Includes max link count, max name length,
    /// and behavior flags (case sensitivity, chown restrictions, etc.).
    /// </summary>
    public async Task<PathConfResult> PathConfAsync(
        NfsFileHandle handle,
        CancellationToken ct = default)
    {
        var r = await CallAsync(NfsV3Procedures.PathConf, w => handle.Write(w), ct)
                     .ConfigureAwait(false);

        var status = (NfsStatus)r.ReadUInt32();
        var attrs  = r.ReadOptional(NfsFileAttributes.Read);

        if (status != NfsStatus.Ok)
            throw new NfsException(status);

        return new PathConfResult(
            Status:          NfsStatus.Ok,
            Attributes:      attrs,
            LinkMax:         r.ReadUInt32(),
            NameMax:         r.ReadUInt32(),
            NoTrunc:         r.ReadBool(),
            ChownRestricted: r.ReadBool(),
            CaseInsensitive: r.ReadBool(),
            CasePreserving:  r.ReadBool());
    }

    // ── Procedure 21: COMMIT ──────────────────────────────────────────────────

    /// <summary>
    /// Flushes unstable writes to stable storage on the server.
    /// Should be called after a sequence of UNSTABLE writes to ensure durability.
    /// </summary>
    public async Task<(WccData Wcc, ulong Verifier)> CommitAsync(
        NfsFileHandle handle,
        ulong offset,
        uint count,
        CancellationToken ct = default)
    {
        var r = await CallAsync(NfsV3Procedures.Commit, w =>
        {
            handle.Write(w);
            w.WriteUInt64(offset);
            w.WriteUInt32(count);
        }, ct).ConfigureAwait(false);

        var status   = (NfsStatus)r.ReadUInt32();
        var wcc      = WccData.Read(r);

        if (status != NfsStatus.Ok)
            throw new NfsException(status);

        var verifier = r.ReadUInt64();
        return (wcc, verifier);
    }

    // ── Helpers ───────────────────────────────────────────────────────────────

    private Task<XdrReader> CallAsync(uint procedure, Action<XdrWriter> writeArgs, CancellationToken ct)
        => _rpc.CallAsync(Program, Version, procedure, writeArgs, ct);

    /// <summary>
    /// Decodes the linked-list of directory entries in a READDIR reply.
    /// Wire format: [value-follows bool][entry][value-follows bool][entry]...[0]
    /// The final bool=false terminates the list; the next bool is the EOF indicator.
    /// </summary>
    private static IEnumerable<NfsDirEntry> ReadDirEntries(XdrReader r)
    {
        // The reply encodes entries as a singly-linked list with a "value follows" discriminant.
        while (r.ReadBool()) // true = another entry follows
        {
            var fileId = r.ReadUInt64();
            var name   = r.ReadString();
            var cookie = r.ReadUInt64();
            yield return new NfsDirEntry(fileId, name, cookie);
        }
    }

    private static IEnumerable<NfsDirEntryPlus> ReadDirPlusEntries(XdrReader r)
    {
        while (r.ReadBool())
        {
            var fileId = r.ReadUInt64();
            var name   = r.ReadString();
            var cookie = r.ReadUInt64();
            var attrs  = r.ReadOptional(NfsFileAttributes.Read);
            var handle = r.ReadOptional(NfsFileHandle.Read);
            yield return new NfsDirEntryPlus(fileId, name, cookie, attrs, handle);
        }
    }

    public ValueTask DisposeAsync() => _rpc.DisposeAsync();
}
