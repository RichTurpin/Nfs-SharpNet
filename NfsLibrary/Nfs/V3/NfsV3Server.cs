using NfsLibrary.Abstractions;
using NfsLibrary.Core.Rpc;
using NfsLibrary.Core.Xdr;

namespace NfsLibrary.Nfs.V3;

/// <summary>
/// NFS v3 server dispatch layer.
/// Registers all 22 NFS v3 procedures with the underlying <see cref="RpcServer"/>
/// and delegates each call to the provided <see cref="INfsFileSystemProvider"/>.
///
/// This class handles all wire encoding/decoding, allowing the file system
/// provider to focus purely on business logic.
/// </summary>
public sealed class NfsV3Server
{
    private const uint Program = 100003;
    private const uint Version = 3;

    private readonly INfsFileSystemProvider _fs;
    private readonly ILogger<NfsV3Server>   _logger;

    public NfsV3Server(INfsFileSystemProvider fileSystemProvider,
        ILogger<NfsV3Server>? logger = null)
    {
        _fs     = fileSystemProvider;
        _logger = logger ?? NullLogger<NfsV3Server>.Instance;
    }

    /// <summary>
    /// Registers all NFS v3 procedure handlers with the given RPC server.
    /// Call this once before starting the RPC server.
    /// </summary>
    public void Register(RpcServer rpcServer)
    {
        var procedures = new Dictionary<uint, RpcProcedureHandler>
        {
            [NfsV3Procedures.Null]        = HandleNullAsync,
            [NfsV3Procedures.GetAttr]     = HandleGetAttrAsync,
            [NfsV3Procedures.SetAttr]     = HandleSetAttrAsync,
            [NfsV3Procedures.Lookup]      = HandleLookupAsync,
            [NfsV3Procedures.Access]      = HandleAccessAsync,
            [NfsV3Procedures.ReadLink]    = HandleReadLinkAsync,
            [NfsV3Procedures.Read]        = HandleReadAsync,
            [NfsV3Procedures.Write]       = HandleWriteAsync,
            [NfsV3Procedures.Create]      = HandleCreateAsync,
            [NfsV3Procedures.MkDir]       = HandleMkDirAsync,
            [NfsV3Procedures.SymLink]     = HandleSymLinkAsync,
            [NfsV3Procedures.MkNod]       = HandleMkNodAsync,
            [NfsV3Procedures.Remove]      = HandleRemoveAsync,
            [NfsV3Procedures.RmDir]       = HandleRmDirAsync,
            [NfsV3Procedures.Link]        = HandleLinkAsync,
            [NfsV3Procedures.Rename]      = HandleRenameAsync,
            [NfsV3Procedures.ReadDir]     = HandleReadDirAsync,
            [NfsV3Procedures.ReadDirPlus] = HandleReadDirPlusAsync,
            [NfsV3Procedures.FsStat]      = HandleFsStatAsync,
            [NfsV3Procedures.FsInfo]      = HandleFsInfoAsync,
            [NfsV3Procedures.PathConf]    = HandlePathConfAsync,
            [NfsV3Procedures.Commit]      = HandleCommitAsync,
        };
        rpcServer.RegisterProgram(Program, Version, procedures);
    }

    // ── Logging helper ────────────────────────────────────────────────────────

    /// <summary>
    /// Logs an NFS error at the appropriate level:
    ///   Warning  — security-relevant denials (AccessDenied, path traversal)
    ///   Debug    — routine errors (NoEntity, StaleFileHandle, etc.)
    ///   Error    — unexpected non-NFS exceptions
    /// </summary>
    private void LogNfsError(string procedure, RpcCallContext ctx, NfsException ex)
    {
        if (ex.Status is NfsStatus.AccessDenied)
            _logger.LogWarning(
                "NFS v3 {Procedure} ACCESS DENIED from {Client}: {Detail}",
                procedure, ctx.ClientEndPoint, ex.Detail ?? ex.Status.ToString());
        else
            _logger.LogDebug(
                "NFS v3 {Procedure} from {Client} returned {Status}",
                procedure, ctx.ClientEndPoint, ex.Status);
    }

