using System.Buffers.Binary;

namespace Ungenuity.Audio.Linux.Dsp;

internal static class WavHeaderInspector
{
    public static int? TryReadChannelCount(string? wavPath)
    {
        if (string.IsNullOrWhiteSpace(wavPath))
        {
            return null;
        }

        try
        {
            if (!File.Exists(wavPath))
            {
                return null;
            }

            using var stream = new FileStream(wavPath, FileMode.Open, FileAccess.Read, FileShare.Read);
            return TryReadChannelCount(stream);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
    }

    public static int? TryReadChannelCount(Stream stream)
    {
        ArgumentNullException.ThrowIfNull(stream);

        if (!stream.CanRead)
        {
            return null;
        }

        try
        {
            Span<byte> riffHeader = stackalloc byte[12];
            if (!TryReadExact(stream, riffHeader))
            {
                return null;
            }

            if (riffHeader[0] != (byte)'R' || riffHeader[1] != (byte)'I' ||
                riffHeader[2] != (byte)'F' || riffHeader[3] != (byte)'F')
            {
                return null;
            }

            if (riffHeader[8] != (byte)'W' || riffHeader[9] != (byte)'A' ||
                riffHeader[10] != (byte)'V' || riffHeader[11] != (byte)'E')
            {
                return null;
            }

            Span<byte> chunkHeader = stackalloc byte[8];
            Span<byte> fmtPrefix = stackalloc byte[4];

            while (TryReadExact(stream, chunkHeader))
            {
                uint chunkSize = BinaryPrimitives.ReadUInt32LittleEndian(chunkHeader.Slice(4, 4));
                bool isFmtChunk =
                    chunkHeader[0] == (byte)'f' &&
                    chunkHeader[1] == (byte)'m' &&
                    chunkHeader[2] == (byte)'t' &&
                    chunkHeader[3] == (byte)' ';

                if (isFmtChunk)
                {
                    if (chunkSize < 4 || !TryReadExact(stream, fmtPrefix))
                    {
                        return null;
                    }

                    // Bytes 22..23 in standard PCM WAV (offset 2..3 inside "fmt " chunk data)
                    ushort numChannels = BinaryPrimitives.ReadUInt16LittleEndian(fmtPrefix.Slice(2, 2));
                    return numChannels > 0 ? numChannels : null;
                }

                long skipBytes = chunkSize + (chunkSize & 1u);
                if (stream.CanSeek)
                {
                    long nextPos = stream.Position + skipBytes;
                    if (nextPos > stream.Length)
                    {
                        return null;
                    }

                    stream.Position = nextPos;
                }
                else
                {
                    if (!TrySkipBytes(stream, skipBytes))
                    {
                        return null;
                    }
                }
            }

            return null;
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or NotSupportedException)
        {
            return null;
        }
    }

    private static bool TryReadExact(Stream stream, Span<byte> destination)
    {
        int totalRead = 0;
        while (totalRead < destination.Length)
        {
            int read = stream.Read(destination[totalRead..]);
            if (read <= 0)
            {
                return false;
            }

            totalRead += read;
        }

        return true;
    }

    private static bool TrySkipBytes(Stream stream, long count)
    {
        byte[] discard = new byte[Math.Min(count, 4096)];
        long remaining = count;
        while (remaining > 0)
        {
            int toRead = (int)Math.Min(remaining, discard.Length);
            int read = stream.Read(discard, 0, toRead);
            if (read <= 0)
            {
                return false;
            }

            remaining -= read;
        }

        return true;
    }
}
