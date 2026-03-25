namespace NfsLibrary.Nfs.V3;

/// <summary>
/// Thrown when an NFS procedure returns a non-OK status code.
/// This is an application-level error (the RPC call itself succeeded),
/// as opposed to <see cref="NfsLibrary.Core.Rpc.RpcException"/> which
/// indicates a transport or protocol failure.
/// </summary>
public sealed class NfsException(NfsStatus status, string? detail = null)
    : Exception(detail ?? $"NFS error: {status} ({(uint)status})")
{
    /// <summary>The NFS status code returned by the server.</summary>
    public NfsStatus Status { get; } = status;

    /// <summary>Optional human-readable detail string supplied at throw site. May be null.</summary>
    public string? Detail { get; } = detail;
}
