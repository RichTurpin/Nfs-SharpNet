using NfsLibrary.Nfs.V3;

namespace NfsLibrary.Facades;

/// <summary>
/// Internal helpers shared across all LocalFileSystemProvider partials:
/// path safety, handle management, attribute construction, and P/Invoke wrappers.
/// </summary>
public sealed partial class LocalFileSystemProvider
{
    // ── Path Safety ───────────────────────────────────────────────────────────

    /// <summary>
    /// Resolves <paramref name="name"/> relative to <paramref name="dirPath"/> and
    /// verifies the result is strictly within one of the registered export roots.
    ///
    /// This prevents path traversal attacks: a malicious client sending
    /// name = "../../etc/passwd" or name = "/etc/shadow" would otherwise escape
    /// the export. We canonicalise with <see cref="Path.GetFullPath"/> (which
    /// collapses all ".." segments) and then assert the result is a child of a
    /// known export root.
    ///
    /// Note: symlink-following traversal (creating a symlink inside the export that
    /// points outside it, then reading through it) is not prevented here — it requires
    /// either following the symlink and re-checking, or disabling symlink creation on
    /// untrusted exports. See README security notes.
    /// </summary>
    private string SafeCombine(string dirPath, string name)
    {
        if (Path.IsPathRooted(name))
        {
            _logger.LogWarning("Path traversal blocked: absolute path '{Name}' in filename", name);
            throw new NfsException(NfsStatus.AccessDenied,
                $"Absolute path in filename is not permitted: '{name}'");
        }

        var combined = Path.GetFullPath(Path.Combine(dirPath, name));

        var withinExport = _exports.Values.Any(root =>
            combined.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.Ordinal)
            || combined.Equals(root, StringComparison.Ordinal));

        if (!withinExport)
        {
            _logger.LogWarning("Path traversal blocked: '{Combined}' escapes export roots", combined);
            throw new NfsException(NfsStatus.AccessDenied, $"Path escapes all export roots.");
        }

