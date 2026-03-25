using NfsLibrary.Core.Xdr;

namespace NfsLibrary.Core.Rpc;

/// <summary>
/// Builds ONC RPC authentication credential blobs.
/// NFS most commonly uses AUTH_UNIX, which carries UID, GID, and supplemental groups.
/// </summary>
public static class AuthCredentialFactory
{
    /// <summary>
    /// Returns an AUTH_NONE credential (no authentication).
    /// Suitable for accessing publicly exported NFS shares.
    /// </summary>
    public static OpaqueAuth CreateNone() => OpaqueAuth.None;

    /// <summary>
    /// Creates an AUTH_UNIX credential (flavor = 1).
    /// This is the standard credential used by NFS v2 and v3.
    /// The server maps UID/GID to its own access control.
    /// </summary>
    /// <param name="machineName">Hostname of the client machine.</param>
    /// <param name="uid">Unix user ID of the caller.</param>
    /// <param name="gid">Unix group ID of the caller.</param>
    /// <param name="supplementalGids">
    ///   Additional group memberships. NFS servers typically accept up to 16.
    ///   Pass an empty array if none.
    /// </param>
    /// <param name="stamp">
    ///   Arbitrary timestamp (seconds). Conventionally set to the process start time
    ///   or a random value; used loosely for credential freshness.
    /// </param>
    public static OpaqueAuth CreateUnix(
        string machineName,
        uint uid,
        uint gid,
        uint[] supplementalGids,
        uint? stamp = null)
    {
        // AUTH_UNIX body is itself XDR-encoded:
        //   uint32  stamp
        //   string  machinename<255>
        //   uint32  uid
        //   uint32  gid
        //   uint32  gids<16>     (length-prefixed array)
        var w = new XdrWriter();
        w.WriteUInt32(stamp ?? (uint)DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        w.WriteString(machineName);
        w.WriteUInt32(uid);
        w.WriteUInt32(gid);

        // Write supplemental GIDs (capped at 16 to comply with common NFS server limits)
        var gids = supplementalGids.Take(16).ToArray();
        w.WriteUInt32((uint)gids.Length);
        foreach (var g in gids)
            w.WriteUInt32(g);

        return new OpaqueAuth { Flavor = AuthFlavor.Unix, Body = w.GetBytes() };
    }

    /// <summary>
    /// Creates an AUTH_UNIX credential for the current operating system user.
    /// On non-Unix platforms (Windows), UID/GID default to 0 (root equivalent).
    /// </summary>
    public static OpaqueAuth CreateForCurrentUser()
    {
        // Environment.UserName is available cross-platform.
        // On real Unix, you'd P/Invoke getuid()/getgid(); we use sensible defaults here.
        var machineName = Environment.MachineName;
        var uid  = (uint)GetCurrentUid();
        var gid  = (uint)GetCurrentGid();
        return CreateUnix(machineName, uid, gid, []);
    }

    // ── Platform UID/GID helpers ──────────────────────────────────────────────

    private static int GetCurrentUid()
    {
        // On Linux/macOS we can read /proc/self/status or use a P/Invoke.
        // For portability we attempt to parse the environment.
        if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
        {
            // Try to read UID from /proc/self/status (Linux only)
            try
            {
                var status = File.ReadAllLines("/proc/self/status");
                var uidLine = status.FirstOrDefault(l => l.StartsWith("Uid:", StringComparison.Ordinal));
                if (uidLine != null)
                {
                    var parts = uidLine.Split('\t', StringSplitOptions.RemoveEmptyEntries);
                    if (parts.Length >= 2 && int.TryParse(parts[1], out var uid))
                        return uid;
                }
            }
            catch { /* fall through to default */ }
        }

        // On Windows or fallback: use 0 (root). Callers can provide explicit UIDs.
        return 0;
    }

    private static int GetCurrentGid()
    {
        if (OperatingSystem.IsLinux())
        {
            try
            {
                var status = File.ReadAllLines("/proc/self/status");
                var gidLine = status.FirstOrDefault(l => l.StartsWith("Gid:", StringComparison.Ordinal));
                if (gidLine != null)
                {
                    var parts = gidLine.Split('\t', StringSplitOptions.RemoveEmptyEntries);
                    if (parts.Length >= 2 && int.TryParse(parts[1], out var gid))
                        return gid;
                }
            }
            catch { /* fall through */ }
        }
        return 0;
    }
}
