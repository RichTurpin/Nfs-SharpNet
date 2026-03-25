using System.Net;
using NfsLibrary.Abstractions;
using NfsLibrary.Core.Rpc;
using NfsLibrary.Nfs.Mount;
using NfsLibrary.Nfs.V3;
using NfsLibrary.Core.Xdr;

namespace NfsLibrary.Facades;

/// <summary>
/// High-level NFS v3 server. Exposes a local or custom file system over NFS v3.
///
/// Example:
/// <code>
///   var provider = new LocalFileSystemProvider("/data/exports");
///   provider.AddExport("/exports/data", "/data/exports");
///   var server = new NfsServer(provider);
///   await server.StartAsync();
/// </code>
/// </summary>
public sealed class NfsServer : IAsyncDisposable
{
    private readonly INfsFileSystemProvider _provider;
    private readonly NfsServerOptions       _options;
    private readonly ILoggerFactory         _loggerFactory;
    private readonly ILogger<NfsServer>     _logger;

    private RpcServer? _nfsRpcServer;
    private RpcServer? _mountRpcServer;

    public NfsServer(INfsFileSystemProvider provider, NfsServerOptions? options = null,
        ILoggerFactory? loggerFactory = null)
    {
        _provider      = provider;
        _options       = options ?? new NfsServerOptions();
        _loggerFactory = loggerFactory ?? NullLoggerFactory.Instance;
        _logger        = _loggerFactory.CreateLogger<NfsServer>();
    }

    // ── Lifecycle ─────────────────────────────────────────────────────────────

    /// <summary>Starts the NFS v3 daemon and mount daemon.</summary>
    public async Task StartAsync(CancellationToken ct = default)
    {
        _nfsRpcServer = new RpcServer(
            _options.BindAddress, _options.NfsPort, _options.MaxConnections,
            _loggerFactory.CreateLogger<RpcServer>());

        new NfsV3Server(_provider, _loggerFactory.CreateLogger<NfsV3Server>())
            .Register(_nfsRpcServer);

        await _nfsRpcServer.StartAsync(ct).ConfigureAwait(false);
        _logger.LogInformation(
            "NFS v3 server started on {Address}:{NfsPort} (mount port: {MountPort})",
            _options.BindAddress, _options.NfsPort, _options.MountPort);

        _mountRpcServer = new RpcServer(
            _options.BindAddress, _options.MountPort, _options.MaxConnections,
            _loggerFactory.CreateLogger<RpcServer>());
        RegisterMountProcedures(_mountRpcServer);
        await _mountRpcServer.StartAsync(ct).ConfigureAwait(false);
    }

    /// <summary>Stops both the NFS daemon and mount daemon.</summary>
    public async Task StopAsync()
    {
        _logger.LogInformation("NFS server stopping");
        if (_nfsRpcServer   is not null) await _nfsRpcServer.StopAsync().ConfigureAwait(false);
        if (_mountRpcServer is not null) await _mountRpcServer.StopAsync().ConfigureAwait(false);
    }

    // ── Mount Protocol ────────────────────────────────────────────────────────

    private void RegisterMountProcedures(RpcServer mountServer)
    {
        var procedures = new Dictionary<uint, RpcProcedureHandler>
        {
            [MountProcedures.Null]    = (_, _) => Task.CompletedTask,
            [MountProcedures.Mnt]     = HandleMountAsync,
            [MountProcedures.Umnt]    = HandleUnmountAsync,
            [MountProcedures.UmntAll] = (_, _) => Task.CompletedTask,
            [MountProcedures.Export]  = HandleExportAsync,
        };
        // Register only MOUNT v3 (used by NFS v3 clients)
        mountServer.RegisterProgram(100005, version: 3, procedures);
    }

    private async Task HandleMountAsync(RpcCallContext ctx, XdrWriter w)
    {
        var exportPath = ctx.ArgsReader.ReadString();
        _logger.LogInformation("MOUNT request from {Client} for {Export}",
            ctx.ClientEndPoint, exportPath);
        try
        {
            var handle = await _provider.GetRootHandleAsync(exportPath).ConfigureAwait(false);
            w.WriteUInt32((uint)MountStatus.Ok);
            w.WriteOpaqueVariable(handle.Data);
            w.WriteUInt32(2); w.WriteUInt32(0); w.WriteUInt32(1); // supported auth flavors
        }
        catch (NfsException ex)
        {
            _logger.LogWarning("MOUNT denied for {Export}: {Status}", exportPath, ex.Status);
            w.WriteUInt32((uint)ex.Status);
        }
    }

    private Task HandleUnmountAsync(RpcCallContext ctx, XdrWriter w)
    {
        var path = ctx.ArgsReader.ReadString();
        _logger.LogInformation("UMOUNT from {Client} for {Path}", ctx.ClientEndPoint, path);
        return Task.CompletedTask;
    }

    private async Task HandleExportAsync(RpcCallContext ctx, XdrWriter w)
    {
        foreach (var export in await _provider.GetExportsAsync().ConfigureAwait(false))
        {
            w.WriteBool(true);
            w.WriteString(export);
            w.WriteBool(false); // empty group list (no access restrictions)
        }
        w.WriteBool(false); // end of export list
    }

    // ── Disposal ──────────────────────────────────────────────────────────────

    public async ValueTask DisposeAsync() => await StopAsync().ConfigureAwait(false);
}

// ── Options ───────────────────────────────────────────────────────────────────

/// <summary>Configuration options for <see cref="NfsServer"/>.</summary>
public sealed class NfsServerOptions
{
    /// <summary>IP address to bind to. Defaults to all interfaces.</summary>
    public IPAddress BindAddress { get; set; } = IPAddress.Any;

    /// <summary>NFS daemon port. Standard is 2049.</summary>
    public int NfsPort { get; set; } = 2049;

    /// <summary>Mount daemon port. Standard is 635.</summary>
    public int MountPort { get; set; } = 635;

    /// <summary>
    /// Maximum number of simultaneous TCP connections accepted by each RPC server
    /// (NFS daemon and mount daemon are counted separately).
    /// Defaults to 256. Set to 0 for unlimited (not recommended).
    /// </summary>
    public int MaxConnections { get; set; } = 256;
}
