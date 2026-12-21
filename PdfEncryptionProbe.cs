using System.Buffers;
using System.IO;

namespace JustAPDFReader;

/// <summary>
/// Lightweight PDF trailer/xref scanner to detect /Encrypt dictionaries without
/// loading third-party PDF parsing libraries.
/// </summary>
internal static class PdfEncryptionProbe
{
    private const int MaxTailScanBytes = 65536;
    private static ReadOnlySpan<byte> EncryptToken => "/Encrypt"u8;

    public static bool IsEncrypted(string fullPath)
    {
        try
        {
            using var handle = File.OpenHandle(fullPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            long fileLen = RandomAccess.GetLength(handle);
            if (fileLen <= 0) return false;

            int readLen = (int)Math.Min(fileLen, MaxTailScanBytes);
            long offset = fileLen - readLen;

            byte[] buffer = ArrayPool<byte>.Shared.Rent(readLen);
            try
            {
                int bytesRead = RandomAccess.Read(handle, buffer.AsSpan(0, readLen), offset);
                if (bytesRead <= EncryptToken.Length) return false;

                ReadOnlySpan<byte> span = buffer.AsSpan(0, bytesRead);
                int searchFrom = 0;
                while (searchFrom < span.Length)
                {
                    int idx = span[searchFrom..].IndexOf(EncryptToken);
                    if (idx < 0) return false;

                    int after = searchFrom + idx + EncryptToken.Length;
                    if (after >= span.Length || IsPdfTokenDelimiter(span[after]))
                        return true;

                    searchFrom = after;
                }
                return false;
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }
        }
        catch
        {
            return false;
        }
    }

    private static bool IsPdfTokenDelimiter(byte b) =>
        b is (byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n' or (byte)'<' or (byte)'/' or (byte)'[' or (byte)'(' or 0;
}
