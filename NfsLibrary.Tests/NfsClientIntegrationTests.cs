using FluentAssertions;
using NfsLibrary.Facades;
using NfsLibrary.Nfs.V3;
using System.Net;
using Xunit;

namespace NfsLibrary.Tests;

/// <summary>
/// End-to-end integration tests for the NfsClient facade.
/// Spins up a real NfsServer + LocalFileSystemProvider over TCP loopback —
/// no mocking needed here because we want to exercise the full RPC/XDR stack.
///
/// Moq IS used in MockProviderTests.cs for unit-testing server dispatch in
/// isolation (verifying the server calls the right provider method, etc.).
/// </summary>
public sealed class NfsClientIntegrationTests : IAsyncLifetime
{
    private TempDirectory         _dir     = null!;
    private LocalFileSystemProvider _provider = null!;
    private NfsServer             _server  = null!;
    private NfsClient             _client  = null!;

    public async Task InitializeAsync()
    {
        _dir      = new TempDirectory();
        _provider = new LocalFileSystemProvider("/export", _dir.Path);

        var nfsPort   = PortHelper.NextPort();
        var mountPort = nfsPort + 1;

        _server = new NfsServer(_provider, new NfsServerOptions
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
        _dir.Dispose();
    }

    // ── existence / listing ───────────────────────────────────────────────────

    [Fact]
    public async Task EmptyExport_Has_No_User_Files()
    {
        var entries = await _client.ListDirectoryAsync("/");
        entries.Where(e => e.Name is not ("." or ".."))
               .Should().BeEmpty();
    }

    [Fact]
    public async Task ExistsAsync_False_For_Missing()
        => (await _client.ExistsAsync("/no-such-file.txt")).Should().BeFalse();

    [Fact]
    public async Task ExistsAsync_True_After_Write()
    {
        await _client.WriteFileAsync("/exist.txt", [1]);
        (await _client.ExistsAsync("/exist.txt")).Should().BeTrue();
    }

    [Fact]
    public async Task ListDirectory_Shows_Created_File()
    {
        await _client.WriteFileAsync("/listed.txt", [1, 2, 3]);
        var names = (await _client.ListDirectoryAsync("/")).Select(e => e.Name);
        names.Should().Contain("listed.txt");
    }

    // ── read / write ──────────────────────────────────────────────────────────

    [Fact]
    public async Task WriteAndReadFile_RoundTrips()
    {
        var data = "Hello from NfsClient!"u8.ToArray();
        await _client.WriteFileAsync("/hello.txt", data);
        (await _client.ReadFileAsync("/hello.txt")).Should().Equal(data);
    }

    [Fact]
    public async Task WriteStream_LargeFile_RoundTrips()
    {
        // 512 KB — larger than a single NFS write chunk
        var data = new byte[512 * 1024];
        new Random(42).NextBytes(data);

        await using (var ws = await _client.OpenWriteAsync("/large.bin"))
            await ws.WriteAsync(data);

        await using var rs = await _client.OpenReadAsync("/large.bin");
        var result = new byte[data.Length];
        await rs.ReadExactlyAsync(result);
        result.Should().Equal(data);
    }

    // ── directory operations ──────────────────────────────────────────────────

    [Fact]
    public async Task CreateDirectory_Shows_In_Listing()
    {
        await _client.CreateDirectoryAsync("/mydir");
        (await _client.ListDirectoryAsync("/")).Select(e => e.Name)
            .Should().Contain("mydir");
    }

    [Fact]
    public async Task DeleteFile_Removes_It()
    {
        await _client.WriteFileAsync("/del.txt", [9]);
        await _client.DeleteFileAsync("/del.txt");
        (await _client.ExistsAsync("/del.txt")).Should().BeFalse();
    }

    [Fact]
    public async Task MoveAsync_Renames_File()
    {
        await _client.WriteFileAsync("/src.txt", [1]);
        await _client.MoveAsync("/src.txt", "/dst.txt");

        (await _client.ExistsAsync("/src.txt")).Should().BeFalse();
        (await _client.ExistsAsync("/dst.txt")).Should().BeTrue();
    }

    [Fact]
    public async Task DeleteDirectoryRecursive_Removes_Tree()
    {
        await _client.CreateDirectoryAsync("/tree");
        await _client.WriteFileAsync("/tree/child.txt", [1]);
        await _client.DeleteDirectoryRecursiveAsync("/tree");

        (await _client.ExistsAsync("/tree")).Should().BeFalse();
    }

    // ── attributes ────────────────────────────────────────────────────────────

    [Fact]
    public async Task GetAttributes_File_IsFile_With_CorrectSize()
    {
        var data = new byte[] { 1, 2, 3 };
        await _client.WriteFileAsync("/attrs.txt", data);

        var attrs = await _client.GetAttributesAsync("/attrs.txt");
        attrs.IsFile.Should().BeTrue();
        attrs.IsDirectory.Should().BeFalse();
        attrs.Size.Should().Be((ulong)data.Length);
    }

    [Fact]
    public async Task GetAttributes_Directory_IsDirectory()
    {
        await _client.CreateDirectoryAsync("/attrdir");
        var attrs = await _client.GetAttributesAsync("/attrdir");
        attrs.IsDirectory.Should().BeTrue();
    }

    [Fact]
    public async Task SetMetadata_Chmod_Updates_OctalPermissions()
    {
        await _client.WriteFileAsync("/perm.txt", [0]);
        await _client.SetMetadataAsync("/perm.txt",
            NfsFileMetadata.Chmod(UnixMode.PrivateFile));

        var attrs = await _client.GetAttributesAsync("/perm.txt");
        attrs.OctalPermissions.Should().Be("0600");
    }

    // ── upload / download ─────────────────────────────────────────────────────

    [Fact]
    public async Task UploadAndDownload_Matches_Original()
    {
        using var src = new TempFile();
        using var dst = new TempFile();

        var original = new byte[256 * 1024];
        new Random(99).NextBytes(original);
        await File.WriteAllBytesAsync(src.Path, original);

        await _client.UploadFileAsync(src.Path, "/uploaded.bin");
        await _client.DownloadFileAsync("/uploaded.bin", dst.Path);

        (await File.ReadAllBytesAsync(dst.Path)).Should().Equal(original);
    }

    // ── symlinks ──────────────────────────────────────────────────────────────

    [Fact]
    public async Task Symlink_Create_And_ReadTarget_RoundTrips()
    {
        await _client.WriteFileAsync("/real.txt", "content"u8.ToArray());
        await _client.CreateSymlinkAsync("/link.txt", "real.txt");
        (await _client.ReadSymlinkAsync("/link.txt")).Should().Be("real.txt");
    }
}
