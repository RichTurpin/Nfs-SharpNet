using NfsLibrary.Abstractions;
using NfsLibrary.Nfs.V3;

namespace NfsLibrary.Facades;

/// <summary>
/// Directory operations: CREATE, MKDIR, SYMLINK, MKNOD, LINK, REMOVE, RMDIR, RENAME, READDIR, READDIRPLUS.
/// </summary>
public sealed partial class LocalFileSystemProvider
{
    public Task<CreateResult> CreateAsync(NfsFileHandle directoryHandle, string name,
        CreateMode mode, NfsSettableAttributes attrs, ulong exclusiveVerifier = 0,
        CancellationToken ct = default)
    {
        var dirPath  = ResolvePath(directoryHandle);
        var filePath = SafeCombine(dirPath, name);

        if (mode == CreateMode.Guarded && File.Exists(filePath))
            throw new NfsException(NfsStatus.FileExists);

        // Truncate to zero (Unchecked), or create new
        using (var fs = File.Open(filePath, FileMode.Create, FileAccess.Write))
        {
            if (attrs.Size.HasValue)
                fs.SetLength((long)attrs.Size.Value);
        }

        // Apply requested mode bits so that permission checks reflect the caller's intent.
        // Mask off file-type bits (top nibble) — File.SetUnixFileMode only accepts
        // the lower 12 permission bits (rwxrwxrwx + setuid/setgid/sticky).
        if (attrs.Mode.HasValue && !OperatingSystem.IsWindows())
            File.SetUnixFileMode(filePath, (UnixFileMode)(attrs.Mode.Value & 0x0FFFu));
        TryChown(filePath, attrs.Uid, attrs.Gid);

        var handle = CreateHandleForPath(filePath);
        return Task.FromResult(new CreateResult(
            NfsStatus.Ok, handle, GetAttrs(filePath),
            new WccData { After = GetAttrs(dirPath) }));
    }

    public Task<LookupDirResult> MkDirAsync(NfsFileHandle parentHandle, string name,
        NfsSettableAttributes attrs, CancellationToken ct = default)
    {
        var parentPath = ResolvePath(parentHandle);
        var dirPath    = SafeCombine(parentPath, name);

        if (Directory.Exists(dirPath))
            throw new NfsException(NfsStatus.FileExists);

        Directory.CreateDirectory(dirPath);

        return Task.FromResult(new LookupDirResult(
            NfsStatus.Ok, CreateHandleForPath(dirPath), GetAttrs(dirPath),
            new WccData { After = GetAttrs(parentPath) }));
    }

    public Task<LookupDirResult> SymLinkAsync(NfsFileHandle parentHandle, string linkName,
        string target, NfsSettableAttributes attrs, CancellationToken ct = default)
    {
        var parentPath = ResolvePath(parentHandle);
        var linkPath   = SafeCombine(parentPath, linkName);

        // Prevent symlink-based traversal out of the export.
        // Absolute targets are validated directly; relative targets are resolved
        // against the link's directory before storing to catch "../.." escapes.
        if (Path.IsPathRooted(target))
        {
            var canonical = Path.GetFullPath(target);
            var withinExport = _exports.Values.Any(root =>
                canonical.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.Ordinal)
                || canonical.Equals(root, StringComparison.Ordinal));

            if (!withinExport)
            {
                _logger.LogWarning("Symlink blocked: absolute target '{Target}' escapes export roots", target);
                throw new NfsException(NfsStatus.AccessDenied, "Symlink target escapes all export roots.");
            }
        }
        else
        {
            var resolved = Path.GetFullPath(Path.Combine(parentPath, target));
            var withinExport = _exports.Values.Any(root =>
                resolved.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.Ordinal)
                || resolved.Equals(root, StringComparison.Ordinal));

