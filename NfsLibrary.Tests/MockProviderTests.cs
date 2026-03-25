using FluentAssertions;
using Moq;
using NfsLibrary.Abstractions;
using NfsLibrary.Core.Rpc;
using NfsLibrary.Facades;
using NfsLibrary.Nfs.V3;
using System.Net;
using Xunit;

namespace NfsLibrary.Tests;

/// <summary>
/// Unit tests for NfsV3Server dispatch using a Moq-backed INfsFileSystemProvider.
/// These verify that:
///   - Each NFS procedure calls exactly the right provider method
///   - Success results are encoded and decoded correctly over the wire
///   - NfsException thrown by the provider maps to the right NFS error status
///
/// By mocking the provider we avoid touching the filesystem and can control
/// every return value precisely — complementing the full-stack integration tests.
/// </summary>
public sealed class MockProviderTests : IAsyncLifetime
{
    private readonly Mock<INfsFileSystemProvider> _mock = new(MockBehavior.Strict);
    private NfsServer  _server = null!;
    private NfsClient  _client = null!;

    // A reusable handle and attribute set shared across test setups
    private static readonly NfsFileHandle RootHandle = new([0xAA, 0xBB, 0xCC, 0xDD]);
    private static readonly NfsFileHandle FileHandle = new([0x11, 0x22, 0x33, 0x44]);

    private static NfsFileAttributes FileAttrs(ulong size = 0) => new()
    {
        FileType   = NfsFileType.Regular,
        Mode       = 0x81A4u,
        Uid        = 1000u,
        Gid        = 1000u,
        Size       = size,
        Used       = size,
        NLink      = 1,
        FileId     = 42,
        AccessTime = NfsTime.Epoch,
        ModifyTime = NfsTime.Epoch,
        ChangeTime = NfsTime.Epoch
    };

    private static NfsFileAttributes DirAttrs() => new()
    {
        FileType   = NfsFileType.Directory,
        Mode       = 0x41EDu,
        Uid        = 0u,
        Gid        = 0u,
        Size       = 4096,
        Used       = 4096,
        NLink      = 2,
        FileId     = 1,
        AccessTime = NfsTime.Epoch,
        ModifyTime = NfsTime.Epoch,
        ChangeTime = NfsTime.Epoch
    };

    public async Task InitializeAsync()
    {
        // Mandatory: every client ConnectAsync calls these
        _mock.Setup(p => p.GetRootHandleAsync("/export", It.IsAny<CancellationToken>()))
             .ReturnsAsync(RootHandle);
        _mock.Setup(p => p.GetFsInfoAsync(RootHandle, It.IsAny<CancellationToken>()))
             .ReturnsAsync(new FsInfoResult(
                 NfsStatus.Ok, DirAttrs(),
                 RtMax: 1024*1024, RtPref: 1024*1024, RtMult: 4096,
                 WtMax: 1024*1024, WtPref: 1024*1024, WtMult: 4096,
                 DtPref: 4096,
                 MaxFileSize: ulong.MaxValue,
                 TimeDelta: new NfsTime(0, 1),
                 Properties: (uint)(FsProperties.Link | FsProperties.SymbolicLink)));

        var nfsPort   = PortHelper.NextPort();
        var mountPort = nfsPort + 1;

        _server = new NfsServer(_mock.Object, new NfsServerOptions
        {
            BindAddress = IPAddress.Loopback,
            NfsPort     = nfsPort,
            MountPort   = mountPort
        });
        await _server.StartAsync();

        _client = await NfsClient.ConnectAsync(
            "127.0.0.1", "/export",
            nfsPort: nfsPort, mountPort: mountPort);
    }

    public async Task DisposeAsync()
    {
        await _client.DisposeAsync();
        await _server.DisposeAsync();
    }

    // ── GETATTR ───────────────────────────────────────────────────────────────

    [Fact]
    public async Task GetAttributes_Calls_Provider_GetAttributesAsync()
    {
        _mock.Setup(p => p.LookupAsync(RootHandle, "file.txt", It.IsAny<CancellationToken>()))
             .ReturnsAsync(new LookupResult(NfsStatus.Ok, FileHandle, FileAttrs(99), DirAttrs()));

        _mock.Setup(p => p.GetAttributesAsync(FileHandle, It.IsAny<CancellationToken>()))
             .ReturnsAsync(FileAttrs(99));

        var attrs = await _client.GetAttributesAsync("/file.txt");

        attrs.Size.Should().Be(99);
        attrs.IsFile.Should().BeTrue();
        _mock.Verify(p => p.GetAttributesAsync(FileHandle, It.IsAny<CancellationToken>()),
                     Times.AtLeastOnce());
    }

