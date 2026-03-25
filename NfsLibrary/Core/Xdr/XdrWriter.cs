using System.Buffers.Binary;
using System.Text;

namespace NfsLibrary.Core.Xdr;

/// <summary>
/// Writes XDR (eXternal Data Representation) encoded data into a growable byte buffer.
/// All values are written big-endian (network byte order) and padded to 4-byte boundaries.
/// Call <see cref="GetBytes"/> when done to retrieve the final encoded payload.
/// </summary>
public sealed class XdrWriter
{
    // Initial capacity of 512 bytes covers most small RPC messages without reallocation.
    private readonly MemoryStream _stream = new(512);

    /// <summary>Total bytes written so far.</summary>
    public int Length => (int)_stream.Length;

    // ── Primitive Writes ──────────────────────────────────────────────────────

    /// <summary>Writes a 4-byte signed integer (XDR int).</summary>
    public void WriteInt32(int value)
    {
        Span<byte> buf = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(buf, value);
        _stream.Write(buf);
    }

    /// <summary>Writes a 4-byte unsigned integer (XDR unsigned int).</summary>
    public void WriteUInt32(uint value)
    {
        Span<byte> buf = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(buf, value);
        _stream.Write(buf);
    }

    /// <summary>Writes an 8-byte signed integer (XDR hyper).</summary>
    public void WriteInt64(long value)
    {
        Span<byte> buf = stackalloc byte[8];
        BinaryPrimitives.WriteInt64BigEndian(buf, value);
        _stream.Write(buf);
    }

    /// <summary>Writes an 8-byte unsigned integer (XDR unsigned hyper).</summary>
    public void WriteUInt64(ulong value)
    {
        Span<byte> buf = stackalloc byte[8];
        BinaryPrimitives.WriteUInt64BigEndian(buf, value);
        _stream.Write(buf);
    }

    /// <summary>Writes a 4-byte XDR bool (0 = false, 1 = true).</summary>
    public void WriteBool(bool value) => WriteInt32(value ? 1 : 0);

    /// <summary>Writes a 4-byte IEEE 754 single-precision float.</summary>
    public void WriteFloat(float value) => WriteUInt32((uint)BitConverter.SingleToInt32Bits(value));

    /// <summary>Writes an 8-byte IEEE 754 double-precision float.</summary>
    public void WriteDouble(double value) => WriteUInt64((ulong)BitConverter.DoubleToInt64Bits(value));

    // ── Opaque & String Writes ────────────────────────────────────────────────

    /// <summary>
    /// Writes fixed-length opaque data and pads to the next 4-byte boundary.
    /// The length is NOT written to the wire — caller is responsible for any
    /// out-of-band length encoding for fixed-length fields.
    /// </summary>
    public void WriteOpaqueFixed(ReadOnlySpan<byte> data)
    {
        _stream.Write(data);
        var padding = CalculatePadding(data.Length);
        if (padding > 0)
        {
            // XDR spec requires padding bytes to be zero
            Span<byte> zeroes = stackalloc byte[padding];
            zeroes.Clear();
            _stream.Write(zeroes);
        }
    }

    /// <summary>
    /// Writes variable-length opaque data. Wire format: [uint32 length][bytes][padding].
    /// </summary>
    public void WriteOpaqueVariable(ReadOnlySpan<byte> data)
    {
        WriteUInt32((uint)data.Length);
        WriteOpaqueFixed(data);
    }

    /// <summary>
    /// Writes a variable-length XDR string. Wire format: [uint32 length][UTF-8 bytes][padding].
    /// </summary>
    public void WriteString(string value)
    {
        var bytes = Encoding.UTF8.GetBytes(value);
        WriteOpaqueVariable(bytes);
    }

    // ── Optional (Discriminated Union) ────────────────────────────────────────

    /// <summary>
    /// Writes an XDR "optional-data" field: bool discriminant + value if non-null.
    /// </summary>
    public void WriteOptional<T>(T? value, Action<XdrWriter, T> writer) where T : class
    {
        if (value is null)
        {
            WriteBool(false);
        }
        else
        {
            WriteBool(true);
            writer(this, value);
        }
    }

    /// <summary>
    /// Writes an XDR "optional-data" field for value types.
    /// </summary>
    public void WriteOptionalValue<T>(T? value, Action<XdrWriter, T> writer) where T : struct
    {
        if (value is null)
        {
            WriteBool(false);
        }
        else
        {
            WriteBool(true);
            writer(this, value.Value);
        }
    }

    // ── Array Writes ──────────────────────────────────────────────────────────

    /// <summary>
    /// Writes a variable-length array. Wire format: [uint32 count][element * count].
    /// </summary>
    public void WriteArray<T>(IReadOnlyList<T> items, Action<XdrWriter, T> elementWriter)
    {
        WriteUInt32((uint)items.Count);
        foreach (var item in items)
            elementWriter(this, item);
    }

    /// <summary>
    /// Writes raw bytes directly to the output buffer WITHOUT any length prefix or padding.
    /// Use only when the bytes are already a self-contained, properly-aligned XDR sequence.
    /// This is used by the RPC server to embed procedure results inline.
    /// </summary>
    public void WriteRawBytes(ReadOnlySpan<byte> data) => _stream.Write(data);

    // ── Output ────────────────────────────────────────────────────────────────

    /// <summary>Returns the complete encoded payload as a new byte array.</summary>
    public byte[] GetBytes() => _stream.ToArray();

    /// <summary>Returns the encoded payload as a <see cref="ReadOnlyMemory{T}"/>.</summary>
    public ReadOnlyMemory<byte> GetMemory() => new(_stream.GetBuffer(), 0, (int)_stream.Length);

    // ── Helpers ───────────────────────────────────────────────────────────────

    /// <summary>Returns padding bytes needed to reach the next 4-byte boundary.</summary>
    private static int CalculatePadding(int length) => (4 - (length % 4)) % 4;
}