    private void LogUnexpected(string procedure, RpcCallContext ctx, Exception ex)
        => _logger.LogError(ex,
            "NFS v3 {Procedure} from {Client} threw unexpected exception",
            procedure, ctx.ClientEndPoint);

    // ── Procedure Handlers ────────────────────────────────────────────────────
    // Each handler: decode args → call provider → encode result.
    // On provider error, encode the NFS status and any required WCC data.

    private static Task HandleNullAsync(RpcCallContext ctx, XdrWriter w)
        => Task.CompletedTask; // NULL: no args, no result — used for health checks

    private async Task HandleGetAttrAsync(RpcCallContext ctx, XdrWriter w)
    {
        var handle = NfsFileHandle.Read(ctx.ArgsReader);
        try
        {
            var attrs = await _fs.GetAttributesAsync(handle).ConfigureAwait(false);
            w.WriteUInt32((uint)NfsStatus.Ok);
            attrs.Write(w);
        }
        catch (NfsException ex)
        {
            LogNfsError(nameof(HandleGetAttrAsync), ctx, ex);
            w.WriteUInt32((uint)ex.Status);
        }
        catch (Exception ex)
        {
            LogUnexpected(nameof(HandleGetAttrAsync), ctx, ex);
            w.WriteUInt32((uint)NfsStatus.ServerFault);
        }
    }

    private async Task HandleSetAttrAsync(RpcCallContext ctx, XdrWriter w)
    {
        var handle   = NfsFileHandle.Read(ctx.ArgsReader);
        var attrs    = NfsSettableAttributes.Read(ctx.ArgsReader);
        var hasGuard = ctx.ArgsReader.ReadBool();
        NfsTime? guard = hasGuard ? NfsTime.Read(ctx.ArgsReader) : null;

        _logger.LogDebug("NFS v3 SETATTR from {Client}", ctx.ClientEndPoint);
        try
        {
            var wcc = await _fs.SetAttributesAsync(handle, attrs, guard).ConfigureAwait(false);
            w.WriteUInt32((uint)NfsStatus.Ok);
            wcc.Write(w);
        }
        catch (NfsException ex)
        {
            LogNfsError(nameof(HandleSetAttrAsync), ctx, ex);
            w.WriteUInt32((uint)ex.Status);
            WccData.Empty.Write(w);
        }
        catch (Exception ex)
        {
            LogUnexpected(nameof(HandleSetAttrAsync), ctx, ex);
            w.WriteUInt32((uint)NfsStatus.ServerFault);
            WccData.Empty.Write(w);
        }
    }

    private async Task HandleLookupAsync(RpcCallContext ctx, XdrWriter w)
    {
        var dirHandle = NfsFileHandle.Read(ctx.ArgsReader);
        var name      = ctx.ArgsReader.ReadString(255);

        try
        {
            var result = await _fs.LookupAsync(dirHandle, name).ConfigureAwait(false);
            w.WriteUInt32((uint)NfsStatus.Ok);
            result.Handle!.Write(w);
            WriteOptionalAttrs(w, result.ObjectAttributes);
            WriteOptionalAttrs(w, result.DirectoryAttributes);
        }
        catch (NfsException ex)
        {
            LogNfsError(nameof(HandleLookupAsync), ctx, ex);
            w.WriteUInt32((uint)ex.Status);
            WriteOptionalAttrs(w, null);
        }
        catch (Exception ex)
        {
            LogUnexpected(nameof(HandleLookupAsync), ctx, ex);
            w.WriteUInt32((uint)NfsStatus.ServerFault);
            WriteOptionalAttrs(w, null);
        }
    }