    // ── LOOKUP ────────────────────────────────────────────────────────────────

    [Fact]
    public async Task Lookup_Miss_Returns_False_From_ExistsAsync()
    {
        _mock.Setup(p => p.LookupAsync(RootHandle, "absent.txt", It.IsAny<CancellationToken>()))
             .ThrowsAsync(new NfsException(NfsStatus.NoEntity));

        (await _client.ExistsAsync("/absent.txt")).Should().BeFalse();
        _mock.Verify(p => p.LookupAsync(RootHandle, "absent.txt", It.IsAny<CancellationToken>()),
                     Times.Once());
    }

    // ── READ ──────────────────────────────────────────────────────────────────

    [Fact]
    public async Task ReadFile_Returns_Provider_Data()
    {
        var expected = "mock file content"u8.ToArray();

        _mock.Setup(p => p.LookupAsync(RootHandle, "read.txt", It.IsAny<CancellationToken>()))
             .ReturnsAsync(new LookupResult(
                 NfsStatus.Ok, FileHandle, FileAttrs((ulong)expected.Length), DirAttrs()));

        _mock.Setup(p => p.GetAttributesAsync(FileHandle, It.IsAny<CancellationToken>()))
             .ReturnsAsync(FileAttrs((ulong)expected.Length));

        // ReadFileAsync will call ReadAsync in chunks until EOF
        _mock.Setup(p => p.ReadAsync(FileHandle, 0ul, It.IsAny<uint>(), It.IsAny<CancellationToken>()))
             .ReturnsAsync(new ReadResult(
                 NfsStatus.Ok, FileAttrs((ulong)expected.Length),
                 (uint)expected.Length, Eof: true, expected));

        var result = await _client.ReadFileAsync("/read.txt");
        result.Should().Equal(expected);
    }

    // ── WRITE (CREATE + WRITE) ────────────────────────────────────────────────

    [Fact]
    public async Task WriteFile_Calls_Create_Then_Write()
    {
        var data = "hello"u8.ToArray();

        _mock.Setup(p => p.LookupAsync(RootHandle, "new.txt", It.IsAny<CancellationToken>()))
             .ThrowsAsync(new NfsException(NfsStatus.NoEntity)); // file doesn't exist yet

        _mock.Setup(p => p.CreateAsync(RootHandle, "new.txt",
                         It.IsAny<CreateMode>(), It.IsAny<NfsSettableAttributes>(),
                         It.IsAny<ulong>(), It.IsAny<CancellationToken>()))
             .ReturnsAsync(new CreateResult(
                 NfsStatus.Ok, FileHandle, FileAttrs(),
                 new WccData { After = DirAttrs() }));

        _mock.Setup(p => p.WriteAsync(FileHandle, 0ul, data,
                         It.IsAny<WriteStability>(), It.IsAny<CancellationToken>()))
             .ReturnsAsync(new WriteResult(
                 NfsStatus.Ok, new WccData { After = FileAttrs((ulong)data.Length) },
                 (uint)data.Length, WriteStability.FileSync, 0ul));

        await _client.WriteFileAsync("/new.txt", data);

        _mock.Verify(p => p.CreateAsync(RootHandle, "new.txt",
                         It.IsAny<CreateMode>(), It.IsAny<NfsSettableAttributes>(),
                         It.IsAny<ulong>(), It.IsAny<CancellationToken>()), Times.Once());

        _mock.Verify(p => p.WriteAsync(FileHandle, 0ul, data,
                         It.IsAny<WriteStability>(), It.IsAny<CancellationToken>()), Times.Once());
    }

    // ── REMOVE ────────────────────────────────────────────────────────────────

    [Fact]
    public async Task DeleteFile_Calls_Provider_RemoveAsync()
    {
        _mock.Setup(p => p.LookupAsync(RootHandle, "del.txt", It.IsAny<CancellationToken>()))
             .ReturnsAsync(new LookupResult(NfsStatus.Ok, FileHandle, FileAttrs(), DirAttrs()));

        _mock.Setup(p => p.RemoveAsync(RootHandle, "del.txt", It.IsAny<CancellationToken>()))
             .ReturnsAsync(new WccData { After = DirAttrs() });

        await _client.DeleteFileAsync("/del.txt");

        _mock.Verify(p => p.RemoveAsync(RootHandle, "del.txt", It.IsAny<CancellationToken>()),
                     Times.Once());
    }

    // ── MKDIR ─────────────────────────────────────────────────────────────────

