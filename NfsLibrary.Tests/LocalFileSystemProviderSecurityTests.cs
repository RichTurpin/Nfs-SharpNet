using FluentAssertions;
using NfsLibrary.Facades;
using NfsLibrary.Nfs.V3;
using Xunit;

namespace NfsLibrary.Tests;

/// <summary>
/// LocalFileSystemProvider security hardening:
///   Issue 1  – path traversal (SafeCombine)
///   Issue 5  – symlink target validation
///   Issue 6  – handle-map eviction on Remove / RmDir / Rename
///   Bonus    – stale handle, export enforcement, basic CRUD sanity
/// </summary>
public sealed class LocalFileSystemProviderSecurityTests : IDisposable
{
    private readonly TempDirectory          _dir;
    private readonly LocalFileSystemProvider _provider;
    private readonly NfsFileHandle          _root;

    public LocalFileSystemProviderSecurityTests()
    {
        _dir      = new TempDirectory();
        _provider = new LocalFileSystemProvider("/export", _dir.Path);
        _root     = _provider.GetRootHandleAsync("/export").GetAwaiter().GetResult();
    }

    public void Dispose() => _dir.Dispose();

    // ── path traversal ────────────────────────────────────────────────────────

    [Theory]
    [InlineData("../../etc/passwd")]
    [InlineData("../outside")]
    [InlineData("sub/../../etc")]
    public async Task Lookup_DotDot_Throws(string name)
    {
        await _provider.MkDirAsync(_root, "sub",
            new NfsSettableAttributes { Mode = 0x41EDu });
        var sub = (await _provider.LookupAsync(_root, "sub")).Handle!;

        await _provider.Awaiting(p => p.LookupAsync(sub, name))
              .Should().ThrowAsync<NfsException>();
    }

    [Fact]
    public async Task Create_AbsoluteName_Throws_AccessDenied()
    {
        await _provider.Awaiting(p => p.CreateAsync(
                _root, "/etc/passwd", CreateMode.Unchecked, new NfsSettableAttributes()))
              .Should().ThrowAsync<NfsException>()
              .Where(e => e.Status == NfsStatus.AccessDenied);
    }

    [Fact]
    public async Task MkDir_DotDot_Name_Throws()
        => await _provider.Awaiting(p => p.MkDirAsync(
                _root, "../escape", new NfsSettableAttributes { Mode = 0x41EDu }))
              .Should().ThrowAsync<NfsException>();

    [Fact]
    public async Task Remove_DotDot_Name_Throws()
        => await _provider.Awaiting(p => p.RemoveAsync(_root, "../../etc/passwd"))
              .Should().ThrowAsync<NfsException>();

    [Fact]
    public async Task Rename_DotDot_Source_Throws()
        => await _provider.Awaiting(p =>
                p.RenameAsync(_root, "../../etc/passwd", _root, "new.txt"))
              .Should().ThrowAsync<NfsException>();

    // ── symlink target validation (Issue 5) ───────────────────────────────────

    [Fact]
    public async Task SymLink_AbsoluteTarget_OutsideExport_Throws_AccessDenied()
        => await _provider.Awaiting(p =>
                p.SymLinkAsync(_root, "bad.lnk", "/etc/passwd", new NfsSettableAttributes()))
              .Should().ThrowAsync<NfsException>()
              .Where(e => e.Status == NfsStatus.AccessDenied);

    [Fact]
    public async Task SymLink_RelativeTraversal_OutsideExport_Throws_AccessDenied()
        => await _provider.Awaiting(p =>
                p.SymLinkAsync(_root, "bad.lnk", "../../etc/passwd", new NfsSettableAttributes()))
              .Should().ThrowAsync<NfsException>()
              .Where(e => e.Status == NfsStatus.AccessDenied);

    [Fact]
    public async Task SymLink_RelativeTarget_InsideExport_Succeeds()
    {
        await _provider.CreateAsync(_root, "real.txt",
            CreateMode.Unchecked, new NfsSettableAttributes { Mode = 0x81A4u });

        await _provider.Awaiting(p =>
                p.SymLinkAsync(_root, "link.txt", "real.txt", new NfsSettableAttributes()))
              .Should().NotThrowAsync();
    }

    [Fact]
    public async Task SymLink_AbsoluteTarget_InsideExport_Succeeds()
    {
        await _provider.CreateAsync(_root, "target.txt",
            CreateMode.Unchecked, new NfsSettableAttributes { Mode = 0x81A4u });

        var absTarget = Path.Combine(_dir.Path, "target.txt");
        await _provider.Awaiting(p =>
                p.SymLinkAsync(_root, "link2.txt", absTarget, new NfsSettableAttributes()))
              .Should().NotThrowAsync();
    }

    // ── handle-map eviction (Issue 6) ─────────────────────────────────────────

