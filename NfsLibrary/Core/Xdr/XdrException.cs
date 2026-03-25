namespace NfsLibrary.Core.Xdr;

/// <summary>Thrown when XDR encoding or decoding encounters an error.</summary>
public sealed class XdrException(string message, Exception? inner = null)
    : Exception(message, inner);
