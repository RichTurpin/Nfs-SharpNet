using NfsLibrary.Abstractions;
using NfsLibrary.Core.Rpc;
using NfsLibrary.Nfs.V3;

namespace NfsLibrary.Facades;

/// <summary>
/// Attribute queries and file-system info procedures:
/// GETATTR, SETATTR, LOOKUP, ACCESS, READLINK, FSSTAT, FSINFO, PATHCONF, COMMIT.
/// </summary>
public sealed partial class LocalFileSystemProvider
{
    public Task<NfsFileAttributes> GetAttributesAsync(NfsFileHandle handle, CancellationToken ct = default)
    {
        var path = ResolvePath(handle);
        return Task.FromResult(GetAttrs(path));
    }

    public Task<WccData> SetAttributesAsync(NfsFileHandle handle, NfsSettableAttributes attrs,
        NfsTime? guardCtime = null, CancellationToken ct = default)
    {
        var path   = ResolvePath(handle);
        var before = TryGetWccAttr(path);

        // Apply settable attributes
        if (attrs.Mode.HasValue)
        {
            // File permissions — only supported on Unix; skip on Windows
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(path, (UnixFileMode)(attrs.Mode.Value & 0x0FFFu));
        }
        TryChown(path, attrs.Uid, attrs.Gid);
        if (attrs.Size.HasValue && File.Exists(path))
        {
            using var fs = File.Open(path, FileMode.Open, FileAccess.Write);
            fs.SetLength((long)attrs.Size.Value);
        }
        if (attrs.AccessTime.HasValue || attrs.ModifyTime.HasValue)
        {
            var info = new FileInfo(path);
            if (attrs.AccessTime.HasValue)
                info.LastAccessTimeUtc = attrs.AccessTime.Value.ToDateTimeOffset().UtcDateTime;
            if (attrs.ModifyTime.HasValue)
                info.LastWriteTimeUtc = attrs.ModifyTime.Value.ToDateTimeOffset().UtcDateTime;
        }

        return Task.FromResult(new WccData { Before = before, After = GetAttrs(path) });
    }

    public Task<LookupResult> LookupAsync(NfsFileHandle directoryHandle, string name,
        CancellationToken ct = default)
    {
        var dirPath = ResolvePath(directoryHandle);
        var objPath = SafeCombine(dirPath, name);

        if (!Exists(objPath))
            throw new NfsException(NfsStatus.NoEntity);

        return Task.FromResult(new LookupResult(
            Status:              NfsStatus.Ok,
            Handle:              CreateHandleForPath(objPath),
            ObjectAttributes:    GetAttrs(objPath),
            DirectoryAttributes: GetAttrs(dirPath)));
    }

    public Task<(NfsFileAttributes? Attrs, NfsAccessFlags Granted)> CheckAccessAsync(
        NfsFileHandle handle, NfsAccessFlags requested,
        UnixCredential? caller = null, CancellationToken ct = default)
    {
        var path  = ResolvePath(handle);
        var attrs = GetAttrs(path);
        caller  ??= UnixCredential.Anonymous;

        var granted = EvaluateAccess((uint)attrs.Mode, attrs.Uid, attrs.Gid, caller, requested);
        return Task.FromResult<(NfsFileAttributes?, NfsAccessFlags)>((attrs, granted));
    }

