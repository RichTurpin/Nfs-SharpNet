using FluentAssertions;
using NfsLibrary.Core.Rpc;
using NfsLibrary.Core.Xdr;
using NfsLibrary.Facades;
using NfsLibrary.Nfs.V3;
using Xunit;

namespace NfsLibrary.Tests;

/// <summary>
/// UnixCredential AUTH_UNIX decoding (Issue 4) and the full POSIX
/// permission matrix tested via LocalFileSystemProvider.CheckAccessAsync.
/// </summary>
public sealed class UnixCredentialTests
{
    // ── decoder ───────────────────────────────────────────────────────────────

    [Fact]
    public void Decode_AuthNone_Returns_Anonymous()
    {
        var cred = UnixCredential.Decode(OpaqueAuth.None);
        cred.Uid.Should().Be(65534u);
        cred.Gid.Should().Be(65534u);
    }

    [Fact]
    public void Decode_ValidAuthUnix_Parses_All_Fields()
    {
        var auth = BuildAuthUnix(stamp: 42, machine: "client",
                                 uid: 1000, gid: 1000, gids: [2000, 3000]);
        var cred = UnixCredential.Decode(auth);

        cred.Stamp.Should().Be(42u);
        cred.MachineName.Should().Be("client");
        cred.Uid.Should().Be(1000u);
        cred.Gid.Should().Be(1000u);
        cred.SupplementalGids.Should().Equal(2000u, 3000u);
    }

    [Fact]
    public void Decode_EmptySupplementalGids_Returns_EmptyArray()
        => UnixCredential.Decode(BuildAuthUnix(uid: 500, gid: 500, gids: []))
                         .SupplementalGids.Should().BeEmpty();

    [Fact]
    public void Decode_MoreThan16_SupplementalGids_Is_Capped()
    {
        var many = Enumerable.Range(1, 20).Select(i => (uint)i).ToArray();
        UnixCredential.Decode(BuildAuthUnix(uid: 1, gid: 1, gids: many))
                      .SupplementalGids.Length.Should().BeLessThanOrEqualTo(16);
    }

    [Fact]
    public void Decode_CorruptBody_Returns_Anonymous()
    {
        var auth = new OpaqueAuth { Flavor = AuthFlavor.Unix, Body = [0x00, 0x01] };
        var cred = UnixCredential.Decode(auth);
        cred.Uid.Should().Be(UnixCredential.Anonymous.Uid);
        cred.Gid.Should().Be(UnixCredential.Anonymous.Gid);
    }

    [Fact]
    public void Decode_EmptyBody_Returns_Anonymous()
        => UnixCredential.Decode(new OpaqueAuth { Flavor = AuthFlavor.Unix, Body = [] })
                         .Uid.Should().Be(65534u);

    // ── HasGid ────────────────────────────────────────────────────────────────

    [Fact]
    public void HasGid_PrimaryGid_IsTrue()
        => new UnixCredential(0, "", 1000, 1000, [2000]).HasGid(1000).Should().BeTrue();

    [Fact]
    public void HasGid_SupplementalGid_IsTrue()
        => new UnixCredential(0, "", 1000, 1000, [2000, 3000]).HasGid(3000).Should().BeTrue();

    [Fact]
    public void HasGid_UnknownGid_IsFalse()
        => new UnixCredential(0, "", 1000, 1000, [2000]).HasGid(9999).Should().BeFalse();

    // ── POSIX access check via LocalFileSystemProvider ────────────────────────
    //
    // mode legend (permission bits only):
    //   0x81A4 = regular 0644  rw-r--r--
    //   0x81B6 = regular 0666  rw-rw-rw-
    //   0x8180 = regular 0600  rw-------
    //   0x81A0 = regular 0640  rw-r-----
    //
    // columns: mode | fileUid | fileGid | callerUid | callerGid | expectRead | expectWrite