    private async Task HandleAccessAsync(RpcCallContext ctx, XdrWriter w)
    {
        var handle    = NfsFileHandle.Read(ctx.ArgsReader);
        var requested = (NfsAccessFlags)ctx.ArgsReader.ReadUInt32();
        var caller    = UnixCredential.Decode(ctx.Call.Credentials);

        try
        {
            var (attrs, granted) = await _fs.CheckAccessAsync(handle, requested, caller)
                                            .ConfigureAwait(false);

            // Log when the granted flags are a strict subset of what was requested
            // (i.e. some access was silently denied via the permission bits).
            if (granted != requested)
                _logger.LogDebug(
                    "NFS v3 ACCESS from {Client} uid={Uid}: requested {Requested}, granted {Granted}",
                    ctx.ClientEndPoint, caller.Uid, requested, granted);

            w.WriteUInt32((uint)NfsStatus.Ok);
            WriteOptionalAttrs(w, attrs);
            w.WriteUInt32((uint)granted);
        }
        catch (NfsException ex)
        {
            LogNfsError(nameof(HandleAccessAsync), ctx, ex);
            w.WriteUInt32((uint)ex.Status);
            WriteOptionalAttrs(w, null);
        }
        catch (Exception ex)
        {
            LogUnexpected(nameof(HandleAccessAsync), ctx, ex);
            w.WriteUInt32((uint)NfsStatus.ServerFault);
            WriteOptionalAttrs(w, null);
        }
    }

    private async Task HandleReadLinkAsync(RpcCallContext ctx, XdrWriter w)
    {
        var handle = NfsFileHandle.Read(ctx.ArgsReader);
        try
        {
            var (attrs, target) = await _fs.ReadLinkAsync(handle).ConfigureAwait(false);
            w.WriteUInt32((uint)NfsStatus.Ok);
            WriteOptionalAttrs(w, attrs);
            w.WriteString(target);
        }
        catch (NfsException ex)
        {
            LogNfsError(nameof(HandleReadLinkAsync), ctx, ex);
            w.WriteUInt32((uint)ex.Status);
            WriteOptionalAttrs(w, null);
        }
        catch (Exception ex)
        {
            LogUnexpected(nameof(HandleReadLinkAsync), ctx, ex);
            w.WriteUInt32((uint)NfsStatus.ServerFault);
            WriteOptionalAttrs(w, null);
        }
    }

    private async Task HandleReadAsync(RpcCallContext ctx, XdrWriter w)
    {
        var handle = NfsFileHandle.Read(ctx.ArgsReader);
        var offset = ctx.ArgsReader.ReadUInt64();
        var count  = ctx.ArgsReader.ReadUInt32();

        _logger.LogDebug("NFS v3 READ from {Client}: offset={Offset} count={Count}",
            ctx.ClientEndPoint, offset, count);
        try
        {
            var result = await _fs.ReadAsync(handle, offset, count).ConfigureAwait(false);
            w.WriteUInt32((uint)NfsStatus.Ok);
            WriteOptionalAttrs(w, result.Attributes);
            w.WriteUInt32(result.Count);
            w.WriteBool(result.Eof);
            w.WriteOpaqueVariable(result.Data);
        }
        catch (NfsException ex)
        {
            LogNfsError(nameof(HandleReadAsync), ctx, ex);
            w.WriteUInt32((uint)ex.Status);
            WriteOptionalAttrs(w, null);
        }
        catch (Exception ex)
        {
            LogUnexpected(nameof(HandleReadAsync), ctx, ex);
            w.WriteUInt32((uint)NfsStatus.ServerFault);
            WriteOptionalAttrs(w, null);
        }
    }

    private async Task HandleWriteAsync(RpcCallContext ctx, XdrWriter w)
    {
        var handle    = NfsFileHandle.Read(ctx.ArgsReader);
        var offset    = ctx.ArgsReader.ReadUInt64();
        var count     = ctx.ArgsReader.ReadUInt32();
        var stability = (WriteStability)ctx.ArgsReader.ReadUInt32();
        var data      = ctx.ArgsReader.ReadOpaqueVariable();

        _logger.LogDebug("NFS v3 WRITE from {Client}: offset={Offset} count={Count} stability={Stability}",
            ctx.ClientEndPoint, offset, count, stability);
        try
        {
            var result = await _fs.WriteAsync(handle, offset, data, stability).ConfigureAwait(false);
            w.WriteUInt32((uint)NfsStatus.Ok);
            result.FileWcc.Write(w);
            w.WriteUInt32(result.Count);
            w.WriteUInt32((uint)result.Committed);
            w.WriteUInt64(result.Verifier);
        }
        catch (NfsException ex)
        {
            LogNfsError(nameof(HandleWriteAsync), ctx, ex);
            w.WriteUInt32((uint)ex.Status);
            WccData.Empty.Write(w);
        }
        catch (Exception ex)
        {
            LogUnexpected(nameof(HandleWriteAsync), ctx, ex);
            w.WriteUInt32((uint)NfsStatus.ServerFault);
            WccData.Empty.Write(w);
        }
    }

