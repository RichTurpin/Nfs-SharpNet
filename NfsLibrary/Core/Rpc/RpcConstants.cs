namespace NfsLibrary.Core.Rpc;

/// <summary>
/// Well-known ONC RPC program numbers (assigned by IANA / Sun Microsystems).
/// A program number + version + procedure number uniquely identifies a remote call.
/// </summary>
public static class RpcProgramNumbers
{
    public const uint PortMapper = 100000; // rpcbind — maps programs to ports
    public const uint NfsMount   = 100005; // MOUNT protocol
    public const uint Nfs        = 100003; // NFS protocol
    public const uint NlmProgram = 100021; // Network Lock Manager (NLM)
    public const uint NsmProgram = 100024; // Network Status Monitor (NSM)
}

/// <summary>Standard ports used by NFS services.</summary>
public static class RpcPorts
{
    public const int PortMapper = 111;  // rpcbind always listens here
    public const int Nfs        = 2049; // NFS v3 standard port
    public const int Mount      = 635;  // MOUNT daemon (may vary; use portmapper to resolve)
}

/// <summary>ONC RPC message types.</summary>
public enum RpcMessageType : uint
{
    Call  = 0,
    Reply = 1
}

/// <summary>
/// RPC reply status. ACCEPTED means the server understood the call format
/// (even if the procedure itself failed). DENIED means the RPC layer itself rejected it.
/// </summary>
public enum RpcReplyStatus : uint
{
    Accepted = 0,
    Denied   = 1
}

/// <summary>Accept status for an ACCEPTED reply — describes the outcome of the call.</summary>
public enum RpcAcceptStatus : uint
{
    Success            = 0, // procedure completed normally
    ProgramUnavailable = 1, // remote program not exported
    ProgramMismatch    = 2, // remote program version mismatch
    ProcedureUnavailable = 3, // program exists but procedure not implemented
    GarbageArgs        = 4, // could not decode arguments
    SystemError        = 5  // server-side system error
}

/// <summary>Reject status for a DENIED reply.</summary>
public enum RpcRejectStatus : uint
{
    RpcVersionMismatch = 0, // server doesn't speak ONC RPC v2
    AuthenticationError = 1 // authentication failed
}

/// <summary>Authentication error detail codes.</summary>
public enum RpcAuthStatus : uint
{
    Ok             = 0,
    BadCredentials = 1,
    RejectedCreds  = 2,
    BadVerifier    = 3,
    RejectedVerifier = 4,
    TooWeak        = 5,
    InvalidResponse = 6,
    Failed         = 7
}

/// <summary>Authentication flavor codes registered with IANA.</summary>
public enum AuthFlavor : uint
{
    None  = 0,  // AUTH_NONE — no authentication
    Unix  = 1,  // AUTH_UNIX — UID/GID credentials (most common for NFS)
    Short = 2,  // AUTH_SHORT — abbreviated UNIX auth
    Gss   = 6   // RPCSEC_GSS — Kerberos etc. (not implemented here)
}

/// <summary>PortMapper (rpcbind) procedure numbers (program 100000, version 2).</summary>
public static class PortMapperProcedures
{
    public const uint Null    = 0;
    public const uint Set     = 1;
    public const uint Unset   = 2;
    public const uint GetPort = 3;
    public const uint Dump    = 4;
    public const uint CallIt  = 5;
}

/// <summary>Protocols understood by the port mapper.</summary>
public enum PortMapperProtocol : uint
{
    Tcp = 6,
    Udp = 17
}
