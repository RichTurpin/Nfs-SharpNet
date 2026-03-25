namespace NfsLibrary;

// ── Unix Permission Bits ──────────────────────────────────────────────────────

/// <summary>
/// Unix file permission and type bits, matching the POSIX st_mode field.
///
/// These map directly to the <c>mode</c> field in NFS fattr/sattr structures.
/// The numeric values are the standard POSIX octal values expressed as hex.
///
/// Usage:
/// <code>
///   // Create a file readable/writable by owner, readable by group and others
///   var mode = UnixMode.OwnerRead | UnixMode.OwnerWrite
///            | UnixMode.GroupRead
///            | UnixMode.OthersRead;   // 0644
///
///   // Create a directory with sticky bit
///   var dirMode = UnixMode.Directory
///               | UnixMode.OwnerAll | UnixMode.GroupRead | UnixMode.GroupExecute
///               | UnixMode.OthersRead | UnixMode.OthersExecute
///               | UnixMode.Sticky;   // drwxr-xr-t
/// </code>
/// </summary>
[Flags]
public enum UnixMode : uint
{
    None = 0,

    // ── File type bits (top 4 bits of mode — usually set by the server) ───────
    // These are only meaningful in getattr replies, not in sattr requests.
    // NFS sattr ignores the type bits; they are determined by the create procedure.

    Socket          = 0xC000, // S_IFSOCK
    SymbolicLink    = 0xA000, // S_IFLNK
    RegularFile     = 0x8000, // S_IFREG
    BlockDevice     = 0x6000, // S_IFBLK
    Directory       = 0x4000, // S_IFDIR
    CharDevice      = 0x2000, // S_IFCHR
    Fifo            = 0x1000, // S_IFIFO

    // ── Special bits ──────────────────────────────────────────────────────────
    SetUserId       = 0x0800, // S_ISUID — setuid on execute
    SetGroupId      = 0x0400, // S_ISGID — setgid on execute
    Sticky          = 0x0200, // S_ISVTX — sticky bit (restricted deletion on dirs)

    // ── Owner (user) permissions ──────────────────────────────────────────────
    OwnerRead       = 0x0100, // S_IRUSR
    OwnerWrite      = 0x0080, // S_IWUSR
    OwnerExecute    = 0x0040, // S_IXUSR
    OwnerAll        = OwnerRead | OwnerWrite | OwnerExecute,  // rwx

    // ── Group permissions ──────────────────────────────────────────────────────
    GroupRead       = 0x0020, // S_IRGRP
    GroupWrite      = 0x0010, // S_IWGRP
    GroupExecute    = 0x0008, // S_IXGRP
    GroupAll        = GroupRead | GroupWrite | GroupExecute,  // rwx

    // ── Others (world) permissions ────────────────────────────────────────────
    OthersRead      = 0x0004, // S_IROTH
    OthersWrite     = 0x0002, // S_IWOTH
    OthersExecute   = 0x0001, // S_IXOTH
    OthersAll       = OthersRead | OthersWrite | OthersExecute,  // rwx

    // ── Common presets ────────────────────────────────────────────────────────
    /// <summary>0644 — standard file: rw-r--r--</summary>
    DefaultFile      = OwnerRead | OwnerWrite | GroupRead | OthersRead,

    /// <summary>0755 — standard directory or executable: rwxr-xr-x</summary>
    DefaultDirectory = OwnerAll | GroupRead | GroupExecute | OthersRead | OthersExecute,

    /// <summary>0600 — private file: rw-------</summary>
    PrivateFile      = OwnerRead | OwnerWrite,

    /// <summary>0700 — private directory: rwx------</summary>
    PrivateDirectory = OwnerAll,

    /// <summary>0666 — world-readable/writable file (no execute): rw-rw-rw-</summary>
    WorldReadWrite   = OwnerRead | OwnerWrite | GroupRead | GroupWrite | OthersRead | OthersWrite,

    /// <summary>0777 — fully open directory: rwxrwxrwx</summary>
    WorldAll         = OwnerAll | GroupAll | OthersAll,
}

// ── Unix Ownership ────────────────────────────────────────────────────────────

/// <summary>
/// Unix user/group ownership (uid/gid pair).
///
/// These map directly to the uid and gid fields in NFS sattr structures.
/// When setting ownership over NFS, the caller must have appropriate privileges
/// on the server — typically root or the same uid as the file owner.
///
/// Common well-known ids:
///   Root:   uid=0, gid=0
///   Nobody: uid=65534 (0xFFFE), gid=65534 — used by NFS for squashed access
/// </summary>
public readonly record struct UnixOwnership(uint Uid, uint Gid)
{
    public static readonly UnixOwnership Root   = new(0, 0);
    public static readonly UnixOwnership Nobody = new(65534, 65534);

    public override string ToString() => $"uid={Uid} gid={Gid}";
}

