using NfsLibrary.Core.Xdr;

namespace NfsLibrary.Core.Rpc;

// ── Authentication ─────────────────────────────────────────────────────────────

/// <summary>
/// ONC RPC opaque authentication credential or verifier blob.
/// Most calls use AUTH_NONE (empty) or AUTH_UNIX (UID/GID blob).
/// </summary>
public sealed record OpaqueAuth
{
    public AuthFlavor Flavor { get; init; }
    public byte[] Body { get; init; } = [];

    /// <summary>Pre-built AUTH_NONE credential (empty body).</summary>
    public static readonly OpaqueAuth None = new() { Flavor = AuthFlavor.None, Body = [] };

    public void Write(XdrWriter w)
    {
        w.WriteUInt32((uint)Flavor);
        w.WriteOpaqueVariable(Body);
    }

    public static OpaqueAuth Read(XdrReader r) => new()
    {
        Flavor = (AuthFlavor)r.ReadUInt32(),
        Body   = r.ReadOpaqueVariable()
    };
}

// ── RPC Call Body ─────────────────────────────────────────────────────────────

/// <summary>
/// The body of an ONC RPC CALL message (RFC 5531 §9.2).
/// Contains the program/version/procedure triple plus credentials.
/// </summary>
public sealed record RpcCallBody
{
    public uint RpcVersion { get; init; } = 2;     // ONC RPC is always version 2
    public uint Program    { get; init; }
    public uint Version    { get; init; }
    public uint Procedure  { get; init; }
    public OpaqueAuth Credentials { get; init; } = OpaqueAuth.None;
    public OpaqueAuth Verifier    { get; init; } = OpaqueAuth.None;

    public void Write(XdrWriter w)
    {
        w.WriteUInt32(RpcVersion);
        w.WriteUInt32(Program);
        w.WriteUInt32(Version);
        w.WriteUInt32(Procedure);
        Credentials.Write(w);
        Verifier.Write(w);
    }

    public static RpcCallBody Read(XdrReader r) => new()
    {
        RpcVersion  = r.ReadUInt32(),
        Program     = r.ReadUInt32(),
        Version     = r.ReadUInt32(),
        Procedure   = r.ReadUInt32(),
        Credentials = OpaqueAuth.Read(r),
        Verifier    = OpaqueAuth.Read(r)
    };
}

// ── RPC Reply Body ─────────────────────────────────────────────────────────────

/// <summary>
/// A successfully accepted RPC reply (accept_stat == SUCCESS).
/// The <see cref="Payload"/> is the raw XDR result bytes from the procedure.
/// </summary>
public sealed record RpcAcceptedReply
{
    public OpaqueAuth   Verifier { get; init; } = OpaqueAuth.None;
    public RpcAcceptStatus Status { get; init; }

    // For PROGRAM_MISMATCH: the acceptable version range
    public uint MismatchLow  { get; init; }
    public uint MismatchHigh { get; init; }

    // Raw procedure result bytes (only valid when Status == Success)
    public ReadOnlyMemory<byte> Payload { get; init; }

    public void Write(XdrWriter w)
    {
        Verifier.Write(w);
        w.WriteUInt32((uint)Status);
        if (Status == RpcAcceptStatus.ProgramMismatch)
        {
            w.WriteUInt32(MismatchLow);
            w.WriteUInt32(MismatchHigh);
        }
        // On success, the payload is written by the procedure handler directly
    }

    /// <summary>
    /// Reads an accepted reply from an XDR buffer.
    /// <paramref name="payloadStart"/> is the position AFTER the accept_stat field,
    /// so the remainder of the buffer is the procedure result.
    /// </summary>
    public static RpcAcceptedReply Read(XdrReader r)
    {
        var verifier = OpaqueAuth.Read(r);
        var status   = (RpcAcceptStatus)r.ReadUInt32();

        uint low = 0, high = 0;
        if (status == RpcAcceptStatus.ProgramMismatch)
        {
            low  = r.ReadUInt32();
            high = r.ReadUInt32();
        }

        // Remaining buffer bytes are the procedure payload (only used on success)
        // We return a zero-length array here since RpcMessage.DecodeReply
        // provides the correct reader; this Read method is only used for manual inspection.
        return new RpcAcceptedReply
        {
            Verifier      = verifier,
            Status        = status,
            MismatchLow   = low,
            MismatchHigh  = high,
            Payload       = Array.Empty<byte>()
        };
    }
}

// ── Full RPC Message ──────────────────────────────────────────────────────────

/// <summary>
/// Top-level ONC RPC message envelope (RFC 5531 §9).
/// Every message on the wire starts with [XID][MsgType][...body].
/// </summary>
public sealed class RpcMessage
{
    /// <summary>
    /// Transaction ID. The client picks a random XID per call; the server echoes it
    /// in the reply so the client can match async responses to outstanding calls.
    /// </summary>
    public uint Xid { get; set; }

    public RpcMessageType MessageType { get; set; }

    // Only one of these is populated, depending on MessageType
    public RpcCallBody?     Call  { get; set; }
    public RpcAcceptedReply? AcceptedReply { get; set; }
    public RpcReplyStatus   ReplyStatus   { get; set; }
    public RpcRejectStatus  RejectStatus  { get; set; }
    public RpcAuthStatus    AuthError     { get; set; }

    // ── Encoding ──────────────────────────────────────────────────────────────

