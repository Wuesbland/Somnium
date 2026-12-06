using System.Buffers.Binary;
using System.IO;

namespace Somnium;

internal static class PosterVideoCodec
{
    internal static bool UsesAv1(string path)
    {
        if (Path.GetExtension(path).ToLowerInvariant() is not (".mp4" or ".m4v" or ".mov"))
            return false;

        try
        {
            // Sample descriptions are in the movie metadata. Seek over the encoded media data.
            using var stream = File.OpenRead(path);
            return FindAv1(stream, stream.Length, 0);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static bool FindAv1(Stream stream, long end, int depth)
    {
        while (ReadBox(stream, end, out uint type, out long next))
        {
            if (type == 0x73747364 && ContainsAv1Sample(stream, next)) // stsd
                return true;
            if (depth < 5 && type is (0x6D6F6F76 or 0x7472616B or 0x6D646961 or 0x6D696E66 or 0x7374626C) &&
                FindAv1(stream, next, depth + 1)) // moov, trak, mdia, minf, stbl
                return true;
            stream.Position = next;
        }
        return false;
    }

    private static bool ContainsAv1Sample(Stream stream, long end)
    {
        Span<byte> header = stackalloc byte[8];
        if (end - stream.Position < header.Length)
            return false;
        stream.ReadExactly(header);
        uint count = BinaryPrimitives.ReadUInt32BigEndian(header[4..]);
        for (uint index = 0; index < count && ReadBox(stream, end, out uint type, out long next); index++)
        {
            if (type == 0x61763031) // av01
                return true;
            stream.Position = next;
        }
        return false;
    }

    private static bool ReadBox(Stream stream, long end, out uint type, out long next)
    {
        type = 0;
        next = end;
        Span<byte> header = stackalloc byte[8];
        long start = stream.Position;
        if (end - start < header.Length)
            return false;

        stream.ReadExactly(header);
        ulong length = BinaryPrimitives.ReadUInt32BigEndian(header);
        type = BinaryPrimitives.ReadUInt32BigEndian(header[4..]);
        if (length == 1)
        {
            if (end - stream.Position < header.Length)
                return false;
            stream.ReadExactly(header);
            length = BinaryPrimitives.ReadUInt64BigEndian(header);
        }
        else if (length == 0)
            length = (ulong)(end - start);

        if (length < (ulong)(stream.Position - start) || length > (ulong)(end - start))
            return false;
        next = start + (long)length;
        return true;
    }
}