// ── Combined File Metadata ────────────────────────────────────────────────────

/// <summary>
/// Unix file metadata: permissions, ownership, and timestamps.
/// Used with <see cref="NfsLibrary.Facades.NfsClient.SetMetadataAsync"/> to apply
/// any combination of mode, uid, gid, atime, and mtime in a single SETATTR call.
///
/// Leave any property null to leave that attribute unchanged on the server.
///
/// Example — chmod 755 + chown 1000:1000:
/// <code>
///   await client.SetMetadataAsync("/data/script.sh", new NfsFileMetadata
///   {
///       Mode  = UnixMode.DefaultDirectory,
///       Owner = new UnixOwnership(uid: 1000, gid: 1000)
///   });
/// </code>
/// </summary>
public sealed class NfsFileMetadata
{
    /// <summary>File permission bits. Null = do not change.</summary>
    public UnixMode? Mode { get; init; }

    /// <summary>User and group ownership. Null = do not change.</summary>
    public UnixOwnership? Owner { get; init; }

    /// <summary>File size (truncate or extend). Null = do not change.</summary>
    public ulong? Size { get; init; }

    /// <summary>Last-access time. Null = do not change.</summary>
    public DateTimeOffset? AccessTime { get; init; }

    /// <summary>Last-modification time. Null = do not change.</summary>
    public DateTimeOffset? ModifyTime { get; init; }

    // ── Factory helpers ───────────────────────────────────────────────────────

    /// <summary>Creates metadata that sets only the permission bits (chmod).</summary>
    public static NfsFileMetadata Chmod(UnixMode mode) => new() { Mode = mode };

    /// <summary>Creates metadata that sets only the ownership (chown).</summary>
    public static NfsFileMetadata Chown(uint uid, uint gid)
        => new() { Owner = new UnixOwnership(uid, gid) };

    /// <summary>Creates metadata that sets both mode and ownership.</summary>
    public static NfsFileMetadata ChmodChown(UnixMode mode, uint uid, uint gid)
        => new() { Mode = mode, Owner = new UnixOwnership(uid, gid) };
}

// ── Helpers ───────────────────────────────────────────────────────────────────

/// <summary>Extension and conversion helpers for Unix mode bits.</summary>
public static class UnixModeExtensions
{
    /// <summary>Extracts the file type bits from a raw mode word.</summary>
    public static UnixMode FileTypeBits(this UnixMode mode)
        => mode & (UnixMode)0xF000;

    /// <summary>Extracts only the permission bits (no file type bits) from a raw mode word.</summary>
    public static UnixMode PermissionBits(this UnixMode mode)
        => mode & (UnixMode)0x0FFF;

    /// <summary>Returns the traditional ls-style string, e.g. "-rwxr-xr-x".</summary>
    public static string ToSymbolicString(this UnixMode mode)
    {
        var type = mode.FileTypeBits() switch
        {
            UnixMode.RegularFile  => '-',
            UnixMode.Directory    => 'd',
            UnixMode.SymbolicLink => 'l',
            UnixMode.BlockDevice  => 'b',
            UnixMode.CharDevice   => 'c',
            UnixMode.Fifo         => 'p',
            UnixMode.Socket       => 's',
            _                     => '?'
        };

        char R(UnixMode bit) => mode.HasFlag(bit) ? 'r' : '-';
        char W(UnixMode bit) => mode.HasFlag(bit) ? 'w' : '-';

        // Execute bits interact with setuid/setgid/sticky
        char ownerX = mode.HasFlag(UnixMode.OwnerExecute)
            ? (mode.HasFlag(UnixMode.SetUserId)  ? 's' : 'x')
            : (mode.HasFlag(UnixMode.SetUserId)  ? 'S' : '-');
        char groupX = mode.HasFlag(UnixMode.GroupExecute)
            ? (mode.HasFlag(UnixMode.SetGroupId) ? 's' : 'x')
            : (mode.HasFlag(UnixMode.SetGroupId) ? 'S' : '-');
        char otherX = mode.HasFlag(UnixMode.OthersExecute)
            ? (mode.HasFlag(UnixMode.Sticky)     ? 't' : 'x')
            : (mode.HasFlag(UnixMode.Sticky)     ? 'T' : '-');

        return $"{type}{R(UnixMode.OwnerRead)}{W(UnixMode.OwnerWrite)}{ownerX}" +
               $"{R(UnixMode.GroupRead)}{W(UnixMode.GroupWrite)}{groupX}" +
               $"{R(UnixMode.OthersRead)}{W(UnixMode.OthersWrite)}{otherX}";
    }

    /// <summary>Returns the octal representation as a string, e.g. "0755".</summary>
    public static string ToOctalString(this UnixMode mode)
        => Convert.ToString((long)mode.PermissionBits(), 8).PadLeft(4, '0');
}
