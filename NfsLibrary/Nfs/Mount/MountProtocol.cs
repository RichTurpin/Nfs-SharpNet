using NfsLibrary.Core.Rpc;
using NfsLibrary.Core.Xdr;

namespace NfsLibrary.Nfs.Mount;

// ── Mount Status Codes ────────────────────────────────────────────────────────

/// <summary>Mount protocol status codes (mountstat3 in RFC 1813).</summary>
public enum MountStatus : uint
{
    Ok            = 0,
    PermissionDenied = 1,
    NoEntity      = 2,
    IoError       = 5,
    AccessDenied  = 13,
    NotDirectory  = 20,
    InvalidArgument = 22,
    NameTooLong   = 63,
    NotSupported  = 10004,
    ServerFault   = 10006
}

// ── Mount Procedure Numbers ───────────────────────────────────────────────────

/// <summary>Mount protocol (program 100005, version 3) procedure numbers.</summary>
public static class MountProcedures
{
    public const uint Null   = 0;
    public const uint Mnt    = 1; // mount a path → returns root file handle
    public const uint Dump   = 2; // list currently mounted paths
    public const uint Umnt   = 3; // unmount a path
    public const uint UmntAll = 4; // unmount all
    public const uint Export = 5; // list exported paths
}

// ── Mount Types ───────────────────────────────────────────────────────────────

/// <summary>
/// An export entry returned by the EXPORT procedure.
/// Lists a single exported path and which clients may access it.
/// </summary>
public sealed record MountExportEntry(string Directory, string[] Groups);

// ── Mount Client ──────────────────────────────────────────────────────────────

/// <summary>
/// Client for the NFS MOUNT protocol (RFC 1813 Appendix I).
/// The mount daemon runs separately from the NFS daemon and is responsible
/// for issuing root file handles when a client mounts an export.
///
/// Typical usage:
/// <code>
///   await using var mountClient = await MountClient.ConnectAsync(host);
///   var rootHandle = await mountClient.MountAsync("/export/path");
///   // Use rootHandle with NfsV3Client...
///   await mountClient.UnmountAsync("/export/path");
/// </code>
/// </summary>
public sealed class MountClient : IAsyncDisposable
{
    private readonly RpcClient _rpc;

    private const uint MountProgram = 100005;
    private const uint MountVersion = 3;

    private MountClient(RpcClient rpc) => _rpc = rpc;

    // ── Factory ───────────────────────────────────────────────────────────────

    /// <summary>
    /// Connects to the mount daemon on <paramref name="host"/> at the given port.
    /// If <paramref name="port"/> is 0, the portmapper is queried to discover it.
    /// </summary>
    public static async Task<MountClient> ConnectAsync(
        string host,
        int port = 0,
        OpaqueAuth? credentials = null,
        CancellationToken ct = default)
    {
        if (port == 0)
            port = await ResolvePortAsync(host, ct).ConfigureAwait(false);

        var rpc = await RpcClient.ConnectAsync(host, port, credentials, ct).ConfigureAwait(false);
        return new MountClient(rpc);
    }

    private static async Task<int> ResolvePortAsync(string host, CancellationToken ct)
    {
        try
        {
            await using var pm = await PortMapperClient.ConnectAsync(host, ct).ConfigureAwait(false);
            return await pm.GetMountPortAsync(ct).ConfigureAwait(false);
        }
        catch
        {
            // Portmapper unavailable — fall back to well-known default
            return 635;
        }
    }

    // ── Public API ─────────────────────────────────────────────────────────────

    /// <summary>
    /// Mounts the export at <paramref name="exportPath"/> and returns its root file handle.
    /// Throws <see cref="MountException"/> if the server rejects the mount request.
    /// </summary>
    public async Task<V3.NfsFileHandle> MountAsync(string exportPath, CancellationToken ct = default)
    {
        var r = await _rpc.CallAsync(MountProgram, MountVersion, MountProcedures.Mnt,
            w => w.WriteString(exportPath), ct).ConfigureAwait(false);

        var status = (MountStatus)r.ReadUInt32();
        if (status != MountStatus.Ok)
            throw new MountException(status, $"Mount of '{exportPath}' failed: {status}");

        var handle    = new V3.NfsFileHandle(r.ReadOpaqueVariable());
        // Skip the auth_flavors array (we just take the handle)
        var flavorCount = (int)r.ReadUInt32();
        for (var i = 0; i < flavorCount; i++)
            r.ReadUInt32();

        return handle;
    }

    /// <summary>Informs the server that the client is done with this export.</summary>
    public async Task UnmountAsync(string exportPath, CancellationToken ct = default)
    {
        await _rpc.CallAsync(MountProgram, MountVersion, MountProcedures.Umnt,
            w => w.WriteString(exportPath), ct).ConfigureAwait(false);
    }

    /// <summary>Asks the server to unmount all exports for this client.</summary>
    public async Task UnmountAllAsync(CancellationToken ct = default)
    {
        await _rpc.CallAsync(MountProgram, MountVersion, MountProcedures.UmntAll,
            _ => { }, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Returns the list of exports the server is willing to share.
    /// Useful for discovering available paths before mounting.
    /// </summary>
    public async Task<MountExportEntry[]> GetExportsAsync(CancellationToken ct = default)
    {
        var r = await _rpc.CallAsync(MountProgram, MountVersion, MountProcedures.Export,
            _ => { }, ct).ConfigureAwait(false);

        var exports = new List<MountExportEntry>();

        // Exports are encoded as a linked list: [value-follows][entry]*[0]
        while (r.ReadBool())
        {
            var directory = r.ReadString();
            var groups    = new List<string>();

            // Group list is also a linked list
            while (r.ReadBool())
                groups.Add(r.ReadString());

            exports.Add(new MountExportEntry(directory, [..groups]));
        }

        return [..exports];
    }

    public ValueTask DisposeAsync() => _rpc.DisposeAsync();
}

/// <summary>Thrown when the mount daemon rejects a mount request.</summary>
public sealed class MountException(MountStatus status, string message)
    : Exception(message)
{
    public MountStatus Status { get; } = status;
}