    private async Task HandleCreateAsync(RpcCallContext ctx, XdrWriter w)
    {
        var dirHandle = NfsFileHandle.Read(ctx.ArgsReader);
        var name      = ctx.ArgsReader.ReadString(255);
        var mode      = (CreateMode)ctx.ArgsReader.ReadUInt32();
        NfsSettableAttributes attrs;
        ulong exclusiveVerifier = 0;

        if (mode == CreateMode.Exclusive)
        {
            attrs = NfsSettableAttributes.Empty;
            exclusiveVerifier = ctx.ArgsReader.ReadUInt64();
        }
        else
        {
            attrs = NfsSettableAttributes.Read(ctx.ArgsReader);
        }

        _logger.LogDebug("NFS v3 CREATE from {Client}: name={Name} mode={Mode}",
            ctx.ClientEndPoint, name, mode);
        try
        {
            var result = await _fs.CreateAsync(dirHandle, name, mode, attrs, exclusiveVerifier)
                                  .ConfigureAwait(false);
            w.WriteUInt32((uint)NfsStatus.Ok);
            WriteOptionalHandle(w, result.Handle);
            WriteOptionalAttrs(w, result.Attributes);
            result.DirectoryWcc.Write(w);
        }
        catch (NfsException ex)
        {
            LogNfsError(nameof(HandleCreateAsync), ctx, ex);
            w.WriteUInt32((uint)ex.Status);
            WriteOptionalHandle(w, null);
            WriteOptionalAttrs(w, null);
            WccData.Empty.Write(w);
        }
        catch (Exception ex)
        {
            LogUnexpected(nameof(HandleCreateAsync), ctx, ex);
            w.WriteUInt32((uint)NfsStatus.ServerFault);
            WriteOptionalHandle(w, null);
            WriteOptionalAttrs(w, null);
            WccData.Empty.Write(w);
        }
    }

    private async Task HandleMkDirAsync(RpcCallContext ctx, XdrWriter w)
    {
        var parentHandle = NfsFileHandle.Read(ctx.ArgsReader);
        var name         = ctx.ArgsReader.ReadString(255);
        var attrs        = NfsSettableAttributes.Read(ctx.ArgsReader);

        _logger.LogDebug("NFS v3 MKDIR from {Client}: name={Name}", ctx.ClientEndPoint, name);
        try
        {
            var result = await _fs.MkDirAsync(parentHandle, name, attrs).ConfigureAwait(false);
            w.WriteUInt32((uint)NfsStatus.Ok);
            WriteOptionalHandle(w, result.Handle);
            WriteOptionalAttrs(w, result.Attributes);
            result.DirectoryWcc.Write(w);
        }
        catch (NfsException ex)
        {
            LogNfsError(nameof(HandleMkDirAsync), ctx, ex);
            w.WriteUInt32((uint)ex.Status);
            WriteOptionalHandle(w, null);
            WriteOptionalAttrs(w, null);
            WccData.Empty.Write(w);
        }
        catch (Exception ex)
        {
            LogUnexpected(nameof(HandleMkDirAsync), ctx, ex);
            w.WriteUInt32((uint)NfsStatus.ServerFault);
            WriteOptionalHandle(w, null);
            WriteOptionalAttrs(w, null);
            WccData.Empty.Write(w);
        }
    }