        return combined;
    }

    // ── Handle Management ─────────────────────────────────────────────────────

    /// <summary>
    /// Creates a stable NFS file handle for a local path.
    /// The handle is the first 32 bytes of the absolute path's SHA-256 hash.
    /// We also register the mapping so <see cref="ResolvePath"/> can invert it.
    /// </summary>
    private NfsFileHandle CreateHandleForPath(string absolutePath)
    {
        absolutePath = Path.GetFullPath(absolutePath);
        var hash   = System.Security.Cryptography.SHA256.HashData(
                         System.Text.Encoding.UTF8.GetBytes(absolutePath));
        var handle = new NfsFileHandle(hash[..32]); // NFS handles are up to 64 bytes
        _handleToPath[handle.ToString()] = absolutePath;
        return handle;
    }

    private string ResolvePath(NfsFileHandle handle)
    {
        var key = handle.ToString();
        if (!_handleToPath.TryGetValue(key, out var path))
            throw new NfsException(NfsStatus.StaleFileHandle);
        if (!Exists(path))
            throw new NfsException(NfsStatus.StaleFileHandle);
        return path;
    }

    /// <summary>
    /// Removes the handle map entry for <paramref name="absolutePath"/> so the map
    /// does not grow without bound as files are created and deleted.
    /// </summary>
    private void EvictHandle(string absolutePath)
    {
        absolutePath = Path.GetFullPath(absolutePath);
        var hash = System.Security.Cryptography.SHA256.HashData(
                       System.Text.Encoding.UTF8.GetBytes(absolutePath));
        var key = Convert.ToHexString(hash);
        _handleToPath.TryRemove(key, out _);
    }

    // ── Filesystem Utilities ──────────────────────────────────────────────────

    private static bool Exists(string path)
        => File.Exists(path) || Directory.Exists(path);

    private static NfsFileAttributes GetAttrs(string path)
    {
        if (Directory.Exists(path))
        {
            var di   = new DirectoryInfo(path);
            var mode = GetUnixMode(path, isDirectory: true);
            var (uid, gid) = GetUnixOwnership(path);
            return new NfsFileAttributes
            {
                FileType   = NfsFileType.Directory,
                Mode       = mode,
                Uid        = uid,
                Gid        = gid,
                NLink      = 2,
                Size       = 4096,
                Used       = 4096,
                FileId     = (ulong)di.FullName.GetHashCode(),
                AccessTime = NfsTime.FromDateTimeOffset(di.LastAccessTimeUtc),
                ModifyTime = NfsTime.FromDateTimeOffset(di.LastWriteTimeUtc),
                ChangeTime = NfsTime.FromDateTimeOffset(di.LastWriteTimeUtc)
            };
        }

        var fi = new FileInfo(path);
        if (!fi.Exists)
            throw new NfsException(NfsStatus.NoEntity);

        var fMode = GetUnixMode(path, isDirectory: false);
        var (fUid, fGid) = GetUnixOwnership(path);
        var isLink = (fi.Attributes & FileAttributes.ReparsePoint) != 0;
        return new NfsFileAttributes
        {
            FileType   = isLink ? NfsFileType.SymbolicLink : NfsFileType.Regular,
            Mode       = fMode,
            Uid        = fUid,
            Gid        = fGid,
            NLink      = 1,
            Size       = (ulong)fi.Length,
            Used       = (ulong)fi.Length,
            FileId     = (ulong)fi.FullName.GetHashCode(),
            AccessTime = NfsTime.FromDateTimeOffset(fi.LastAccessTimeUtc),
            ModifyTime = NfsTime.FromDateTimeOffset(fi.LastWriteTimeUtc),
            ChangeTime = NfsTime.FromDateTimeOffset(fi.LastWriteTimeUtc)
        };
    }

    /// <summary>
    /// Returns the Unix mode bits for <paramref name="path"/> on Linux/macOS,
    /// or sensible defaults (0755 dir / 0644 file) on Windows where the concept
    /// does not apply natively.
    /// </summary>
    private static uint GetUnixMode(string path, bool isDirectory)
    {
        if (!OperatingSystem.IsWindows())
        {
            try
            {
                var unixMode = (uint)File.GetUnixFileMode(path);
                // Add the file type bits (0040000 dir / 0100000 regular / 0120000 symlink)
                // so callers always get a complete st_mode value.
                uint typeBits = isDirectory ? 0x4000u : 0x8000u;
                return typeBits | (unixMode & 0x0FFFu);
            }
            catch { /* fall through to default */ }
        }

        return isDirectory ? 0x41EDu : 0x81A4u; // drwxr-xr-x / -rw-r--r--
    }

    /// <summary>
    /// Returns (uid, gid) for <paramref name="path"/> on Linux/macOS via stat(2),
    /// or (0, 0) on Windows and on error.
    /// </summary>
    private static (uint Uid, uint Gid) GetUnixOwnership(string path)
    {
        if (OperatingSystem.IsWindows())
            return (0, 0);
        try
        {
            return UnixStat.GetOwnership(path);
        }
        catch
        {
            return (0, 0);
        }
    }

    private static WccAttr? TryGetWccAttr(string path)
    {
        try
        {
            var info = new FileInfo(path);
            return new WccAttr(
                (ulong)info.Length,
                NfsTime.FromDateTimeOffset(info.LastWriteTimeUtc),
                NfsTime.FromDateTimeOffset(info.LastWriteTimeUtc));
        }
        catch { return null; }
    }

    private IEnumerable<NfsDirEntry> EnumerateEntries(string dirPath, ulong cookieOffset)
        // Cookies are 1-based indices into the sorted entry list.
        // Skip() advances past already-seen entries; Select's index parameter
        // carries the absolute position so we can compute the correct cookie value.
        => Directory.EnumerateFileSystemEntries(dirPath)
                    .Select(Path.GetFileName)
                    .Where(n => n is not null)
                    .Cast<string>()
                    .OrderBy(n => n)
                    .Skip((int)cookieOffset)
                    .Select((name, offset) => new NfsDirEntry(
                        FileId: (ulong)Path.Combine(dirPath, name).GetHashCode(),
                        Name:   name,
                        Cookie: cookieOffset + (ulong)offset + 1));

    // ── chown helper ──────────────────────────────────────────────────────────

    /// <summary>
    /// Sets uid/gid on <paramref name="path"/> via chown(2).
    /// Silently ignored on Windows or when not running as root (EPERM is swallowed).
    /// </summary>
    private static void TryChown(string path, uint? uid, uint? gid)
    {
        if (OperatingSystem.IsWindows() || (uid is null && gid is null)) return;
        // uint.MaxValue (0xFFFFFFFF) is the sentinel meaning "don't change this field"
        uint u = uid ?? uint.MaxValue;
        uint g = gid ?? uint.MaxValue;
        UnixChown.Chown(path, u, g); // errors silently ignored
    }

    private static class UnixChown
    {
        [System.Runtime.InteropServices.DllImport("libc", EntryPoint = "chown",
            SetLastError = true, CharSet = System.Runtime.InteropServices.CharSet.Ansi)]
        private static extern int chown(string path, uint owner, uint group);

        public static void Chown(string path, uint uid, uint gid)
        {
            try { chown(path, uid, gid); }
            catch { /* ignore — caller may lack privilege */ }
        }
    }

    // ── P/Invoke for stat(2) ──────────────────────────────────────────────────

    private static class UnixStat
    {
        // stat64 struct layout is architecture-dependent. We only need st_uid and st_gid.
        // On Linux x86-64: st_uid is at offset 28, st_gid at offset 32.
        // On Linux aarch64: same offsets.
        // On macOS: different layout — use __xstat.
        // We read the full buffer and pick the right fields by OS.

        [System.Runtime.InteropServices.DllImport("libc", EntryPoint = "stat",
            SetLastError = true, CharSet = System.Runtime.InteropServices.CharSet.Ansi)]
        private static extern int stat_linux(string path,
            [System.Runtime.InteropServices.MarshalAs(
                System.Runtime.InteropServices.UnmanagedType.LPArray,
                SizeConst = 144)]
            byte[] buf);

        [System.Runtime.InteropServices.DllImport("libc", EntryPoint = "stat$INODE64",
            SetLastError = true, CharSet = System.Runtime.InteropServices.CharSet.Ansi)]
        private static extern int stat_macos(string path,
            [System.Runtime.InteropServices.MarshalAs(
                System.Runtime.InteropServices.UnmanagedType.LPArray,
                SizeConst = 144)]
            byte[] buf);

        public static (uint Uid, uint Gid) GetOwnership(string path)
        {
            var buf = new byte[144];
            int ret;

            if (OperatingSystem.IsMacOS())
            {
                ret = stat_macos(path, buf);
                if (ret != 0) return (0, 0);
                // macOS stat layout: st_uid at offset 56, st_gid at offset 60
                var uid = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(buf.AsSpan(56));
                var gid = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(buf.AsSpan(60));
                return (uid, gid);
            }
            else
            {
                ret = stat_linux(path, buf);
                if (ret != 0) return (0, 0);
                // Linux x86-64 stat layout: st_uid at offset 28, st_gid at offset 32
                var uid = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(buf.AsSpan(28));
                var gid = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(buf.AsSpan(32));
                return (uid, gid);
            }
        }
    }
}
