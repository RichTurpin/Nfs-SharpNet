namespace NfsLibrary.Core.Rpc;

/// <summary>
/// Thrown when an ONC RPC call fails at the transport or protocol layer,
/// as opposed to an application-level NFS error (which uses <see cref="NfsLibrary.Nfs.V3.NfsException"/>).
/// </summary>
public sealed class RpcException(string message, Exception? inner = null)
    : Exception(message, inner);
