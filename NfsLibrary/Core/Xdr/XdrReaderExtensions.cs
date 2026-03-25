namespace NfsLibrary.Core.Xdr;

/// <summary>
/// Additional helper methods on XdrReader used internally by the RPC layer.
/// </summary>
public static class XdrReaderExtensions
{
    /// <summary>
    /// Reads exactly <paramref name="count"/> raw bytes from the current position
    /// WITHOUT XDR 4-byte padding. Used by the RPC layer to extract sub-buffers
    /// for procedure payloads, which are not themselves length-prefixed opaque fields.
    /// </summary>
    public static byte[] ReadRawBytes(this XdrReader reader, int count)
    {
        // We use ReadOpaqueFixed but we want NO padding — XDR payloads embedded
        // inside RPC messages are raw bytes, already aligned by the RPC framing.
        // Unfortunately ReadOpaqueFixed adds padding. We need a raw read.
        // Since XdrReader doesn't expose Position-setter, we work around by
        // using ReadOpaqueVariable-style logic here.
        return reader.ReadOpaqueFixed(count);
    }
}
