using FluentAssertions;
using NfsLibrary.Core.Xdr;
using NfsLibrary.Nfs.V3;
using Xunit;

namespace NfsLibrary.Tests;

/// <summary>
/// Wire-type round-trips for NfsTime, NfsFileHandle, NfsFileAttributes,
/// and NfsSettableAttributes.
/// </summary>
public sealed class NfsV3TypesTests
{
    private static T RoundTrip<T>(Action<XdrWriter> write, Func<XdrReader, T> read)
    {
        var w = new XdrWriter();
        write(w);
        return read(new XdrReader(w.GetBytes()));
    }

    // ── NfsTime ───────────────────────────────────────────────────────────────

    [Fact]
    public void NfsTime_RoundTrip()
    {
        var t = new NfsTime(1_700_000_000u, 500_000_000u);
        RoundTrip(w => t.Write(w), r => NfsTime.Read(r)).Should().Be(t);
    }

    [Fact]
    public void NfsTime_Epoch_Is_Zero()
    {
        NfsTime.Epoch.Seconds.Should().Be(0u);
        NfsTime.Epoch.NanoSeconds.Should().Be(0u);
    }

    [Fact]
    public void NfsTime_FromDateTimeOffset_Preserves_Seconds()
    {
        var dt = new DateTimeOffset(2024, 1, 1, 0, 0, 0, TimeSpan.Zero);
        NfsTime.FromDateTimeOffset(dt).Seconds
               .Should().Be((uint)dt.ToUnixTimeSeconds());
    }

    [Fact]
    public void NfsTime_ToDateTimeOffset_RoundTrip()
    {
        var dt   = new DateTimeOffset(2024, 6, 15, 12, 30, 45, TimeSpan.Zero);
        var back = NfsTime.FromDateTimeOffset(dt).ToDateTimeOffset();
        back.ToUnixTimeSeconds().Should().Be(dt.ToUnixTimeSeconds());
    }

    // ── NfsFileHandle ─────────────────────────────────────────────────────────

    [Fact]
    public void NfsFileHandle_RoundTrip()
    {
        var h = new NfsFileHandle([0x01, 0x02, 0x03, 0x04]);
        var w = new XdrWriter();
        h.Write(w);
        NfsFileHandle.Read(new XdrReader(w.GetBytes())).Data
                     .Should().Equal(h.Data);
    }

    [Fact]
    public void NfsFileHandle_ToString_Is_UpperHex()
        => new NfsFileHandle([0xDE, 0xAD, 0xBE, 0xEF]).ToString()
                .Should().Be("DEADBEEF");

    [Fact]
    public void NfsFileHandle_Equality_By_Data()
    {
        var a = new NfsFileHandle([1, 2, 3]);
        var b = new NfsFileHandle([1, 2, 3]);
        var c = new NfsFileHandle([9, 9, 9]);
        a.Should().Be(b);
        a.Should().NotBe(c);
    }

    // ── NfsFileAttributes ─────────────────────────────────────────────────────

    [Fact]
    public void NfsFileAttributes_RoundTrip()
    {
        var attrs = new NfsFileAttributes
        {
            FileType   = NfsFileType.Regular,
            Mode       = 0x81A4u,
            Uid        = 1000u,
            Gid        = 1000u,
            Size       = 4096u,
            Used       = 4096u,
            NLink      = 1u,
            FileId     = 12345u,
            AccessTime = new NfsTime(1_000_000u, 0u),
            ModifyTime = new NfsTime(1_000_001u, 0u),
            ChangeTime = new NfsTime(1_000_002u, 0u)
        };

        var result = RoundTrip(w => attrs.Write(w), r => NfsFileAttributes.Read(r));

        result.FileType.Should().Be(NfsFileType.Regular);
        result.Mode.Should().Be(0x81A4u);
        result.Uid.Should().Be(1000u);
        result.Gid.Should().Be(1000u);
        result.Size.Should().Be(4096u);
    }

    [Fact]
    public void NfsFileAttributes_FileType_Helpers_Are_Mutually_Exclusive()
    {
        var file = new NfsFileAttributes { FileType = NfsFileType.Regular };
        var dir  = new NfsFileAttributes { FileType = NfsFileType.Directory };
        var link = new NfsFileAttributes { FileType = NfsFileType.SymbolicLink };

        file.IsFile.Should().BeTrue();
        file.IsDirectory.Should().BeFalse();
        file.IsSymlink.Should().BeFalse();

        dir.IsDirectory.Should().BeTrue();
        dir.IsFile.Should().BeFalse();

        link.IsSymlink.Should().BeTrue();
        link.IsFile.Should().BeFalse();
    }

    // ── NfsSettableAttributes ─────────────────────────────────────────────────

    [Fact]
    public void NfsSettableAttributes_AllNull_First_Discriminant_Is_False()
    {
        var w = new XdrWriter();
        NfsSettableAttributes.Empty.Write(w);
        var bytes = w.GetBytes();

        bytes.Should().HaveCountGreaterThanOrEqualTo(4);
        // First discriminant (mode present?) must be 0 = false
        System.Buffers.Binary.BinaryPrimitives
              .ReadUInt32BigEndian(bytes.AsSpan(0, 4))
              .Should().Be(0u);
    }

    [Fact]
    public void NfsSettableAttributes_WithMode_Encodes_Mode()
    {
        var w = new XdrWriter();
        new NfsSettableAttributes { Mode = 0x81A4u }.Write(w);

        var r = new XdrReader(w.GetBytes());
        r.ReadUInt32().Should().Be(1u,      "discriminant = present");
        r.ReadUInt32().Should().Be(0x81A4u, "mode value");
    }
}
