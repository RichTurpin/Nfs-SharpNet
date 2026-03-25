using NfsLibrary.Core.Xdr;

namespace NfsLibrary.Nfs.V3;

// ── Status Codes (RFC 1813 §2.6) ─────────────────────────────────────────────

/// <summary>
/// NFS v3 status codes. NFS3_OK (0) indicates success; all others are errors.
/// Note: NFS errors are application-level — the RPC layer returns SUCCESS even
/// when the NFS procedure itself fails.
/// </summary>
public enum NfsStatus : uint
{
    Ok             = 0,
    PermissionDenied = 1,
    NoEntity       = 2,    // ENOENT — file or directory does not exist
    IoError        = 5,
    NxIo           = 6,
    AccessDenied   = 13,   // EACCES
    FileExists     = 17,   // EEXIST
    CrossDeviceLink = 18,  // EXDEV
    NoDevice       = 19,   // ENODEV
    NotDirectory   = 20,   // ENOTDIR
    IsDirectory    = 21,   // EISDIR
    InvalidArgument = 22,  // EINVAL
    FileTooLarge   = 27,   // EFBIG
    NoSpaceLeft    = 28,   // ENOSPC
    ReadOnlyFs     = 30,   // EROFS
    TooManyLinks   = 31,   // EMLINK
    NameTooLong    = 63,   // ENAMETOOLONG
    DirectoryNotEmpty = 66, // ENOTEMPTY
    QuotaExceeded  = 69,   // EDQUOT
    StaleFileHandle = 70,  // ESTALE — file handle refers to deleted/moved file
    TooFarAway     = 71,   // ETOOFAR
    BadFileHandle  = 10001,
    NotSync        = 10002,
    BadCookie      = 10003,
    NotSupported   = 10004,
    TooSmall       = 10005,
    ServerFault    = 10006,
    BadType        = 10007,
    JukeBox        = 10008 // operation initiated but not complete yet (like async writes)
}

// ── File Types ────────────────────────────────────────────────────────────────

/// <summary>NFS v3 file type enum (ftype3 in RFC 1813).</summary>
public enum NfsFileType : uint
{
    Regular   = 1,  // Regular file
    Directory = 2,  // Directory
    BlockDevice = 3,
    CharDevice  = 4,
    SymbolicLink = 5,
    Socket    = 6,
    Fifo      = 7   // Named pipe
}

// ── File Handle ───────────────────────────────────────────────────────────────

/// <summary>
/// NFS file handle (nfs_fh3). An opaque server-assigned identifier for a file
/// or directory, up to 64 bytes long. The server defines the internal structure;
/// clients treat it as opaque binary data.
///
/// File handles are stable across renames but become stale (ESTALE) if the file
/// is deleted or the server is rebooted without persistent handle state.
/// </summary>
public sealed record NfsFileHandle
{
    public byte[] Data { get; init; }

    public NfsFileHandle(byte[] data)
    {
        if (data.Length > 64)
            throw new ArgumentException("NFS file handle must be ≤ 64 bytes.", nameof(data));
        Data = data;
    }

    // Records use reference equality for byte[] by default; override to compare by content.
    public bool Equals(NfsFileHandle? other)
        => other is not null && Data.SequenceEqual(other.Data);

    public override int GetHashCode()
    {
        var hc = new HashCode();
        foreach (var b in Data) hc.Add(b);
        return hc.ToHashCode();
    }

    public static NfsFileHandle Read(XdrReader r) => new(r.ReadOpaqueVariable());

    public void Write(XdrWriter w) => w.WriteOpaqueVariable(Data);

    public override string ToString() => Convert.ToHexString(Data);
}

// ── Time Value ────────────────────────────────────────────────────────────────

/// <summary>
/// NFS time representation (nfstime3): seconds + nanoseconds since Unix epoch.
/// </summary>
public readonly record struct NfsTime(uint Seconds, uint NanoSeconds)
{
    public static NfsTime FromDateTimeOffset(DateTimeOffset dt)
    {
        var unix = dt.ToUnixTimeSeconds();
        var ns   = (uint)((dt.ToUnixTimeMilliseconds() % 1000) * 1_000_000);
        return new NfsTime((uint)unix, ns);
    }

    public DateTimeOffset ToDateTimeOffset()
        => DateTimeOffset.FromUnixTimeSeconds(Seconds)
                         .AddMilliseconds(NanoSeconds / 1_000_000.0);

    public static NfsTime Read(XdrReader r) => new(r.ReadUInt32(), r.ReadUInt32());
    public void Write(XdrWriter w) { w.WriteUInt32(Seconds); w.WriteUInt32(NanoSeconds); }

    public static readonly NfsTime Epoch = new(0, 0);
}

