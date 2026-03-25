using NfsLibrary.Core.Xdr;

namespace NfsLibrary.Core.Rpc;

/// <summary>
/// Client for the ONC RPC Port Mapper (rpcbind) service, which runs on
/// every NFS server at port 111 and maps (program, version, protocol) tuples
/// to the actual port the program is listening on.
///
/// This allows NFS clients to discover the mount daemon port dynamically,
/// rather than hardcoding it.
/// </summary>
public sealed class PortMapperClient : IAsyncDisposable
{
    private readonly RpcClient _rpc;

    private PortMapperClient(RpcClient rpc) => _rpc = rpc;

    /// <summary>Connects to the portmapper on the given host (port 111).</summary>
    public static async Task<PortMapperClient> ConnectAsync(
        string host,
        CancellationToken ct = default)
    {
        var rpc = await RpcClient.ConnectAsync(host, RpcPorts.PortMapper, ct: ct)
                                 .ConfigureAwait(false);
        return new PortMapperClient(rpc);
    }

    /// <summary>
    /// Queries the portmapper for the TCP port of the given (program, version).
    /// Returns 0 if the program is not registered.
    /// </summary>
    public async Task<int> GetPortAsync(
        uint program,
        uint version,
        PortMapperProtocol protocol = PortMapperProtocol.Tcp,
        CancellationToken ct = default)
    {
        // GETPORT call args: program, version, protocol, port (always 0 in queries)
        var result = await _rpc.CallAsync(
            RpcProgramNumbers.PortMapper,
            version:   2,           // portmapper is always version 2
            procedure: PortMapperProcedures.GetPort,
            writeArgs: w =>
            {
                w.WriteUInt32(program);
                w.WriteUInt32(version);
                w.WriteUInt32((uint)protocol);
                w.WriteUInt32(0); // port field (unused in GETPORT query)
            },
            ct).ConfigureAwait(false);

        return (int)result.ReadUInt32();
    }

    /// <summary>
    /// Resolves the NFS mount daemon port. Falls back to the well-known
    /// default (635) if the portmapper is unavailable.
    /// </summary>
    public async Task<int> GetMountPortAsync(CancellationToken ct = default)
    {
        var port = await GetPortAsync(RpcProgramNumbers.NfsMount, version: 3, ct: ct)
                        .ConfigureAwait(false);
        return port == 0 ? RpcPorts.Mount : port;
    }

    /// <summary>Returns the NFS port (almost always 2049).</summary>
    public async Task<int> GetNfsPortAsync(CancellationToken ct = default)
    {
        var port = await GetPortAsync(RpcProgramNumbers.Nfs, version: 3, ct: ct)
                        .ConfigureAwait(false);
        return port == 0 ? RpcPorts.Nfs : port;
    }

    public ValueTask DisposeAsync() => _rpc.DisposeAsync();
}
