namespace SplashShell.Services;

/// <summary>
/// The pipe protocol's framing, shared by the proxy, the worker and the
/// test client: a 4-byte little-endian length, then that many bytes of
/// UTF-8 JSON. A length outside 1..<see cref="MaxFrameBytes"/> is refused
/// before anything is allocated (#14), so a torn frame or a peer that is
/// not a splashshell worker cannot make the reader allocate a negative or
/// multi-GiB buffer.
/// </summary>
internal static class PipeFraming
{
    /// <summary>
    /// Largest frame either side sends or accepts. Real messages are far
    /// smaller; the cache drain, the only potentially large response,
    /// keeps itself under <see cref="MaxFrameBytes"/> (see the worker's
    /// HandleGetCachedOutput).
    /// </summary>
    public const int MaxFrameBytes = 64 * 1024 * 1024;

    public static async Task<byte[]> ReadFrameAsync(Stream stream, CancellationToken ct)
    {
        var lenBuf = new byte[4];
        await ReadExactAsync(stream, lenBuf, ct);
        var len = BitConverter.ToInt32(lenBuf);
        if (len <= 0 || len > MaxFrameBytes)
            throw new IOException($"Pipe frame length {len} out of range (1..{MaxFrameBytes})");
        var body = new byte[len];
        await ReadExactAsync(stream, body, ct);
        return body;
    }

    public static async Task WriteFrameAsync(Stream stream, byte[] body, CancellationToken ct)
    {
        if (body.Length == 0 || body.Length > MaxFrameBytes)
            throw new InvalidOperationException($"Pipe frame of {body.Length} bytes out of range (1..{MaxFrameBytes})");
        await stream.WriteAsync(BitConverter.GetBytes(body.Length), ct);
        await stream.WriteAsync(body, ct);
        await stream.FlushAsync(ct);
    }

    /// <summary>Fill <paramref name="buffer"/>; IOException if the pipe closes first.</summary>
    public static async Task ReadExactAsync(Stream stream, byte[] buffer, CancellationToken ct)
    {
        int offset = 0;
        while (offset < buffer.Length)
        {
            int read = await stream.ReadAsync(buffer.AsMemory(offset, buffer.Length - offset), ct);
            if (read == 0) throw new IOException("Pipe closed");
            offset += read;
        }
    }
}
