using NfsLibrary.Core.Rpc;
using NfsLibrary.Nfs.V3;

namespace NfsLibrary.Abstractions;

/// <summary>
/// The server-side file system provider interface.
/// Implement this interface to back an <see cref="NfsLibrary.Facades.NfsServer"/>
/// with any storage layer — local disk, in-memory, database, cloud storage, etc.
///
/// All methods should throw <see cref="NfsException"/> with the appropriate
/// <see cref="NfsStatus"/> to return NFS error codes to the client.
/// Do not return null file handles or attributes on success — throw instead.
///
/// Thread-safety: all methods may be called concurrently from multiple threads.
/// </summary>
public interface INfsFileSystemProvider
{
    // ── Attribute Queries ─────────────────────────────────────────────────────

    /// <summary>Returns current attributes for the file identified by <paramref name="handle"/>.</summary>
    Task<NfsFileAttributes> GetAttributesAsync(NfsFileHandle handle, CancellationToken ct = default);

    /// <summary>
    /// Updates attributes on a file. Only non-null fields in <paramref name="attrs"/> are modified.
    /// If <paramref name="guardCtime"/> is set, reject the update if server ctime ≠ guard value.
    /// Returns WCC (before + after) attributes.
    /// </summary>
    Task<WccData> SetAttributesAsync(NfsFileHandle handle, NfsSettableAttributes attrs,
        NfsTime? guardCtime = null, CancellationToken ct = default);

    // ── Name Resolution ───────────────────────────────────────────────────────

    /// <summary>
    /// Resolves <paramref name="name"/> within <paramref name="directoryHandle"/>
    /// and returns the handle and attributes for the found object, plus directory attributes.
    /// Throw <see cref="NfsException"/> with <see cref="NfsStatus.NoEntity"/> if not found.
    /// </summary>
    Task<LookupResult> LookupAsync(NfsFileHandle directoryHandle, string name,
        CancellationToken ct = default);

    /// <summary>
    /// Checks which of the requested access rights the caller has on <paramref name="handle"/>.
    /// Returns the subset of <paramref name="requested"/> that are granted.
    /// <paramref name="caller"/> carries the uid/gid from the RPC credential — implementations
    /// should evaluate this against the file's mode bits. Pass <see cref="UnixCredential.Anonymous"/>
    /// when no credential is available.
    /// </summary>
    Task<(NfsFileAttributes? Attrs, NfsAccessFlags Granted)> CheckAccessAsync(
        NfsFileHandle handle, NfsAccessFlags requested,
        UnixCredential? caller = null, CancellationToken ct = default);

    // ── File Data ─────────────────────────────────────────────────────────────

    /// <summary>
    /// Reads up to <paramref name="count"/> bytes from <paramref name="offset"/> within the file.
    /// May return fewer bytes (short read) — clients retry until EOF.
    /// </summary>
    Task<ReadResult> ReadAsync(NfsFileHandle handle, ulong offset, uint count,
        CancellationToken ct = default);

    /// <summary>
    /// Writes <paramref name="data"/> to the file at <paramref name="offset"/>.
    /// <paramref name="stability"/> indicates how durable the write must be before replying.
    /// </summary>
    Task<WriteResult> WriteAsync(NfsFileHandle handle, ulong offset, byte[] data,
        WriteStability stability, CancellationToken ct = default);

    // ── Directory Operations ──────────────────────────────────────────────────

    /// <summary>Creates a new file in <paramref name="directoryHandle"/>.</summary>
    Task<CreateResult> CreateAsync(NfsFileHandle directoryHandle, string name,
        CreateMode mode, NfsSettableAttributes attrs, ulong exclusiveVerifier = 0,
        CancellationToken ct = default);

    /// <summary>Creates a new directory within <paramref name="parentHandle"/>.</summary>
    Task<LookupDirResult> MkDirAsync(NfsFileHandle parentHandle, string name,
        NfsSettableAttributes attrs, CancellationToken ct = default);

    /// <summary>Creates a symbolic link pointing to <paramref name="target"/>.</summary>
    Task<LookupDirResult> SymLinkAsync(NfsFileHandle parentHandle, string linkName,
        string target, NfsSettableAttributes attrs, CancellationToken ct = default);

