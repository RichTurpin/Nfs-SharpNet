namespace NfsLibrary.Nfs.V3;

/// <summary>
/// NFS v3 procedure numbers (RFC 1813 §3). These are passed as the
/// <c>procedure</c> argument in every ONC RPC call to program 100003, version 3.
/// </summary>
public static class NfsV3Procedures
{
    public const uint Null        = 0;
    public const uint GetAttr     = 1;
    public const uint SetAttr     = 2;
    public const uint Lookup      = 3;
    public const uint Access      = 4;
    public const uint ReadLink    = 5;
    public const uint Read        = 6;
    public const uint Write       = 7;
    public const uint Create      = 8;
    public const uint MkDir       = 9;
    public const uint SymLink     = 10;
    public const uint MkNod       = 11;
    public const uint Remove      = 12;
    public const uint RmDir       = 13;
    public const uint Rename      = 14;
    public const uint Link        = 15;
    public const uint ReadDir     = 16;
    public const uint ReadDirPlus = 17;
    public const uint FsStat      = 18;
    public const uint FsInfo      = 19;
    public const uint PathConf    = 20;
    public const uint Commit      = 21;
}