    private async Task HandleSymLinkAsync(RpcCallContext ctx, XdrWriter w)
    {
        var parentHandle = NfsFileHandle.Read(ctx.ArgsReader);
        var linkName     = ctx.ArgsReader.ReadString(255);
        var attrs        = NfsSettableAttributes.Read(ctx.ArgsReader);
        var target       = ctx.ArgsReader.ReadString();

        _logger.LogDebug("NFS v3 SYMLINK from {Client}: {LinkName} → {Target}",
            ctx.ClientEndPoint, linkName, target);
        try
        {
            var result = await _fs.SymLinkAsync(parentHandle, linkName, target, attrs)
                                  .ConfigureAwait(false);
            w.WriteUInt32((uint)NfsStatus.Ok);
            WriteOptionalHandle(w, result.Handle);
            WriteOptionalAttrs(w, result.Attributes);
            result.DirectoryWcc.Write(w);
        }
        catch (NfsException ex)
        {
            LogNfsError(nameof(HandleSymLinkAsync), ctx, ex);
            w.WriteUInt32((uint)ex.Status);
            WriteOptionalHandle(w, null);
            WriteOptionalAttrs(w, null);
            WccData.Empty.Write(w);
        }
        catch (Exception ex)
        {
            LogUnexpected(nameof(HandleSymLinkAsync), ctx, ex);
            w.WriteUInt32((uint)NfsStatus.ServerFault);
            WriteOptionalHandle(w, null);
            WriteOptionalAttrs(w, null);
            WccData.Empty.Write(w);
        }
    }

    private async Task HandleMkNodAsync(RpcCallContext ctx, XdrWriter w)
    {
        var parentHandle = NfsFileHandle.Read(ctx.ArgsReader);
        var name         = ctx.ArgsReader.ReadString(255);
        var type         = (NfsFileType)ctx.ArgsReader.ReadUInt32();

        NfsSettableAttributes attrs;
        uint rdevMajor = 0, rdevMinor = 0;

        if (type == NfsFileType.CharDevice || type == NfsFileType.BlockDevice)
        {
            attrs     = NfsSettableAttributes.Read(ctx.ArgsReader);
            rdevMajor = ctx.ArgsReader.ReadUInt32();
            rdevMinor = ctx.ArgsReader.ReadUInt32();
        }
        else if (type == NfsFileType.Socket || type == NfsFileType.Fifo)
        {
            attrs = NfsSettableAttributes.Read(ctx.ArgsReader);
        }
        else
        {
            attrs = NfsSettableAttributes.Empty;
        }

        _logger.LogDebug("NFS v3 MKNOD from {Client}: name={Name} type={Type}",
            ctx.ClientEndPoint, name, type);
        try
        {
            var result = await _fs.MkNodAsync(parentHandle, name, type, attrs, rdevMajor, rdevMinor)
                                  .ConfigureAwait(false);
            w.WriteUInt32((uint)NfsStatus.Ok);
            WriteOptionalHandle(w, result.Handle);
            WriteOptionalAttrs(w, result.Attributes);
            result.DirectoryWcc.Write(w);
        }
        catch (NfsException ex)
        {
            LogNfsError(nameof(HandleMkNodAsync), ctx, ex);
            w.WriteUInt32((uint)ex.Status);
            WriteOptionalHandle(w, null);
            WriteOptionalAttrs(w, null);
            WccData.Empty.Write(w);
        }
        catch (Exception ex)
        {
            LogUnexpected(nameof(HandleMkNodAsync), ctx, ex);
            w.WriteUInt32((uint)NfsStatus.ServerFault);
            WriteOptionalHandle(w, null);
            WriteOptionalAttrs(w, null);
            WccData.Empty.Write(w);
        }
    }

    private async Task HandleRemoveAsync(RpcCallContext ctx, XdrWriter w)
    {
        var dirHandle = NfsFileHandle.Read(ctx.ArgsReader);
        var name      = ctx.ArgsReader.ReadString(255);

        _logger.LogDebug("NFS v3 REMOVE from {Client}: name={Name}", ctx.ClientEndPoint, name);
        try
        {
            var wcc = await _fs.RemoveAsync(dirHandle, name).ConfigureAwait(false);
            w.WriteUInt32((uint)NfsStatus.Ok);
            wcc.Write(w);
        }
        catch (NfsException ex)
        {
            LogNfsError(nameof(HandleRemoveAsync), ctx, ex);
            w.WriteUInt32((uint)ex.Status);
            WccData.Empty.Write(w);
        }
        catch (Exception ex)
        {
            LogUnexpected(nameof(HandleRemoveAsync), ctx, ex);
            w.WriteUInt32((uint)NfsStatus.ServerFault);
            WccData.Empty.Write(w);
        }
    }

