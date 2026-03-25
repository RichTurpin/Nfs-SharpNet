using FluentAssertions;
using Xunit;

namespace NfsLibrary.Tests;

/// <summary>
/// UnixMode enum, UnixModeExtensions symbolic/octal formatting,
/// and NfsFileMetadata factory helpers.
/// </summary>
public sealed class UnixModeTests
{
    // ── preset permission bit values ──────────────────────────────────────────

    [Fact] public void DefaultFile_Is_0644()
        => ((uint)UnixMode.DefaultFile & 0x0FFFu).Should().Be(0b110_100_100u);

    [Fact] public void DefaultDirectory_Is_0755()
        => ((uint)UnixMode.DefaultDirectory & 0x0FFFu).Should().Be(0b111_101_101u);

    [Fact] public void PrivateFile_Is_0600()
        => ((uint)UnixMode.PrivateFile & 0x0FFFu).Should().Be(0b110_000_000u);

    [Fact] public void PrivateDirectory_Is_0700()
        => ((uint)UnixMode.PrivateDirectory & 0x0FFFu).Should().Be(0b111_000_000u);

    [Fact] public void WorldAll_Is_0777()
        => ((uint)UnixMode.WorldAll & 0x0FFFu).Should().Be(0b111_111_111u);

    // ── bit helpers ───────────────────────────────────────────────────────────

    [Fact]
    public void PermissionBits_Strips_FileType()
    {
        var mode = UnixMode.RegularFile | UnixMode.OwnerRead | UnixMode.OwnerWrite;
        mode.PermissionBits().Should().Be(UnixMode.OwnerRead | UnixMode.OwnerWrite);
    }

    [Fact]
    public void FileTypeBits_Returns_Only_Type()
        => (UnixMode.Directory | UnixMode.DefaultDirectory)
               .FileTypeBits().Should().Be(UnixMode.Directory);

    // ── ToSymbolicString ─────────────────────────────────────────────────────

    [Theory]
    [InlineData(UnixMode.RegularFile  | UnixMode.DefaultFile,     "-rw-r--r--")]
    [InlineData(UnixMode.Directory    | UnixMode.DefaultDirectory, "drwxr-xr-x")]
    [InlineData(UnixMode.RegularFile  | UnixMode.PrivateFile,      "-rw-------")]
    [InlineData(UnixMode.RegularFile  | UnixMode.WorldAll,         "-rwxrwxrwx")]
    [InlineData(UnixMode.SymbolicLink | UnixMode.WorldAll,         "lrwxrwxrwx")]
    public void ToSymbolicString_Formats_Correctly(UnixMode mode, string expected)
        => mode.ToSymbolicString().Should().Be(expected);

    [Fact]
    public void ToSymbolicString_SetUid_With_Execute_Shows_Lowercase_s()
    {
        var mode = UnixMode.RegularFile | UnixMode.SetUserId
                 | UnixMode.OwnerRead | UnixMode.OwnerWrite | UnixMode.OwnerExecute
                 | UnixMode.GroupRead | UnixMode.OthersRead;
        mode.ToSymbolicString().Should().Be("-rwsr--r--");
    }

    [Fact]
    public void ToSymbolicString_SetUid_Without_Execute_Shows_Uppercase_S()
    {
        var mode = UnixMode.RegularFile | UnixMode.SetUserId
                 | UnixMode.OwnerRead | UnixMode.OwnerWrite
                 | UnixMode.GroupRead | UnixMode.OthersRead;
        mode.ToSymbolicString().Should().Be("-rwSr--r--");
    }

    [Fact]
    public void ToSymbolicString_Sticky_Directory_With_Execute_Shows_Lowercase_t()
    {
        var mode = UnixMode.Directory | UnixMode.Sticky
                 | UnixMode.OwnerAll | UnixMode.GroupRead | UnixMode.GroupExecute
                 | UnixMode.OthersRead | UnixMode.OthersExecute;
        mode.ToSymbolicString().Should().Be("drwxr-xr-t");
    }

    // ── ToOctalString ─────────────────────────────────────────────────────────

    [Theory]
    [InlineData(UnixMode.DefaultFile,      "0644")]
    [InlineData(UnixMode.DefaultDirectory, "0755")]
    [InlineData(UnixMode.PrivateFile,      "0600")]
    [InlineData(UnixMode.WorldAll,         "0777")]
    [InlineData(UnixMode.None,             "0000")]
    public void ToOctalString_Formats_Correctly(UnixMode mode, string expected)
        => mode.ToOctalString().Should().Be(expected);

    // ── NfsFileMetadata factories ─────────────────────────────────────────────

    [Fact]
    public void Chmod_Sets_Only_Mode()
    {
        var meta = NfsFileMetadata.Chmod(UnixMode.PrivateFile);
        meta.Mode.Should().Be(UnixMode.PrivateFile);
        meta.Owner.Should().BeNull();
        meta.Size.Should().BeNull();
    }

    [Fact]
    public void Chown_Sets_Only_Owner()
    {
        var meta = NfsFileMetadata.Chown(1000, 1000);
        meta.Owner.Should().Be(new UnixOwnership(1000, 1000));
        meta.Mode.Should().BeNull();
    }

    [Fact]
    public void ChmodChown_Sets_Both()
    {
        var meta = NfsFileMetadata.ChmodChown(UnixMode.DefaultFile, 500, 500);
        meta.Mode.Should().Be(UnixMode.DefaultFile);
        meta.Owner.Should().Be(new UnixOwnership(500, 500));
    }

    // ── UnixOwnership ─────────────────────────────────────────────────────────

    [Fact] public void Root_Is_0_0()
    {
        UnixOwnership.Root.Uid.Should().Be(0u);
        UnixOwnership.Root.Gid.Should().Be(0u);
    }

    [Fact] public void Nobody_Is_65534()
    {
        UnixOwnership.Nobody.Uid.Should().Be(65534u);
        UnixOwnership.Nobody.Gid.Should().Be(65534u);
    }

    [Fact] public void ToString_Formats_Correctly()
        => new UnixOwnership(1000, 2000).ToString().Should().Be("uid=1000 gid=2000");
}
