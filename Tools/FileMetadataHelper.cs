using System.Text;

namespace SplashShell.Tools;

/// <summary>
/// File metadata detection helper. Ported from PowerShell.MCP
/// (Cmdlets/FileMetadataHelper.cs). Reads only a 64KB header + 4KB tail
/// even for multi-GB files to detect encoding, newline sequence, and
/// trailing-newline behavior.
/// </summary>
internal static class FileMetadataHelper
{
    private const int HeaderBufferSize = 65536;
    private const int TailBufferSize = 4096;

    private static (byte[] HeaderBytes, int HeaderLength, byte[] TailBytes, int TailLength) ReadFilePartially(string filePath, long fileLength)
    {
        byte[] headerBytes = new byte[Math.Min(HeaderBufferSize, fileLength)];
        byte[] tailBytes = Array.Empty<byte>();
        int headerLength = 0;
        int tailLength = 0;

        using (var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 4096, FileOptions.SequentialScan))
        {
            headerLength = stream.Read(headerBytes, 0, headerBytes.Length);

            if (fileLength > HeaderBufferSize)
            {
                tailBytes = new byte[Math.Min(TailBufferSize, fileLength - HeaderBufferSize)];
                stream.Seek(-tailBytes.Length, SeekOrigin.End);
                tailLength = stream.Read(tailBytes, 0, tailBytes.Length);
            }
            else
            {
                tailBytes = headerBytes;
                tailLength = headerLength;
            }
        }

        return (headerBytes, headerLength, tailBytes, tailLength);
    }

    private static (string NewlineSequence, bool HasTrailingNewline) DetectNewlineFromBytes(
        byte[] headerBytes,
        int headerLength,
        byte[] tailBytes,
        int tailLength,
        Encoding encoding,
        long fileLength)
    {
        if (fileLength == 0)
            return (Environment.NewLine, false);

        string newlineSequence = Environment.NewLine;
        string headerContent = encoding.GetString(headerBytes, 0, headerLength);

        if (headerContent.Contains("\r\n"))
            newlineSequence = "\r\n";
        else if (headerContent.Contains("\n"))
            newlineSequence = "\n";
        else if (headerContent.Contains("\r"))
            newlineSequence = "\r";

        // Trailing-newline check uses the DECODED tail. Looking at raw bytes
        // works for UTF-8 (LF = 0x0A is a single byte), but in UTF-16 LE the
        // last byte of a trailing '\n' is 0x00 (the high byte) — a raw-byte
        // check would miss it and the streaming writer would then drop the
        // trailing newline on round-trip. For files larger than the header
        // buffer the tail bytes may begin mid-character; the encoding's
        // decoder fallback handles that gracefully (replacement char on the
        // partial unit), and we only care about the final character anyway.
        string tailContent = encoding.GetString(tailBytes, 0, tailLength);
        bool hasTrailingNewline = tailContent.Length > 0 &&
            (tailContent[^1] == '\n' || tailContent[^1] == '\r');

        return (newlineSequence, hasTrailingNewline);
    }

    /// <param name="truncated">The file goes on after these bytes.</param>
    internal static Encoding DetectEncodingFromBytes(byte[] bytes, int length, bool truncated = false)
    {
        if (length == 0)
            return new UTF8Encoding(false);

        // BOM detection
        if (length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
            return new UTF8Encoding(true);
        if (length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE)
        {
            if (length >= 4 && bytes[2] == 0x00 && bytes[3] == 0x00)
                return Encoding.UTF32;
            return Encoding.Unicode;
        }
        if (length >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF)
            return Encoding.BigEndianUnicode;

        // Text that is valid UTF-8 and holds a multi-byte sequence is UTF-8,
        // decided before the charset guesser gets a say: on short text with
        // an emoji the guesser answers windows-1252. Such a sequence is next
        // to impossible to meet by chance in legacy-encoded text. Pure ASCII
        // is UTF-8 too, so that non-ASCII text can be added to it; only the
        // ESC of ISO-2022-JP makes 7-bit text a question for the guesser.
        var sample = bytes.AsSpan(0, length);
        bool ascii = sample.IndexOfAnyExceptInRange((byte)0, (byte)0x7F) < 0;
        if (ascii ? !sample.Contains((byte)0x1B) : IsValidUtf8(sample, truncated))
            return new UTF8Encoding(false);

        // Ude heuristic detection
        try
        {
            var detector = new Ude.CharsetDetector();
            detector.Feed(bytes, 0, length);
            detector.DataEnd();

            if (detector.Charset != null)
            {
                var detected = Encoding.GetEncoding(detector.Charset);
                // BOM was already excluded above, so keep UTF-8 BOM-less
                return detected is UTF8Encoding || detected.CodePage == Encoding.ASCII.CodePage
                    ? new UTF8Encoding(false)
                    : detected;
            }
        }
        catch
        {
            // Ude failed, or named a charset .NET does not have
        }

        return new UTF8Encoding(false);
    }

    /// <summary>
    /// A truncated sample may end inside a multi-byte sequence, so its last
    /// bytes may be dropped then. A complete text that ends in such a byte
    /// is not UTF-8 ("café" in windows-1252).
    /// </summary>
    private static bool IsValidUtf8(ReadOnlySpan<byte> sample, bool truncated)
    {
        for (int trim = 0; trim <= (truncated ? 3 : 0) && trim < sample.Length; trim++)
            if (System.Text.Unicode.Utf8.IsValid(sample[..^trim])) return true;
        return false;
    }

    public static FileMetadata DetectFileMetadata(string filePath)
    {
        var fileInfo = new FileInfo(filePath);

        if (fileInfo.Length == 0)
        {
            return new FileMetadata
            {
                Encoding = new UTF8Encoding(false),
                NewlineSequence = Environment.NewLine,
                HasTrailingNewline = false
            };
        }

        var (headerBytes, headerLength, tailBytes, tailLength) = ReadFilePartially(filePath, fileInfo.Length);
        var encoding = EncodingHelper.DetectEncoding(filePath);
        var (newline, hasTrailing) = DetectNewlineFromBytes(headerBytes, headerLength, tailBytes, tailLength, encoding, fileInfo.Length);

        return new FileMetadata
        {
            Encoding = encoding,
            NewlineSequence = newline,
            HasTrailingNewline = hasTrailing
        };
    }

    public static FileMetadata DetectFileMetadata(string filePath, string? encodingName)
    {
        var fileInfo = new FileInfo(filePath);

        if (fileInfo.Length == 0)
        {
            var defaultEncoding = string.IsNullOrEmpty(encodingName)
                ? new UTF8Encoding(false)
                : EncodingHelper.GetEncoding(filePath, encodingName);

            return new FileMetadata
            {
                Encoding = defaultEncoding,
                NewlineSequence = Environment.NewLine,
                HasTrailingNewline = false
            };
        }

        if (!string.IsNullOrEmpty(encodingName))
        {
            try
            {
                var encoding = EncodingHelper.GetEncoding(filePath, encodingName);
                var (headerBytes, headerLength, tailBytes, tailLength) = ReadFilePartially(filePath, fileInfo.Length);
                var (newline, hasTrailing) = DetectNewlineFromBytes(headerBytes, headerLength, tailBytes, tailLength, encoding, fileInfo.Length);

                return new FileMetadata
                {
                    Encoding = encoding,
                    NewlineSequence = newline,
                    HasTrailingNewline = hasTrailing
                };
            }
            catch
            {
                // fall through to auto-detect
            }
        }

        return DetectFileMetadata(filePath);
    }
}