    /// <summary>
    /// Serializes a CALL message including <paramref name="procedureArgs"/> payload.
    /// Returns the complete XDR-encoded bytes ready to be framed and sent.
    /// </summary>
    public static byte[] EncodeCall(
        uint xid,
        uint program,
        uint version,
        uint procedure,
        OpaqueAuth credentials,
        Action<XdrWriter> procedureArgs)
    {
        var w = new XdrWriter();
        w.WriteUInt32(xid);
        w.WriteUInt32((uint)RpcMessageType.Call);

        var body = new RpcCallBody
        {
            Program     = program,
            Version     = version,
            Procedure   = procedure,
            Credentials = credentials,
            Verifier    = OpaqueAuth.None
        };
        body.Write(w);
        procedureArgs(w);
        return w.GetBytes();
    }

    /// <summary>
    /// Serializes a successful REPLY message with the given procedure result.
    /// </summary>
    public static byte[] EncodeSuccessReply(uint xid, Action<XdrWriter> procedureResult)
    {
        var w = new XdrWriter();
        w.WriteUInt32(xid);
        w.WriteUInt32((uint)RpcMessageType.Reply);
        w.WriteUInt32((uint)RpcReplyStatus.Accepted);
        OpaqueAuth.None.Write(w);                         // verifier
        w.WriteUInt32((uint)RpcAcceptStatus.Success);
        procedureResult(w);
        return w.GetBytes();
    }

    /// <summary>
    /// Serializes an error REPLY message (procedure unavailable, garbage args, etc.).
    /// </summary>
    public static byte[] EncodeErrorReply(uint xid, RpcAcceptStatus status)
    {
        var w = new XdrWriter();
        w.WriteUInt32(xid);
        w.WriteUInt32((uint)RpcMessageType.Reply);
        w.WriteUInt32((uint)RpcReplyStatus.Accepted);
        OpaqueAuth.None.Write(w);
        w.WriteUInt32((uint)status);
        return w.GetBytes();
    }

    // ── Decoding ──────────────────────────────────────────────────────────────

    /// <summary>
    /// Parses the fixed RPC envelope (XID + type) and dispatches to CALL or REPLY decoding.
    /// Returns the XID, message type, and an XdrReader positioned at the body start.
    /// </summary>
    public static (uint Xid, RpcMessageType Type, RpcCallBody? Call, XdrReader BodyReader)
        DecodeHeader(ReadOnlyMemory<byte> raw)
    {
        var r   = new XdrReader(raw);
        var xid = r.ReadUInt32();
        var type = (RpcMessageType)r.ReadUInt32();

        RpcCallBody? call = null;
        if (type == RpcMessageType.Call)
            call = RpcCallBody.Read(r);

        return (xid, type, call, r);
    }

    /// <summary>
    /// Decodes a REPLY message body and returns the remaining payload reader.
    /// Throws <see cref="RpcException"/> for non-success accept statuses.
    /// </summary>
    public static XdrReader DecodeReply(XdrReader r)
    {
        var replyStatus = (RpcReplyStatus)r.ReadUInt32();
        if (replyStatus == RpcReplyStatus.Denied)
        {
            var rejectStatus = (RpcRejectStatus)r.ReadUInt32();
            throw new RpcException($"RPC call denied: {rejectStatus}");
        }

        // Skip the reply verifier — we don't validate it for AUTH_NONE/AUTH_UNIX
        OpaqueAuth.Read(r);

        var acceptStatus = (RpcAcceptStatus)r.ReadUInt32();
        if (acceptStatus != RpcAcceptStatus.Success)
            throw new RpcException($"RPC call not accepted: {acceptStatus}");

        return r; // caller reads procedure result from here
    }}

// ── Unix Credential Decoder ────────────────────────────────────────────────────

/// <summary>
/// Decoded AUTH_UNIX credential body (RFC 5531 §8.2).
/// Used to extract the caller's uid/gid for access control evaluation.
/// </summary>
public sealed record UnixCredential(
    uint Stamp,
    string MachineName,
    uint Uid,
    uint Gid,
    uint[] SupplementalGids)
{
    /// <summary>Credential representing an anonymous / unauthenticated caller.</summary>
    public static readonly UnixCredential Anonymous = new(0, "", 65534, 65534, []);

    /// <summary>Root credential (uid=0, gid=0).</summary>
    public static readonly UnixCredential Root = new(0, "", 0, 0, []);

    /// <summary>
    /// Attempts to decode an AUTH_UNIX credential body.
    /// Returns <see cref="Anonymous"/> if the credential is absent, malformed, or
    /// of a flavor other than AUTH_UNIX — this is safe because the server will then
    /// evaluate access as the nobody uid (65534), which has minimal privileges.
    /// </summary>
    public static UnixCredential Decode(OpaqueAuth auth)
    {
        if (auth.Flavor != AuthFlavor.Unix || auth.Body.Length == 0)
            return Anonymous;

        try
        {
            var r   = new NfsLibrary.Core.Xdr.XdrReader(auth.Body);
            var stamp       = r.ReadUInt32();
            var machineName = r.ReadString(255);
            var uid         = r.ReadUInt32();
            var gid         = r.ReadUInt32();
            var gidCount    = r.ReadUInt32();
            if (gidCount > 16) gidCount = 16; // NFS servers cap supplemental groups at 16
            var supplemental = new uint[gidCount];
            for (var i = 0; i < gidCount; i++)
                supplemental[i] = r.ReadUInt32();
            return new UnixCredential(stamp, machineName, uid, gid, supplemental);
        }
        catch
        {
            // Malformed credential body — treat as anonymous
            return Anonymous;
        }
    }

    /// <summary>
    /// Returns true if this credential has the given supplemental group id.
    /// </summary>
    public bool HasGid(uint gid)
        => Gid == gid || SupplementalGids.Contains(gid);
}