    private async Task HandleRmDirAsync(RpcCallContext ctx, XdrWriter w)
    {
        var parentHandle = NfsFileHandle.Read(ctx.ArgsReader);
        var name         = ctx.ArgsReader.ReadString(255);

        _logger.LogDebug("NFS v3 RMDIR from {Client}: name={Name}", ctx.ClientEndPoint, name);
        try
        {
            var wcc = await _fs.RmDirAsync(parentHandle, name).ConfigureAwait(false);
            w.WriteUInt32((uint)NfsStatus.Ok);
            wcc.Write(w);
        }
        catch (NfsException ex)
        {
            LogNfsError(nameof(HandleRmDirAsync), ctx, ex);
            w.WriteUInt32((uint)ex.Status);
            WccData.Empty.Write(w);
        }
        catch (Exception ex)
        {
            LogUnexpected(nameof(HandleRmDirAsync), ctx, ex);
            w.WriteUInt32((uint)NfsStatus.ServerFault);
            WccData.Empty.Write(w);
        }
    }

    private async Task HandleLinkAsync(RpcCallContext ctx, XdrWriter w)
    {
        var fileHandle   = NfsFileHandle.Read(ctx.ArgsReader);
        var parentHandle = NfsFileHandle.Read(ctx.ArgsReader);
        var linkName     = ctx.ArgsReader.ReadString(255);

        _logger.LogDebug("NFS v3 LINK from {Client}: name={Name}", ctx.ClientEndPoint, linkName);
        try
        {
            var (fileAttrs, parentWcc) = await _fs.LinkAsync(fileHandle, parentHandle, linkName)
                                                   .ConfigureAwait(false);
            w.WriteUInt32((uint)NfsStatus.Ok);
            WriteOptionalAttrs(w, fileAttrs);
            parentWcc.Write(w);
        }
        catch (NfsException ex)
        {
            LogNfsError(nameof(HandleLinkAsync), ctx, ex);
            w.WriteUInt32((uint)ex.Status);
            WriteOptionalAttrs(w, null);
            WccData.Empty.Write(w);
        }
        catch (Exception ex)
        {
            LogUnexpected(nameof(HandleLinkAsync), ctx, ex);
            w.WriteUInt32((uint)NfsStatus.ServerFault);
            WriteOptionalAttrs(w, null);
            WccData.Empty.Write(w);
        }
    }

    private async Task HandleRenameAsync(RpcCallContext ctx, XdrWriter w)
    {
        var fromDir  = NfsFileHandle.Read(ctx.ArgsReader);
        var fromName = ctx.ArgsReader.ReadString(255);
        var toDir    = NfsFileHandle.Read(ctx.ArgsReader);
        var toName   = ctx.ArgsReader.ReadString(255);

        _logger.LogDebug("NFS v3 RENAME from {Client}: {From} → {To}",
            ctx.ClientEndPoint, fromName, toName);
        try
        {
            var (fromWcc, toWcc) = await _fs.RenameAsync(fromDir, fromName, toDir, toName)
                                            .ConfigureAwait(false);
            w.WriteUInt32((uint)NfsStatus.Ok);
            fromWcc.Write(w);
            toWcc.Write(w);
        }
        catch (NfsException ex)
        {
            LogNfsError(nameof(HandleRenameAsync), ctx, ex);
            w.WriteUInt32((uint)ex.Status);
            WccData.Empty.Write(w);
            WccData.Empty.Write(w);
        }
        catch (Exception ex)
        {
            LogUnexpected(nameof(HandleRenameAsync), ctx, ex);
            w.WriteUInt32((uint)NfsStatus.ServerFault);
            WccData.Empty.Write(w);
            WccData.Empty.Write(w);
        }
    }