// ── File Attributes ───────────────────────────────────────────────────────────

/// <summary>
/// Full set of NFS v3 file attributes (fattr3, RFC 1813 §2.6).
/// Returned by GETATTR and included in many other procedure results.
/// </summary>
public sealed record NfsFileAttributes
{
    public NfsFileType FileType   { get; init; }
    public uint        Mode       { get; init; }  // Unix permissions (rwxrwxrwx)
    public uint        NLink      { get; init; }  // hard link count
    public uint        Uid        { get; init; }
    public uint        Gid        { get; init; }
    public ulong       Size       { get; init; }  // bytes
    public ulong       Used       { get; init; }  // disk usage in bytes
    public uint        RdevMajor  { get; init; }  // device major number (block/char devices)
    public uint        RdevMinor  { get; init; }
    public ulong       FsId       { get; init; }  // file system identifier
    public ulong       FileId     { get; init; }  // inode number
    public NfsTime     AccessTime { get; init; }
    public NfsTime     ModifyTime { get; init; }
    public NfsTime     ChangeTime { get; init; }

    /// <summary>True when this represents a regular file.</summary>
    public bool IsFile      => FileType == NfsFileType.Regular;

    /// <summary>True when this represents a directory.</summary>
    public bool IsDirectory => FileType == NfsFileType.Directory;

    /// <summary>True when this represents a symbolic link.</summary>
    public bool IsSymlink   => FileType == NfsFileType.SymbolicLink;

    public static NfsFileAttributes Read(XdrReader r) => new()
    {
        FileType   = (NfsFileType)r.ReadUInt32(),
        Mode       = r.ReadUInt32(),
        NLink      = r.ReadUInt32(),
        Uid        = r.ReadUInt32(),
        Gid        = r.ReadUInt32(),
        Size       = r.ReadUInt64(),
        Used       = r.ReadUInt64(),
        RdevMajor  = r.ReadUInt32(),
        RdevMinor  = r.ReadUInt32(),
        FsId       = r.ReadUInt64(),
        FileId     = r.ReadUInt64(),
        AccessTime = NfsTime.Read(r),
        ModifyTime = NfsTime.Read(r),
        ChangeTime = NfsTime.Read(r)
    };

    public void Write(XdrWriter w)
    {
        w.WriteUInt32((uint)FileType);
        w.WriteUInt32(Mode);
        w.WriteUInt32(NLink);
        w.WriteUInt32(Uid);
        w.WriteUInt32(Gid);
        w.WriteUInt64(Size);
        w.WriteUInt64(Used);
        w.WriteUInt32(RdevMajor);
        w.WriteUInt32(RdevMinor);
        w.WriteUInt64(FsId);
        w.WriteUInt64(FileId);
        AccessTime.Write(w);
        ModifyTime.Write(w);
        ChangeTime.Write(w);
    }
}

// ── Settable Attributes ───────────────────────────────────────────────────────

/// <summary>How the time field should be set in a SETATTR call.</summary>
public enum TimeHow : uint
{
    DontChange  = 0,
    SetToServerTime = 1,
    SetToClientTime = 2
}

/// <summary>
/// Settable file attributes (sattr3). Null fields are not changed.
/// Used in CREATE and SETATTR calls to specify which attributes to apply.
/// </summary>
public sealed record NfsSettableAttributes
{
    public uint?    Mode       { get; init; }
    public uint?    Uid        { get; init; }
    public uint?    Gid        { get; init; }
    public ulong?   Size       { get; init; }
    public TimeHow  AccessTimeHow  { get; init; } = TimeHow.DontChange;
    public NfsTime? AccessTime     { get; init; }
    public TimeHow  ModifyTimeHow  { get; init; } = TimeHow.DontChange;
    public NfsTime? ModifyTime     { get; init; }