    [Fact]
    public async Task CreateDirectory_Calls_Provider_MkDirAsync()
    {
        var dirHandle = new NfsFileHandle([0xDD, 0xEE, 0xFF, 0x00]);

        // CreateDirectoryAsync first tries a Lookup; if the directory doesn't exist it falls
        // through to MkDir.  The strict mock requires we set up every call it will make.
        _mock.Setup(p => p.LookupAsync(RootHandle, "newdir", It.IsAny<CancellationToken>()))
             .ThrowsAsync(new NfsException(NfsStatus.NoEntity));

        _mock.Setup(p => p.MkDirAsync(RootHandle, "newdir",
                         It.IsAny<NfsSettableAttributes>(), It.IsAny<CancellationToken>()))
             .ReturnsAsync(new LookupDirResult(
                 NfsStatus.Ok, dirHandle, DirAttrs(),
                 new WccData { After = DirAttrs() }));

        await _client.CreateDirectoryAsync("/newdir");

        _mock.Verify(p => p.MkDirAsync(RootHandle, "newdir",
                         It.IsAny<NfsSettableAttributes>(), It.IsAny<CancellationToken>()),
                     Times.Once());
    }

    // ── RENAME ────────────────────────────────────────────────────────────────

    [Fact]
    public async Task MoveAsync_Calls_Provider_RenameAsync()
    {
        _mock.Setup(p => p.RenameAsync(
                         RootHandle, "src.txt", RootHandle, "dst.txt",
                         It.IsAny<CancellationToken>()))
             .ReturnsAsync((new WccData(), new WccData()));

        await _client.MoveAsync("/src.txt", "/dst.txt");

        _mock.Verify(p => p.RenameAsync(
                         RootHandle, "src.txt", RootHandle, "dst.txt",
                         It.IsAny<CancellationToken>()), Times.Once());
    }

    // ── READDIR ───────────────────────────────────────────────────────────────

    [Fact]
    public async Task ListDirectory_Returns_Entries_From_Provider()
    {
        var entries = new NfsDirEntryPlus[]
        {
            new(1, "alpha.txt", Cookie: 1, null, null),
            new(2, "beta.txt",  Cookie: 2, null, null),
        };

        _mock.Setup(p => p.ReadDirPlusAsync(RootHandle, 0ul, 0ul,
                         It.IsAny<uint>(), It.IsAny<uint>(), It.IsAny<CancellationToken>()))
             .ReturnsAsync(new ReadDirPlusResult(
                 NfsStatus.Ok, DirAttrs(), CookieVerifier: 0, entries, Eof: true));

        var result = await _client.ListDirectoryAsync("/");
        result.Select(e => e.Name).Should().Contain(new[] { "alpha.txt", "beta.txt" });
    }

    // ── error propagation ─────────────────────────────────────────────────────

    [Fact]
    public async Task Provider_Throwing_NfsException_Surfaces_As_NfsException_On_Client()
    {
        _mock.Setup(p => p.LookupAsync(RootHandle, "broken.txt", It.IsAny<CancellationToken>()))
             .ThrowsAsync(new NfsException(NfsStatus.IoError));

        var act = () => _client.ReadFileAsync("/broken.txt");
        await act.Should().ThrowAsync<NfsException>()
                 .Where(e => e.Status == NfsStatus.IoError);
    }

    // ── ACCESS (Issue 4) ──────────────────────────────────────────────────────

    [Fact]
    public async Task CheckAccess_Passes_Caller_Credential_To_Provider()
    {
        // Arrange: mock returns Read granted, Modify denied
        _mock.Setup(p => p.LookupAsync(RootHandle, "secure.txt", It.IsAny<CancellationToken>()))
             .ReturnsAsync(new LookupResult(NfsStatus.Ok, FileHandle, FileAttrs(), DirAttrs()));

        _mock.Setup(p => p.CheckAccessAsync(
                         FileHandle,
                         It.IsAny<NfsAccessFlags>(),
                         It.IsAny<UnixCredential?>(),
                         It.IsAny<CancellationToken>()))
             .ReturnsAsync((FileAttrs(), NfsAccessFlags.Read)); // only Read granted

        var granted = await _client.CheckAccessAsync("/secure.txt",
                          NfsAccessFlags.Read | NfsAccessFlags.Modify);

        granted.HasFlag(NfsAccessFlags.Read)  .Should().BeTrue ("Read was granted");
        granted.HasFlag(NfsAccessFlags.Modify).Should().BeFalse("Modify was not granted");

        _mock.Verify(p => p.CheckAccessAsync(
                         FileHandle,
                         It.IsAny<NfsAccessFlags>(),
                         It.IsAny<UnixCredential?>(),
                         It.IsAny<CancellationToken>()), Times.Once());
    }
}
