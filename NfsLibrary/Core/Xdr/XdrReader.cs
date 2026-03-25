using System.Buffers.Binary;
using System.Text;

namespace NfsLibrary.Core.Xdr;

/// <summary>
/// Reads XDR (eXternal Data Representation) encoded data from a byte buffer.
/// XDR is defined in RFC 4506. All primitives are big-endian (network byte order)
/// and all data is aligned to 4-byte boundaries with zero-padding as needed.
/// </summary>
public sealed class XdrReader
{
    private readonly ReadOnlyMemory<byte> _buffer;
    private int _position;

    public XdrReader(ReadOnlyMemory<byte> buffer) => _buffer = buffer;
    public XdrReader(byte[] buffer) : this(new ReadOnlyMemory<byte>(buffer)) { }

    /// <summary>Current read position within the buffer.</summary>
    public int Position => _position;

    /// <summary>Number of unread bytes remaining.</summary>
    public int Remaining => _buffer.Length - _position;

    /// <summary>True when all bytes have been consumed.</summary>
    public bool IsEof => _position >= _buffer.Length;

    // ── Primitive Reads ───────────────────────────────────────────────────────

    /// <summary>Reads a 4-byte signed integer (XDR int).</summary>
    public int ReadInt32()
    {
        EnsureAvailable(4);
        var value = BinaryPrimitives.ReadInt32BigEndian(_buffer.Span[_position..]);
        _position += 4;
        return value;
    }

    /// <summary>Reads a 4-byte unsigned integer (XDR unsigned int).</summary>
    public uint ReadUInt32()
    {
        EnsureAvailable(4);
        var value = BinaryPrimitives.ReadUInt32BigEndian(_buffer.Span[_position..]);
        _position += 4;
        return value;
    }

    /// <summary>Reads an 8-byte signed integer (XDR hyper).</summary>
    public long ReadInt64()
    {
        EnsureAvailable(8);
        var value = BinaryPrimitives.ReadInt64BigEndian(_buffer.Span[_position..]);
        _position += 8;
        return value;
    }

    /// <summary>Reads an 8-byte unsigned integer (XDR unsigned hyper).</summary>
    public ulong ReadUInt64()
    {
        EnsureAvailable(8);
        var value = BinaryPrimitives.ReadUInt64BigEndian(_buffer.Span[_position..]);
        _position += 8;
        return value;
    }

    /// <summary>Reads a 4-byte XDR bool (0 = false, any other value = true).</summary>
    public bool ReadBool() => ReadInt32() != 0;

    /// <summary>Reads a 4-byte IEEE 754 single-precision float.</summary>
    public float ReadFloat()
    {
        var bits = ReadUInt32();
        return BitConverter.Int32BitsToSingle((int)bits);
    }

    /// <summary>Reads an 8-byte IEEE 754 double-precision float.</summary>
    public double ReadDouble()
    {
        var bits = ReadUInt64();
        return BitConverter.Int64BitsToDouble((long)bits);
    }

    // ── Opaque & String Reads ─────────────────────────────────────────────────

    /// <summary>
    /// Reads <paramref name="length"/> bytes of fixed-length opaque data,
    /// then advances past any padding to reach the next 4-byte boundary.
    /// </summary>
    public byte[] ReadOpaqueFixed(int length)
    {
        EnsureAvailable(length);
        var data = _buffer.Span[_position..(_position + length)].ToArray();
        _position += length;
        _position += CalculatePadding(length); // skip XDR 4-byte alignment padding
        return data;
    }

    /// <summary>
    /// Reads variable-length opaque data. Wire format: [uint32 length][bytes][padding].
    /// </summary>
    /// <param name="maxLength">
    /// Maximum number of bytes to accept. Throws <see cref="XdrException"/> if the
    /// encoded length exceeds this. Use to prevent OOM on malformed/malicious input.
    /// Defaults to 1 MB — callers should pass tighter limits where the protocol
    /// defines one (e.g. 255 for NFS filenames, 4096 for paths).
    /// </param>
    public byte[] ReadOpaqueVariable(int maxLength = 1024 * 1024)
    {
        var length = (int)ReadUInt32();
        if (length > maxLength)
            throw new XdrException(
                $"XDR opaque length {length} exceeds maximum allowed {maxLength}.");
        return ReadOpaqueFixed(length);
    }

    /// <summary>
    /// Reads a variable-length XDR string (UTF-8 encoded bytes preceded by a uint32 length).
    /// </summary>
    /// <param name="maxLength">
    /// Maximum byte length of the encoded string. Defaults to 4096 (NFS max path length).
    /// Pass 255 for NFS filename components (NAME_MAX).
    /// </param>
    public string ReadString(int maxLength = 4096)
    {
        var bytes = ReadOpaqueVariable(maxLength);
        return Encoding.UTF8.GetString(bytes);
    }

    // ── Optional (Discriminated Union) ────────────────────────────────────────

    /// <summary>
    /// Reads an XDR "optional-data" field: a bool discriminant followed by
    /// the value if the discriminant is true. Returns null if false.
    /// </summary>
    public T? ReadOptional<T>(Func<XdrReader, T> reader) where T : class
        => ReadBool() ? reader(this) : null;

    /// <summary>
    /// Reads an XDR "optional-data" field for value types. Returns null if the discriminant is false.
    /// </summary>
    public T? ReadOptionalValue<T>(Func<XdrReader, T> reader) where T : struct
        => ReadBool() ? reader(this) : null;

    // ── Array Reads ───────────────────────────────────────────────────────────

    /// <summary>
    /// Reads a variable-length array. Wire format: [uint32 count][element * count].
    /// </summary>
    public T[] ReadArray<T>(Func<XdrReader, T> elementReader)
    {
        var count = (int)ReadUInt32();
        var results = new T[count];
        for (var i = 0; i < count; i++)
            results[i] = elementReader(this);
        return results;
    }

    // ── Helpers ───────────────────────────────────────────────────────────────

    private void EnsureAvailable(int count)
    {
        if (_position + count > _buffer.Length)
            throw new XdrException(
                $"XDR buffer underflow: need {count} bytes at position {_position}, " +
                $"but only {Remaining} bytes remain.");
    }

    /// <summary>
    /// Returns the number of padding bytes needed to align <paramref name="length"/>
    /// to the next 4-byte boundary. E.g., 5 bytes needs 3 padding bytes.
    /// </summary>
    private static int CalculatePadding(int length) => (4 - (length % 4)) % 4;
}