    private async Task HandleReadDirAsync(RpcCallContext ctx, XdrWriter w)
    {
        var dirHandle      = NfsFileHandle.Read(ctx.ArgsReader);
        var cookie         = ctx.ArgsReader.ReadUInt64();
        var cookieVerifier = ctx.ArgsReader.ReadUInt64();
        var count          = ctx.ArgsReader.ReadUInt32();

        try
        {
            var result = await _fs.ReadDirAsync(dirHandle, cookie, cookieVerifier, count)
                                  .ConfigureAwait(false);
            w.WriteUInt32((uint)NfsStatus.Ok);
            WriteOptionalAttrs(w, result.DirectoryAttributes);
            w.WriteUInt64(result.CookieVerifier);

            foreach (var entry in result.Entries)
            {
                w.WriteBool(true);
                w.WriteUInt64(entry.FileId);
                w.WriteString(entry.Name);
                w.WriteUInt64(entry.Cookie);
            }
            w.WriteBool(false);
            w.WriteBool(result.Eof);
        }
        catch (NfsException ex)
        {
            LogNfsError(nameof(HandleReadDirAsync), ctx, ex);
            w.WriteUInt32((uint)ex.Status);
            WriteOptionalAttrs(w, null);
        }
        catch (Exception ex)
        {
            LogUnexpected(nameof(HandleReadDirAsync), ctx, ex);
            w.WriteUInt32((uint)NfsStatus.ServerFault);
            WriteOptionalAttrs(w, null);
        }
    }

    private async Task HandleReadDirPlusAsync(RpcCallContext ctx, XdrWriter w)
    {
        var dirHandle      = NfsFileHandle.Read(ctx.ArgsReader);
        var cookie         = ctx.ArgsReader.ReadUInt64();
        var cookieVerifier = ctx.ArgsReader.ReadUInt64();
        var dirCount       = ctx.ArgsReader.ReadUInt32();
        var maxCount       = ctx.ArgsReader.ReadUInt32();

        try
        {
            var result = await _fs.ReadDirPlusAsync(
                dirHandle, cookie, cookieVerifier, dirCount, maxCount).ConfigureAwait(false);
            w.WriteUInt32((uint)NfsStatus.Ok);
            WriteOptionalAttrs(w, result.DirectoryAttributes);
            w.WriteUInt64(result.CookieVerifier);

            foreach (var entry in result.Entries)
            {
                w.WriteBool(true);
                w.WriteUInt64(entry.FileId);
                w.WriteString(entry.Name);
                w.WriteUInt64(entry.Cookie);
                WriteOptionalAttrs(w, entry.Attributes);
                WriteOptionalHandle(w, entry.Handle);
            }
            w.WriteBool(false);
            w.WriteBool(result.Eof);
        }
        catch (NfsException ex)
        {
            LogNfsError(nameof(HandleReadDirPlusAsync), ctx, ex);
            w.WriteUInt32((uint)ex.Status);
            WriteOptionalAttrs(w, null);
        }
        catch (Exception ex)
        {
            LogUnexpected(nameof(HandleReadDirPlusAsync), ctx, ex);
            w.WriteUInt32((uint)NfsStatus.ServerFault);
            WriteOptionalAttrs(w, null);
        }
    }

    private async Task HandleFsStatAsync(RpcCallContext ctx, XdrWriter w)
    {
        var handle = NfsFileHandle.Read(ctx.ArgsReader);
        try
        {
            var result = await _fs.GetFsStatAsync(handle).ConfigureAwait(false);
            w.WriteUInt32((uint)NfsStatus.Ok);
            WriteOptionalAttrs(w, result.Attributes);
            w.WriteUInt64(result.TotalBytes);
            w.WriteUInt64(result.FreeBytes);
            w.WriteUInt64(result.AvailableBytes);
            w.WriteUInt64(result.TotalFiles);
            w.WriteUInt64(result.FreeFiles);
            w.WriteUInt64(result.AvailableFiles);
            w.WriteUInt32(result.InvariantSeconds);
        }
        catch (NfsException ex)
        {
            LogNfsError(nameof(HandleFsStatAsync), ctx, ex);
            w.WriteUInt32((uint)ex.Status);
            WriteOptionalAttrs(w, null);
        }
        catch (Exception ex)
        {
            LogUnexpected(nameof(HandleFsStatAsync), ctx, ex);
            w.WriteUInt32((uint)NfsStatus.ServerFault);
            WriteOptionalAttrs(w, null);
        }
    }