    /// <summary>Default empty (change nothing).</summary>
    public static readonly NfsSettableAttributes Empty = new();

    public void Write(XdrWriter w)
    {
        // Each optional field is preceded by a bool discriminant
        w.WriteOptionalValue(Mode, (ww, v) => ww.WriteUInt32(v));
        w.WriteOptionalValue(Uid,  (ww, v) => ww.WriteUInt32(v));
        w.WriteOptionalValue(Gid,  (ww, v) => ww.WriteUInt32(v));
        w.WriteOptionalValue(Size, (ww, v) => ww.WriteUInt64(v));

        w.WriteUInt32((uint)AccessTimeHow);
        if (AccessTimeHow == TimeHow.SetToClientTime)
            AccessTime!.Value.Write(w);

        w.WriteUInt32((uint)ModifyTimeHow);
        if (ModifyTimeHow == TimeHow.SetToClientTime)
            ModifyTime!.Value.Write(w);
    }

    public static NfsSettableAttributes Read(XdrReader r)
    {
        var mode = r.ReadOptionalValue(rr => rr.ReadUInt32());
        var uid  = r.ReadOptionalValue(rr => rr.ReadUInt32());
        var gid  = r.ReadOptionalValue(rr => rr.ReadUInt32());
        var size = r.ReadOptionalValue(rr => rr.ReadUInt64());

        var atimeHow  = (TimeHow)r.ReadUInt32();
        NfsTime? atime = atimeHow == TimeHow.SetToClientTime ? NfsTime.Read(r) : null;

        var mtimeHow  = (TimeHow)r.ReadUInt32();
        NfsTime? mtime = mtimeHow == TimeHow.SetToClientTime ? NfsTime.Read(r) : null;

        return new NfsSettableAttributes
        {
            Mode          = mode,
            Uid           = uid,
            Gid           = gid,
            Size          = size,
            AccessTimeHow = atimeHow,
            AccessTime    = atime,
            ModifyTimeHow = mtimeHow,
            ModifyTime    = mtime
        };
    }
}

// ── Weak Cache Consistency ────────────────────────────────────────────────────

/// <summary>
/// Weak Cache Consistency (WCC) data, returned by many mutating NFS calls.
/// Provides before-and-after snapshots of a file's size, mtime, and ctime
/// so the client can invalidate local caches intelligently.
/// </summary>
public sealed record WccData
{
    public WccAttr?          Before { get; init; }
    public NfsFileAttributes? After  { get; init; }

    /// <summary>An empty WCC data record — used when no before/after info is available.</summary>
    public static readonly WccData Empty = new();

    public static WccData Read(XdrReader r) => new()
    {
        Before = r.ReadOptional(WccAttr.Read),
        After  = r.ReadOptional(NfsFileAttributes.Read)
    };

    public void Write(XdrWriter w)
    {
        w.WriteOptional(Before, (ww, v) => v.Write(ww));
        w.WriteOptional(After,  (ww, v) => v.Write(ww));
    }
}

/// <summary>
/// Pre-operation cache attributes (wcc_attr): just size, mtime, and ctime.
/// Lighter than full fattr3 since these are the fields most useful for cache invalidation.
/// </summary>
public sealed record WccAttr(ulong Size, NfsTime ModifyTime, NfsTime ChangeTime)
{
    public static WccAttr Read(XdrReader r) => new(r.ReadUInt64(), NfsTime.Read(r), NfsTime.Read(r));
    public void Write(XdrWriter w) { w.WriteUInt64(Size); ModifyTime.Write(w); ChangeTime.Write(w); }
}

// ── Directory Entry ───────────────────────────────────────────────────────────

/// <summary>A single entry returned by READDIR.</summary>
public sealed record NfsDirEntry(ulong FileId, string Name, ulong Cookie);

/// <summary>A single entry returned by READDIRPLUS (includes attributes and file handle).</summary>
public sealed record NfsDirEntryPlus(
    ulong              FileId,
    string             Name,
    ulong              Cookie,
    NfsFileAttributes? Attributes,
    NfsFileHandle?     Handle);

// ── Access Flags ──────────────────────────────────────────────────────────────