            if (!withinExport)
            {
                _logger.LogWarning("Symlink blocked: relative target '{Target}' resolves outside export roots", target);
                throw new NfsException(NfsStatus.AccessDenied, "Symlink target escapes all export roots.");
            }
        }

        File.CreateSymbolicLink(linkPath, target);
        return Task.FromResult(new LookupDirResult(
            NfsStatus.Ok, CreateHandleForPath(linkPath), GetAttrs(linkPath),
            new WccData { After = GetAttrs(parentPath) }));
    }

    public Task<(NfsFileAttributes? FileAttrs, WccData ParentWcc)> LinkAsync(
        NfsFileHandle fileHandle, NfsFileHandle parentHandle, string linkName,
        CancellationToken ct = default)
    {
        var filePath   = ResolvePath(fileHandle);
        var parentPath = ResolvePath(parentHandle);
        var linkPath   = SafeCombine(parentPath, linkName);

        File.CreateHardLink(linkPath, filePath);

        return Task.FromResult<(NfsFileAttributes?, WccData)>((
            GetAttrs(filePath),
            new WccData { After = GetAttrs(parentPath) }));
    }

    public Task<LookupDirResult> MkNodAsync(NfsFileHandle parentHandle, string name,
        NfsFileType type, NfsSettableAttributes attrs,
        uint rdevMajor = 0, uint rdevMinor = 0,
        CancellationToken ct = default)
    {
        // Creating special device nodes requires mknod(2) which is not portable and
        // requires root privileges. Return NotSupported for safety.
        throw new NfsException(NfsStatus.NotSupported, "MKNOD is not supported by this provider.");
    }

    public Task<WccData> RemoveAsync(NfsFileHandle directoryHandle, string name,
        CancellationToken ct = default)
    {
        var dirPath  = ResolvePath(directoryHandle);
        var filePath = SafeCombine(dirPath, name);
        File.Delete(filePath);
        EvictHandle(filePath);
        return Task.FromResult(new WccData { After = GetAttrs(dirPath) });
    }

    public Task<WccData> RmDirAsync(NfsFileHandle parentHandle, string name,
        CancellationToken ct = default)
    {
        var parentPath = ResolvePath(parentHandle);
        var dirPath    = SafeCombine(parentPath, name);

        if (Directory.EnumerateFileSystemEntries(dirPath).Any())
            throw new NfsException(NfsStatus.DirectoryNotEmpty);

        Directory.Delete(dirPath);
        EvictHandle(dirPath);
        return Task.FromResult(new WccData { After = GetAttrs(parentPath) });
    }

    public Task<(WccData FromWcc, WccData ToWcc)> RenameAsync(
        NfsFileHandle fromDir, string fromName,
        NfsFileHandle toDir,   string toName,
        CancellationToken ct = default)
    {
        var fromDirPath = ResolvePath(fromDir);
        var toDirPath   = ResolvePath(toDir);
        var src = SafeCombine(fromDirPath, fromName);
        var dst = SafeCombine(toDirPath, toName);

        File.Move(src, dst, overwrite: true);

        // Evict the old path; the new path gets a fresh handle on next LOOKUP.
        EvictHandle(src);

        return Task.FromResult((
            new WccData { After = GetAttrs(fromDirPath) },
            new WccData { After = GetAttrs(toDirPath) }));
    }

    public Task<ReadDirResult> ReadDirAsync(NfsFileHandle directoryHandle, ulong cookie,
        ulong cookieVerifier, uint count, CancellationToken ct = default)
    {
        var dirPath = ResolvePath(directoryHandle);
        var entries = EnumerateEntries(dirPath, cookie);

        return Task.FromResult(new ReadDirResult(
            NfsStatus.Ok, GetAttrs(dirPath), 0,
            [.. entries], Eof: true));
    }

    public Task<ReadDirPlusResult> ReadDirPlusAsync(NfsFileHandle directoryHandle, ulong cookie,
        ulong cookieVerifier, uint dirCount, uint maxCount, CancellationToken ct = default)
    {
        var dirPath = ResolvePath(directoryHandle);
        var entries = EnumerateEntries(dirPath, cookie)
            .Select(e =>
            {
                var entryPath = Path.Combine(dirPath, e.Name);
                var attrs     = Exists(entryPath) ? GetAttrs(entryPath) : null;
                var handle    = attrs is not null ? CreateHandleForPath(entryPath) : null;
                return new NfsDirEntryPlus(e.FileId, e.Name, e.Cookie, attrs, handle);
            });

        return Task.FromResult(new ReadDirPlusResult(
            NfsStatus.Ok, GetAttrs(dirPath), 0,
            [.. entries], Eof: true));
    }
}