    private async Task HandleFsInfoAsync(RpcCallContext ctx, XdrWriter w)
    {
        var handle = NfsFileHandle.Read(ctx.ArgsReader);
        try
        {
            var result = await _fs.GetFsInfoAsync(handle).ConfigureAwait(false);
            w.WriteUInt32((uint)NfsStatus.Ok);
            WriteOptionalAttrs(w, result.Attributes);
            w.WriteUInt32(result.RtMax);  w.WriteUInt32(result.RtPref);  w.WriteUInt32(result.RtMult);
            w.WriteUInt32(result.WtMax);  w.WriteUInt32(result.WtPref);  w.WriteUInt32(result.WtMult);
            w.WriteUInt32(result.DtPref);
            w.WriteUInt64(result.MaxFileSize);
            result.TimeDelta.Write(w);
            w.WriteUInt32(result.Properties);
        }
        catch (NfsException ex)
        {
            LogNfsError(nameof(HandleFsInfoAsync), ctx, ex);
            w.WriteUInt32((uint)ex.Status);
            WriteOptionalAttrs(w, null);
        }
        catch (Exception ex)
        {
            LogUnexpected(nameof(HandleFsInfoAsync), ctx, ex);
            w.WriteUInt32((uint)NfsStatus.ServerFault);
            WriteOptionalAttrs(w, null);
        }
    }

    private async Task HandlePathConfAsync(RpcCallContext ctx, XdrWriter w)
    {
        var handle = NfsFileHandle.Read(ctx.ArgsReader);
        try
        {
            var result = await _fs.GetPathConfAsync(handle).ConfigureAwait(false);
            w.WriteUInt32((uint)NfsStatus.Ok);
            WriteOptionalAttrs(w, result.Attributes);
            w.WriteUInt32(result.LinkMax);
            w.WriteUInt32(result.NameMax);
            w.WriteBool(result.NoTrunc);
            w.WriteBool(result.ChownRestricted);
            w.WriteBool(result.CaseInsensitive);
            w.WriteBool(result.CasePreserving);
        }
        catch (NfsException ex)
        {
            LogNfsError(nameof(HandlePathConfAsync), ctx, ex);
            w.WriteUInt32((uint)ex.Status);
            WriteOptionalAttrs(w, null);
        }
        catch (Exception ex)
        {
            LogUnexpected(nameof(HandlePathConfAsync), ctx, ex);
            w.WriteUInt32((uint)NfsStatus.ServerFault);
            WriteOptionalAttrs(w, null);
        }
    }

    private async Task HandleCommitAsync(RpcCallContext ctx, XdrWriter w)
    {
        var handle = NfsFileHandle.Read(ctx.ArgsReader);
        var offset = ctx.ArgsReader.ReadUInt64();
        var count  = ctx.ArgsReader.ReadUInt32();

        try
        {
            var (wcc, verifier) = await _fs.CommitAsync(handle, offset, count).ConfigureAwait(false);
            w.WriteUInt32((uint)NfsStatus.Ok);
            wcc.Write(w);
            w.WriteUInt64(verifier);
        }
        catch (NfsException ex)
        {
            LogNfsError(nameof(HandleCommitAsync), ctx, ex);
            w.WriteUInt32((uint)ex.Status);
            WccData.Empty.Write(w);
        }
        catch (Exception ex)
        {
            LogUnexpected(nameof(HandleCommitAsync), ctx, ex);
            w.WriteUInt32((uint)NfsStatus.ServerFault);
            WccData.Empty.Write(w);
        }
    }

    // ── Encoding helpers ──────────────────────────────────────────────────────

    private static void WriteOptionalAttrs(XdrWriter w, NfsFileAttributes? attrs)
    {
        if (attrs is null) { w.WriteBool(false); return; }
        w.WriteBool(true);
        attrs.Write(w);
    }

    private static void WriteOptionalHandle(XdrWriter w, NfsFileHandle? handle)
    {
        if (handle is null) { w.WriteBool(false); return; }
        w.WriteBool(true);
        handle.Write(w);
    }
}