/// <summary>Bitmask values for the ACCESS procedure (RFC 1813 §3.3.4).</summary>
[Flags]
public enum NfsAccessFlags : uint
{
    Read    = 0x0001,
    Lookup  = 0x0002,
    Modify  = 0x0004,
    Extend  = 0x0008,
    Delete  = 0x0010,
    Execute = 0x0020
}

/// <summary>Conditional flag helper used in access evaluation.</summary>
internal static class NfsAccessFlagsExtensions
{
    /// <summary>Returns <paramref name="flag"/> if <paramref name="condition"/> is true, else zero.</summary>
    public static NfsAccessFlags If(this NfsAccessFlags flag, bool condition)
        => condition ? flag : 0;
}

// ── Write Stability ───────────────────────────────────────────────────────────

/// <summary>
/// Requested write stability level (RFC 1813 §3.3.7).
/// UNSTABLE offers best performance; FILE_SYNC guarantees immediate persistence.
/// </summary>
public enum WriteStability : uint
{
    Unstable  = 0,  // data may be buffered — fastest
    DataSync  = 1,  // data written, metadata may be buffered
    FileSync  = 2   // data and metadata written synchronously
}

// ── Create Mode ───────────────────────────────────────────────────────────────

/// <summary>File creation mode for the CREATE procedure (RFC 1813 §3.3.8).</summary>
public enum CreateMode : uint
{
    Unchecked = 0, // create or truncate existing file
    Guarded   = 1, // fail with EEXIST if file already exists
    Exclusive = 2  // use a 64-bit verifier to detect duplicate creates across retries
}

// ── Procedure Results ─────────────────────────────────────────────────────────
// Each result record mirrors the XDR reply structure from RFC 1813.

public sealed record GetAttrResult(NfsStatus Status, NfsFileAttributes? Attributes);

public sealed record LookupResult(
    NfsStatus         Status,
    NfsFileHandle?    Handle,
    NfsFileAttributes? ObjectAttributes,
    NfsFileAttributes? DirectoryAttributes);

public sealed record ReadResult(
    NfsStatus         Status,
    NfsFileAttributes? Attributes,
    uint              Count,
    bool              Eof,
    byte[]            Data);

public sealed record WriteResult(
    NfsStatus   Status,
    WccData     FileWcc,
    uint        Count,
    WriteStability Committed,
    ulong       Verifier);

public sealed record CreateResult(
    NfsStatus         Status,
    NfsFileHandle?    Handle,
    NfsFileAttributes? Attributes,
    WccData           DirectoryWcc);

public sealed record LookupDirResult(
    NfsStatus         Status,
    NfsFileHandle?    Handle,
    NfsFileAttributes? Attributes,
    WccData           DirectoryWcc);

public sealed record ReadDirResult(
    NfsStatus          Status,
    NfsFileAttributes? DirectoryAttributes,
    ulong              CookieVerifier,
    NfsDirEntry[]      Entries,
    bool               Eof);

public sealed record ReadDirPlusResult(
    NfsStatus          Status,
    NfsFileAttributes? DirectoryAttributes,
    ulong              CookieVerifier,
    NfsDirEntryPlus[]  Entries,
    bool               Eof);

public sealed record FsStatResult(
    NfsStatus          Status,
    NfsFileAttributes? Attributes,
    ulong              TotalBytes,
    ulong              FreeBytes,
    ulong              AvailableBytes,
    ulong              TotalFiles,
    ulong              FreeFiles,
    ulong              AvailableFiles,
    uint               InvariantSeconds);

public sealed record FsInfoResult(
    NfsStatus          Status,
    NfsFileAttributes? Attributes,
    uint  RtMax, uint  RtPref, uint  RtMult,
    uint  WtMax, uint  WtPref, uint  WtMult,
    uint  DtPref,
    ulong MaxFileSize,
    NfsTime TimeDelta,
    uint  Properties);

/// <summary>FSINFO properties bitmask.</summary>
[Flags]
public enum FsProperties : uint
{
    Link        = 0x0001,
    SymbolicLink = 0x0002,
    HomogenousFs = 0x0008,
    CanSetTime  = 0x0010
}

public sealed record PathConfResult(
    NfsStatus          Status,
    NfsFileAttributes? Attributes,
    uint  LinkMax,
    uint  NameMax,
    bool  NoTrunc,
    bool  ChownRestricted,
    bool  CaseInsensitive,
    bool  CasePreserving);