    [Theory]
    [InlineData(0x81A4u, 1000u, 1000u,  1000u, 1000u, true,  true )]  // owner, 0644 (owner has rw → Modify granted)
    [InlineData(0x81B6u, 1000u, 1000u,  1000u, 1000u, true,  true )]  // owner, 0666
    [InlineData(0x81A4u, 1000u, 1000u,  2000u, 1000u, true,  false)]  // group, 0644
    [InlineData(0x81A4u, 1000u, 1000u,  9000u, 9000u, true,  false)]  // other, 0644
    [InlineData(0x8180u, 1000u, 1000u,  9000u, 9000u, false, false)]  // other, 0600 denied
    public async Task CheckAccess_Permission_Matrix(
        uint mode, uint fileUid, uint fileGid,
        uint callerUid, uint callerGid,
        bool expectRead, bool expectWrite)
    {
        using var dir    = new TempDirectory();
        var provider     = new LocalFileSystemProvider("/", dir.Path);
        var root         = await provider.GetRootHandleAsync("/");

        await provider.CreateAsync(root, "f.txt", CreateMode.Unchecked,
            new NfsSettableAttributes { Mode = mode, Uid = fileUid, Gid = fileGid });

        var handle = (await provider.LookupAsync(root, "f.txt")).Handle!;
        var caller = new UnixCredential(0, "h", callerUid, callerGid, []);
        var (_, granted) = await provider.CheckAccessAsync(
            handle, NfsAccessFlags.Read | NfsAccessFlags.Modify, caller);

        granted.HasFlag(NfsAccessFlags.Read)  .Should().Be(expectRead,  "Read");
        granted.HasFlag(NfsAccessFlags.Modify).Should().Be(expectWrite, "Modify");
    }

    [Fact]
    public async Task CheckAccess_Root_Bypasses_All_Restrictions()
    {
        using var dir = new TempDirectory();
        var provider  = new LocalFileSystemProvider("/", dir.Path);
        var root      = await provider.GetRootHandleAsync("/");

        await provider.CreateAsync(root, "private.txt", CreateMode.Unchecked,
            new NfsSettableAttributes { Mode = 0x8180u }); // 0600 – owner only

        var handle = (await provider.LookupAsync(root, "private.txt")).Handle!;
        var (_, granted) = await provider.CheckAccessAsync(
            handle, NfsAccessFlags.Read | NfsAccessFlags.Modify, UnixCredential.Root);

        granted.HasFlag(NfsAccessFlags.Read)  .Should().BeTrue("root can always read");
        granted.HasFlag(NfsAccessFlags.Modify).Should().BeTrue("root can always write");
    }

    [Fact]
    public async Task CheckAccess_SupplementalGroup_Grants_GroupBits()
    {
        using var dir = new TempDirectory();
        var provider  = new LocalFileSystemProvider("/", dir.Path);
        var root      = await provider.GetRootHandleAsync("/");

        // uid=1000 gid=500 mode=0640 → owner rw, group r, other none
        await provider.CreateAsync(root, "grp.txt", CreateMode.Unchecked,
            new NfsSettableAttributes { Mode = 0x81A0u, Uid = 1000u, Gid = 500u });

        var handle = (await provider.LookupAsync(root, "grp.txt")).Handle!;
        // caller is uid=2000 (not owner), primary gid=2000, but supplemental gid=500
        var caller = new UnixCredential(0, "h", 2000, 2000, [500]);
        var (_, granted) = await provider.CheckAccessAsync(
            handle, NfsAccessFlags.Read | NfsAccessFlags.Modify, caller);

        granted.HasFlag(NfsAccessFlags.Read)  .Should().BeTrue ("group read granted");
        granted.HasFlag(NfsAccessFlags.Modify).Should().BeFalse("group write bit not set");
    }

    // ── helper ────────────────────────────────────────────────────────────────

    private static OpaqueAuth BuildAuthUnix(
        uint stamp = 0, string machine = "test",
        uint uid = 1000, uint gid = 1000, uint[]? gids = null)
    {
        gids ??= [];
        var w = new XdrWriter();
        w.WriteUInt32(stamp);
        w.WriteString(machine);
        w.WriteUInt32(uid);
        w.WriteUInt32(gid);
        w.WriteUInt32((uint)Math.Min(gids.Length, 16));
        foreach (var g in gids.Take(16)) w.WriteUInt32(g);
        return new OpaqueAuth { Flavor = AuthFlavor.Unix, Body = w.GetBytes() };
    }
}