    [Fact]
    public async Task Remove_Evicts_Handle_So_Next_GetAttr_Is_Stale()
    {
        await _provider.CreateAsync(_root, "gone.txt",
            CreateMode.Unchecked, new NfsSettableAttributes { Mode = 0x81A4u });

        var handle = (await _provider.LookupAsync(_root, "gone.txt")).Handle!;

        // Sanity: handle is valid while file exists
        var beforeAttrs = await _provider.GetAttributesAsync(handle);
        beforeAttrs.Should().NotBeNull();

        await _provider.RemoveAsync(_root, "gone.txt");

        await _provider.Awaiting(p => p.GetAttributesAsync(handle))
              .Should().ThrowAsync<NfsException>()
              .Where(e => e.Status == NfsStatus.StaleFileHandle);
    }

    [Fact]
    public async Task RmDir_Evicts_Handle()
    {
        await _provider.MkDirAsync(_root, "emptydir",
            new NfsSettableAttributes { Mode = 0x41EDu });

        var handle = (await _provider.LookupAsync(_root, "emptydir")).Handle!;
        await _provider.RmDirAsync(_root, "emptydir");

        await _provider.Awaiting(p => p.GetAttributesAsync(handle))
              .Should().ThrowAsync<NfsException>()
              .Where(e => e.Status == NfsStatus.StaleFileHandle);
    }

    [Fact]
    public async Task Rename_Old_Path_Handle_Becomes_Stale_New_Path_Is_Accessible()
    {
        await _provider.CreateAsync(_root, "before.txt",
            CreateMode.Unchecked, new NfsSettableAttributes { Mode = 0x81A4u });

        var oldHandle = (await _provider.LookupAsync(_root, "before.txt")).Handle!;
        await _provider.RenameAsync(_root, "before.txt", _root, "after.txt");

        await _provider.Awaiting(p => p.GetAttributesAsync(oldHandle))
              .Should().ThrowAsync<NfsException>()
              .Where(e => e.Status == NfsStatus.StaleFileHandle);

        var newHandle = (await _provider.LookupAsync(_root, "after.txt")).Handle!;
        newHandle.Should().NotBeNull();
    }

    // ── stale handle ──────────────────────────────────────────────────────────

    [Fact]
    public async Task Unknown_Handle_Throws_StaleFileHandle()
        => await _provider.Awaiting(p => p.GetAttributesAsync(new NfsFileHandle(new byte[32])))
              .Should().ThrowAsync<NfsException>()
              .Where(e => e.Status == NfsStatus.StaleFileHandle);

    // ── export enforcement ────────────────────────────────────────────────────

    [Fact]
    public async Task Unregistered_Export_Throws_AccessDenied()
        => await _provider.Awaiting(p => p.GetRootHandleAsync("/not/registered"))
              .Should().ThrowAsync<NfsException>()
              .Where(e => e.Status == NfsStatus.AccessDenied);

    // ── basic CRUD sanity ─────────────────────────────────────────────────────

    [Fact]
    public async Task CreateWriteRead_RoundTrips()
    {
        var data = "Hello NFS!"u8.ToArray();

        await _provider.CreateAsync(_root, "hello.txt",
            CreateMode.Unchecked, new NfsSettableAttributes { Mode = 0x81A4u });

        var handle = (await _provider.LookupAsync(_root, "hello.txt")).Handle!;
        await _provider.WriteAsync(handle, 0, data, WriteStability.FileSync);

        var result = await _provider.ReadAsync(handle, 0, (uint)data.Length);
        result.Data.Should().Equal(data);
        result.Eof.Should().BeTrue();
    }

    [Fact]
    public async Task ReadDir_Shows_Created_Entries()
    {
        await _provider.CreateAsync(_root, "a.txt", CreateMode.Unchecked,
            new NfsSettableAttributes { Mode = 0x81A4u });
        await _provider.CreateAsync(_root, "b.txt", CreateMode.Unchecked,
            new NfsSettableAttributes { Mode = 0x81A4u });
        await _provider.MkDirAsync(_root, "subdir",
            new NfsSettableAttributes { Mode = 0x41EDu });

        var result = await _provider.ReadDirAsync(_root, 0, 0, 4096);
        result.Entries.Select(e => e.Name)
              .Should().Contain(new[] { "a.txt", "b.txt", "subdir" });
    }

    [Fact]
    public async Task Guarded_Create_Fails_When_File_Already_Exists()
    {
        await _provider.CreateAsync(_root, "exists.txt",
            CreateMode.Unchecked, new NfsSettableAttributes { Mode = 0x81A4u });

        await _provider.Awaiting(p => p.CreateAsync(
                _root, "exists.txt", CreateMode.Guarded, new NfsSettableAttributes()))
              .Should().ThrowAsync<NfsException>()
              .Where(e => e.Status == NfsStatus.FileExists);
    }
}
