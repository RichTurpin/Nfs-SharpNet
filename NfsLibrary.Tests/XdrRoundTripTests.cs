using FluentAssertions;
using NfsLibrary.Core.Xdr;
using Xunit;

namespace NfsLibrary.Tests;

/// <summary>
/// XdrWriter / XdrReader: round-trip correctness, 4-byte alignment,
/// and the Issue-10 length-guard on ReadString / ReadOpaqueVariable.
/// </summary>
public sealed class XdrRoundTripTests
{
    private static T RoundTrip<T>(Action<XdrWriter> write, Func<XdrReader, T> read)
    {
        var w = new XdrWriter();
        write(w);
        return read(new XdrReader(w.GetBytes()));
    }

    // ── primitives ────────────────────────────────────────────────────────────

    [Theory]
    [InlineData(0)] [InlineData(1)] [InlineData(-1)]
    [InlineData(int.MinValue)] [InlineData(int.MaxValue)]
    public void Int32_RoundTrip(int value)
        => RoundTrip(w => w.WriteInt32(value), r => r.ReadInt32()).Should().Be(value);

    [Theory]
    [InlineData(0u)] [InlineData(1u)] [InlineData(uint.MaxValue)] [InlineData(0x8000_0000u)]
    public void UInt32_RoundTrip(uint value)
        => RoundTrip(w => w.WriteUInt32(value), r => r.ReadUInt32()).Should().Be(value);

    [Theory]
    [InlineData(0L)] [InlineData(long.MinValue)] [InlineData(long.MaxValue)] [InlineData(-1L)]
    public void Int64_RoundTrip(long value)
        => RoundTrip(w => w.WriteInt64(value), r => r.ReadInt64()).Should().Be(value);

    [Theory]
    [InlineData(0UL)] [InlineData(ulong.MaxValue)] [InlineData(0x0102_0304_0506_0708UL)]
    public void UInt64_RoundTrip(ulong value)
        => RoundTrip(w => w.WriteUInt64(value), r => r.ReadUInt64()).Should().Be(value);

    [Theory] [InlineData(true)] [InlineData(false)]
    public void Bool_RoundTrip(bool value)
        => RoundTrip(w => w.WriteBool(value), r => r.ReadBool()).Should().Be(value);

    // ── strings ───────────────────────────────────────────────────────────────

    [Theory]
    [InlineData("")] [InlineData("hello")] [InlineData("hello world")]
    [InlineData("abc")] [InlineData("abcd")]
    public void String_RoundTrip(string value)
        => RoundTrip(w => w.WriteString(value), r => r.ReadString()).Should().Be(value);

    [Fact]
    public void String_Utf8_Multibyte_RoundTrip()
    {
        const string emoji = "Hello 🌍";
        RoundTrip(w => w.WriteString(emoji), r => r.ReadString()).Should().Be(emoji);
    }

    [Fact]
    public void String_Write_Leaves_Writer_On_4Byte_Boundary()
    {
        // "abc" (3 bytes) + 1 pad byte = 4; next uint32 must land at offset 8
        var w = new XdrWriter();
        w.WriteString("abc");
        w.WriteUInt32(0xDEAD_BEEF);

        var r = new XdrReader(w.GetBytes());
        r.ReadString().Should().Be("abc");
        r.ReadUInt32().Should().Be(0xDEAD_BEEFu);
    }

    // ── opaque ────────────────────────────────────────────────────────────────

    [Fact]
    public void OpaqueFixed_RoundTrip()
    {
        var data = new byte[] { 0x01, 0x02, 0x03, 0x04, 0x05 };
        RoundTrip(w => w.WriteOpaqueFixed(data), r => r.ReadOpaqueFixed(5))
            .Should().Equal(data);
    }

    [Fact]
    public void OpaqueVariable_RoundTrip()
    {
        var data = new byte[] { 0xAB, 0xCD, 0xEF };
        RoundTrip(w => w.WriteOpaqueVariable(data), r => r.ReadOpaqueVariable())
            .Should().Equal(data);
    }

