using NfsLibrary.Abstractions;
using NfsLibrary.Core.Rpc;
using NfsLibrary.Nfs.V3;

namespace NfsLibrary.Facades;

/// <summary>
/// A ready-to-use <see cref="INfsFileSystemProvider"/> that exposes a local directory as an
/// NFS v3 export. This is the default provider for <see cref="NfsServer"/> when you want to
/// serve local files over NFS without writing custom storage logic.
///
/// File handles are constructed from the SHA-256 hash of the absolute path, making them
/// stable across server restarts as long as files are not moved.
///
/// Example:
/// <code>
///   var provider = new LocalFileSystemProvider("/data/exports");
///   provider.AddExport("/exports/data", "/data/exports");
///   var server = new NfsServer(provider);
/// </code>
///
/// Implementation is split across several partial-class files by concern:
///   LocalFileSystemProvider.cs             — fields, constructors, export management
///   LocalFileSystemProvider.Attributes.cs  — GETATTR, SETATTR, LOOKUP, ACCESS, READLINK, FS stats
///   LocalFileSystemProvider.FileData.cs    — READ, WRITE
///   LocalFileSystemProvider.DirectoryOps.cs — CREATE, MKDIR, SYMLINK, REMOVE, RMDIR, RENAME, READDIR
///   LocalFileSystemProvider.Helpers.cs    — path resolution, handle management, P/Invoke helpers
/// </summary>
public sealed partial class LocalFileSystemProvider : INfsFileSystemProvider
{
    // Maps export path → local root directory path
    private readonly Dictionary<string, string> _exports = [];

    // Maps file handle (hex string) → absolute local path.
    // ConcurrentDictionary because multiple NFS clients can look up or create
    // handles simultaneously from different thread-pool tasks.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, string>
        _handleToPath = new();

    // Write verifier — assigned at startup; used by clients to detect server restarts.
    // Must be cryptographically random so clients can't predict or forge it.
    private readonly ulong _writeVerifier =
        System.Security.Cryptography.RandomNumberGenerator.GetBytes(8)
              .Aggregate(0UL, (acc, b) => (acc << 8) | b);

    private readonly ILogger<LocalFileSystemProvider> _logger;

    public LocalFileSystemProvider(ILogger<LocalFileSystemProvider>? logger = null)
    {
        _logger = logger ?? NullLogger<LocalFileSystemProvider>.Instance;
    }

    public LocalFileSystemProvider(string exportPath, string localRootPath,
        ILogger<LocalFileSystemProvider>? logger = null)
    {
        _logger = logger ?? NullLogger<LocalFileSystemProvider>.Instance;
        AddExport(exportPath, localRootPath);
    }

    // ── Export Management ─────────────────────────────────────────────────────

    /// <summary>
    /// Registers a local directory as an NFS export.
    /// <paramref name="exportPath"/> is the NFS path clients will mount.
    /// <paramref name="localRootPath"/> is the directory on this machine to expose.
    /// </summary>
    public void AddExport(string exportPath, string localRootPath)
    {
        if (!Directory.Exists(localRootPath))
            throw new DirectoryNotFoundException($"Export root not found: {localRootPath}");

        _exports[exportPath] = Path.GetFullPath(localRootPath);
    }

    public Task<IReadOnlyList<string>> GetExportsAsync(CancellationToken ct = default)
        => Task.FromResult<IReadOnlyList<string>>([.. _exports.Keys]);

    public Task<NfsFileHandle> GetRootHandleAsync(string exportPath, CancellationToken ct = default)
    {
        if (!_exports.TryGetValue(exportPath, out var localRoot))
        {
            _logger.LogWarning("Mount denied: unknown export '{ExportPath}'", exportPath);
            throw new NfsException(NfsStatus.AccessDenied, $"Export '{exportPath}' not found.");
        }

        return Task.FromResult(CreateHandleForPath(localRoot));
    }
}
