using System.Buffers.Binary;

namespace Avenvail.Media.Worker;

/// <summary>
/// How long an animation the worker made plays, from its own frame timings: the delays of a GIF's frames, or the durations
/// of an animated WebP's. ffprobe can't read animated WebP, and this measures what was made rather than what was planned.
/// </summary>
internal static class AnimationLength
{
    /// <summary>Milliseconds, or null when the file isn't a GIF or animated WebP it can read.</summary>
    public static long? Read(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024, FileOptions.SequentialScan);
        Span<byte> start = stackalloc byte[12];
        if (stream.ReadAtLeast(start, 12, throwOnEndOfStream: false) < 12)
        {
            return null;
        }
        stream.Position = 0;
        if (start[..6].SequenceEqual("GIF89a"u8) || start[..6].SequenceEqual("GIF87a"u8))
        {
            return Gif(stream);
        }
        return start[..4].SequenceEqual("RIFF"u8) && start[8..12].SequenceEqual("WEBP"u8) ? Webp(stream) : null;
    }

    /// <summary>The sum of the delays in each frame's graphic control extension, in hundredths of a second.</summary>
    internal static long? Gif(Stream stream)
    {
        Span<byte> header = stackalloc byte[13];
        if (stream.ReadAtLeast(header, 13, throwOnEndOfStream: false) < 13)
        {
            return null;
        }
        SkipColorTable(stream, header[10]);
        Span<byte> control = stackalloc byte[6];
        Span<byte> descriptor = stackalloc byte[9];
        long centiseconds = 0;
        var frames = 0;
        while (true)
        {
            var introducer = stream.ReadByte();
            switch (introducer)
            {
                case 0x21:
                    var label = stream.ReadByte();
                    if (label == 0xF9)
                    {
                        if (stream.ReadAtLeast(control, 6, throwOnEndOfStream: false) < 6 || control[0] != 4 || control[5] != 0)
                        {
                            return null;
                        }
                        centiseconds += BinaryPrimitives.ReadUInt16LittleEndian(control[2..4]);
                    }
                    else
                    {
                        SkipSubBlocks(stream);
                    }
                    break;
                case 0x2C:
                    if (stream.ReadAtLeast(descriptor, 9, throwOnEndOfStream: false) < 9)
                    {
                        return null;
                    }
                    SkipColorTable(stream, descriptor[8]);
                    stream.ReadByte();
                    SkipSubBlocks(stream);
                    frames++;
                    break;
                case 0x3B:
                    return frames > 0 ? centiseconds * 10 : null;
                default:
                    return null;
            }
        }
    }

    private static void SkipColorTable(Stream stream, byte packed)
    {
        if ((packed & 0x80) != 0)
        {
            stream.Seek(3L << ((packed & 0x07) + 1), SeekOrigin.Current);
        }
    }

    private static void SkipSubBlocks(Stream stream)
    {
        int size;
        while ((size = stream.ReadByte()) > 0)
        {
            stream.Seek(size, SeekOrigin.Current);
        }
    }

    /// <summary>The sum of the durations in each ANMF chunk, in milliseconds.</summary>
    internal static long? Webp(Stream stream)
    {
        stream.Position = 12;
        Span<byte> chunk = stackalloc byte[8];
        Span<byte> frame = stackalloc byte[16];
        long milliseconds = 0;
        var frames = 0;
        while (stream.ReadAtLeast(chunk, 8, throwOnEndOfStream: false) == 8)
        {
            var size = BinaryPrimitives.ReadUInt32LittleEndian(chunk[4..]);
            var next = stream.Position + size + (size & 1);
            if (chunk[..4].SequenceEqual("ANMF"u8))
            {
                if (size < 16 || stream.ReadAtLeast(frame, 16, throwOnEndOfStream: false) < 16)
                {
                    return null;
                }
                milliseconds += frame[12] | frame[13] << 8 | frame[14] << 16;
                frames++;
            }
            stream.Position = next;
        }
        return frames > 0 ? milliseconds : null;
    }
}