    /// <summary>Reads the target of a symbolic link.</summary>
    Task<(NfsFileAttributes? Attrs, string Target)> ReadLinkAsync(NfsFileHandle handle,
        CancellationToken ct = default);

    /// <summary>Creates a hard link named <paramref name="linkName"/> in <paramref name="parentHandle"/> pointing to <paramref name="fileHandle"/>.</summary>
    Task<(NfsFileAttributes? FileAttrs, WccData ParentWcc)> LinkAsync(
        NfsFileHandle fileHandle, NfsFileHandle parentHandle, string linkName,
        CancellationToken ct = default);

    /// <summary>
    /// Creates a special device node (block/char device, socket, or FIFO).
    /// Implementations that do not support device creation should throw
    /// <see cref="NfsException"/> with <see cref="NfsStatus.NotSupported"/>.
    /// </summary>
    Task<LookupDirResult> MkNodAsync(NfsFileHandle parentHandle, string name,
        NfsFileType type, NfsSettableAttributes attrs,
        uint rdevMajor = 0, uint rdevMinor = 0,
        CancellationToken ct = default);

    // ── Removal & Rename ──────────────────────────────────────────────────────

    /// <summary>Removes a file (not a directory) from <paramref name="directoryHandle"/>.</summary>
    Task<WccData> RemoveAsync(NfsFileHandle directoryHandle, string name,
        CancellationToken ct = default);

    /// <summary>Removes an empty directory from <paramref name="parentHandle"/>.</summary>
    Task<WccData> RmDirAsync(NfsFileHandle parentHandle, string name,
        CancellationToken ct = default);

    /// <summary>Renames/moves a file or directory.</summary>
    Task<(WccData FromWcc, WccData ToWcc)> RenameAsync(
        NfsFileHandle fromDir, string fromName,
        NfsFileHandle toDir,   string toName,
        CancellationToken ct = default);

    // ── Directory Listing ─────────────────────────────────────────────────────

    /// <summary>Returns a page of directory entries. Pass cookie=0 for the first page.</summary>
    Task<ReadDirResult> ReadDirAsync(NfsFileHandle directoryHandle, ulong cookie,
        ulong cookieVerifier, uint count, CancellationToken ct = default);

    /// <summary>
    /// Like ReadDir but also returns attributes and file handles per entry,
    /// enabling the client to avoid a LOOKUP per entry.
    /// </summary>
    Task<ReadDirPlusResult> ReadDirPlusAsync(NfsFileHandle directoryHandle, ulong cookie,
        ulong cookieVerifier, uint dirCount, uint maxCount, CancellationToken ct = default);

    // ── File System Info ──────────────────────────────────────────────────────

    /// <summary>Returns dynamic statistics (free space, inode counts).</summary>
    Task<FsStatResult> GetFsStatAsync(NfsFileHandle handle, CancellationToken ct = default);

    /// <summary>Returns static file system capabilities and limits.</summary>
    Task<FsInfoResult> GetFsInfoAsync(NfsFileHandle handle, CancellationToken ct = default);

    /// <summary>Returns POSIX pathconf(2) values for the filesystem containing <paramref name="handle"/>.</summary>
    Task<PathConfResult> GetPathConfAsync(NfsFileHandle handle, CancellationToken ct = default);

    // ── Commit ────────────────────────────────────────────────────────────────

    /// <summary>
    /// Commits previously UNSTABLE writes to stable storage.
    /// Returns the write verifier (must match the one returned by the original writes).
    /// </summary>
    Task<(WccData Wcc, ulong Verifier)> CommitAsync(NfsFileHandle handle,
        ulong offset, uint count, CancellationToken ct = default);

    // ── Root Handle ───────────────────────────────────────────────────────────

    /// <summary>
    /// Returns the root file handle for the given export path.
    /// Called by the mount server when a client mounts this provider.
    /// Throw <see cref="NfsException"/> with <see cref="NfsStatus.AccessDenied"/>
    /// if the path is not exported.
    /// </summary>
    Task<NfsFileHandle> GetRootHandleAsync(string exportPath, CancellationToken ct = default);

    /// <summary>Returns all export paths this provider exposes.</summary>
    Task<IReadOnlyList<string>> GetExportsAsync(CancellationToken ct = default);
}