    /// <summary>
    /// Evaluates POSIX permission bits against a caller credential.
    ///
    /// Algorithm (mirrors the Linux kernel's inode_permission logic):
    ///   1. uid == 0 (root) → grant everything except EXECUTE on files without any +x bit
    ///   2. caller uid == file uid  → apply owner (u) bits
    ///   3. caller gid matches file gid (primary or supplemental) → apply group (g) bits
    ///   4. otherwise → apply other (o) bits
    ///
    /// NFS ACCESS flags map to permission bits as follows:
    ///   Read    → r bit  (directories: list entries)
    ///   Lookup  → x bit  (directories: traverse / enter)
    ///   Modify  → w bit  (files: write; directories: add/remove entries)
    ///   Extend  → w bit  (files: append; directories: add entries)
    ///   Delete  → w+x on parent, but here we check w on the directory itself
    ///   Execute → x bit  (files only)
    /// </summary>
    private static NfsAccessFlags EvaluateAccess(
        uint mode, uint fileUid, uint fileGid,
        UnixCredential caller, NfsAccessFlags requested)
    {
        // Determine which 3-bit rwx triplet applies to this caller
        uint rwx;
        if (caller.Uid == 0)
        {
            // Root: grant r+w always; grant x only if any x bit is set in the mode
            var anyX = (mode & 0b001_001_001u) != 0;
            rwx = anyX ? 0b111u : 0b110u;
        }
        else if (caller.Uid == fileUid)
        {
            rwx = (mode >> 6) & 0b111u; // owner bits
        }
        else if (caller.HasGid(fileGid))
        {
            rwx = (mode >> 3) & 0b111u; // group bits
        }
        else
        {
            rwx = mode & 0b111u;         // other bits
        }

        bool canRead  = (rwx & 0b100u) != 0;
        bool canWrite = (rwx & 0b010u) != 0;
        bool canExec  = (rwx & 0b001u) != 0;

        var granted = NfsAccessFlags.Read    .If(canRead  && requested.HasFlag(NfsAccessFlags.Read))
                    | NfsAccessFlags.Lookup  .If(canExec  && requested.HasFlag(NfsAccessFlags.Lookup))
                    | NfsAccessFlags.Modify  .If(canWrite && requested.HasFlag(NfsAccessFlags.Modify))
                    | NfsAccessFlags.Extend  .If(canWrite && requested.HasFlag(NfsAccessFlags.Extend))
                    | NfsAccessFlags.Delete  .If(canWrite && requested.HasFlag(NfsAccessFlags.Delete))
                    | NfsAccessFlags.Execute .If(canExec  && requested.HasFlag(NfsAccessFlags.Execute));

        return granted;
    }

    public Task<(NfsFileAttributes? Attrs, string Target)> ReadLinkAsync(
        NfsFileHandle handle, CancellationToken ct = default)
    {
        var path   = ResolvePath(handle);
        // FileInfo.LinkTarget returns the raw target string as stored on disk (relative or absolute),
        // whereas File.ResolveLinkTarget(...).FullName always returns an absolute path.
        var target = new FileInfo(path).LinkTarget
                     ?? throw new NfsException(NfsStatus.InvalidArgument, "Not a symlink.");
        return Task.FromResult<(NfsFileAttributes?, string)>((GetAttrs(path), target));
    }

    public Task<FsStatResult> GetFsStatAsync(NfsFileHandle handle, CancellationToken ct = default)
    {
        var path = ResolvePath(handle);
        var info = new DriveInfo(Path.GetPathRoot(path) ?? path);

        return Task.FromResult(new FsStatResult(
            NfsStatus.Ok, GetAttrs(path),
            TotalBytes:       (ulong)info.TotalSize,
            FreeBytes:        (ulong)info.TotalFreeSpace,
            AvailableBytes:   (ulong)info.AvailableFreeSpace,
            TotalFiles:       ulong.MaxValue,
            FreeFiles:        ulong.MaxValue,
            AvailableFiles:   ulong.MaxValue,
            InvariantSeconds: 0));
    }

    public Task<FsInfoResult> GetFsInfoAsync(NfsFileHandle handle, CancellationToken ct = default)
        => Task.FromResult(new FsInfoResult(
            NfsStatus.Ok, null,
            RtMax: 1024 * 1024, RtPref: 65536, RtMult: 4096,
            WtMax: 1024 * 1024, WtPref: 65536, WtMult: 4096,
            DtPref: 65536,
            MaxFileSize: long.MaxValue,
            TimeDelta:   new NfsTime(0, 1_000_000), // 1 ms resolution
            Properties:  (uint)(FsProperties.Link | FsProperties.SymbolicLink |
                                FsProperties.HomogenousFs | FsProperties.CanSetTime)));

    public Task<PathConfResult> GetPathConfAsync(NfsFileHandle handle, CancellationToken ct = default)
        => Task.FromResult(new PathConfResult(
            NfsStatus.Ok, null,
            LinkMax:         32000,  // typical ext4 max hard links
            NameMax:         255,    // NAME_MAX on Linux
            NoTrunc:         true,   // names that exceed NameMax are rejected, not truncated
            ChownRestricted: true,   // only root can chown
            CaseInsensitive: false,  // Linux is case-sensitive
            CasePreserving:  true)); // case is preserved

    public Task<(WccData Wcc, ulong Verifier)> CommitAsync(NfsFileHandle handle,
        ulong offset, uint count, CancellationToken ct = default)
        => Task.FromResult((WccData.Empty, _writeVerifier));
}