    [Fact]
    public void OpaqueVariable_Empty_RoundTrip()
        => RoundTrip(
            w => w.WriteOpaqueVariable(Array.Empty<byte>()),
            r => r.ReadOpaqueVariable())
           .Should().BeEmpty();

    // ── optional fields ───────────────────────────────────────────────────────

    [Fact]
    public void Optional_Present_RoundTrip()
        => RoundTrip(
            w => w.WriteOptional("hello", (ww, s) => ww.WriteString(s)),
            r => r.ReadOptional(rr => rr.ReadString()))
           .Should().Be("hello");

    [Fact]
    public void Optional_Absent_Returns_Null()
        => RoundTrip(
            w => w.WriteOptional<string>(null, (ww, s) => ww.WriteString(s)),
            r => r.ReadOptional(rr => rr.ReadString()))
           .Should().BeNull();

    // ── arrays ────────────────────────────────────────────────────────────────

    [Fact]
    public void Array_RoundTrip()
    {
        uint[] values = [10, 20, 30];
        RoundTrip(
            w => w.WriteArray(values, (ww, v) => ww.WriteUInt32(v)),
            r => r.ReadArray(rr => rr.ReadUInt32()))
           .Should().Equal(values);
    }

    [Fact]
    public void Array_Empty_RoundTrip()
        => RoundTrip(
            w => w.WriteArray(Array.Empty<uint>(), (ww, v) => ww.WriteUInt32(v)),
            r => r.ReadArray(rr => rr.ReadUInt32()))
           .Should().BeEmpty();

    // ── sequence ──────────────────────────────────────────────────────────────

    [Fact]
    public void Multiple_Values_Written_And_Read_In_Order()
    {
        var w = new XdrWriter();
        w.WriteUInt32(1); w.WriteString("two"); w.WriteInt64(3L); w.WriteBool(true);

        var r = new XdrReader(w.GetBytes());
        r.ReadUInt32().Should().Be(1u);
        r.ReadString().Should().Be("two");
        r.ReadInt64().Should().Be(3L);
        r.ReadBool().Should().BeTrue();
        r.IsEof.Should().BeTrue();
    }

    // ── Issue 10: bounded reads ───────────────────────────────────────────────

    [Fact]
    public void ReadString_ExceedingMaxLength_Throws_XdrException()
    {
        var w = new XdrWriter();
        w.WriteString(new string('x', 300));
        var r = new XdrReader(w.GetBytes());

        r.Invoking(x => x.ReadString(maxLength: 255))
         .Should().Throw<XdrException>()
         .WithMessage("*300*255*");
    }

    [Fact]
    public void ReadOpaqueVariable_ExceedingMaxLength_Throws_XdrException()
    {
        var w = new XdrWriter();
        w.WriteOpaqueVariable(new byte[1000]);
        var r = new XdrReader(w.GetBytes());

        r.Invoking(x => x.ReadOpaqueVariable(maxLength: 100))
         .Should().Throw<XdrException>()
         .WithMessage("*1000*100*");
    }

    [Fact]
    public void ReadString_AtExactMaxLength_Succeeds()
    {
        var value = new string('A', 255);
        var w = new XdrWriter();
        w.WriteString(value);

        new XdrReader(w.GetBytes())
            .ReadString(maxLength: 255)
            .Should().Be(value);
    }

    // ── buffer underflow ──────────────────────────────────────────────────────

    [Fact]
    public void ReadUInt32_OnEmptyBuffer_Throws_XdrException()
    {
        var r = new XdrReader(Array.Empty<byte>());
        r.Invoking(x => x.ReadUInt32())
         .Should().Throw<XdrException>()
         .WithMessage("*underflow*");
    }

    [Fact]
    public void ReadString_TruncatedBuffer_Throws_XdrException()
    {
        var w = new XdrWriter();
        w.WriteString("hello!!!!!");       // 4+10+2 = 16 bytes
        var truncated = w.GetBytes()[..6]; // cut short

        var r = new XdrReader(truncated);
        r.Invoking(x => x.ReadString()).Should().Throw<XdrException>();
    }
}
