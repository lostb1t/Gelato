using System.Buffers.Binary;

namespace Gelato.Services;

/// <summary>The full pictures of an MP4 file with H.264, HEVC or AV1 video.</summary>
/// <remarks>
/// A picture is handed on as a raw stream: the decoder's parameter sets out of the file's index,
/// then the picture's own units, each behind a start code in place of its length. AV1's units are
/// in the file as in a raw stream, and nothing after the picture is needed, unlike in a Matroska
/// file: an MP4 may only list the ones that show by themselves.
/// </remarks>
public sealed class Mp4Index : PictureIndex
{
    private const int LargestIndex = 48 * 1024 * 1024;
    private byte[] _sets = [];
    private int _lengthSize = 4;
    private string _format = "h264";

    public override string Format => _format;

    public override long? EndOf(Picture picture, byte[] bytes) => picture.Extra;

    public override byte[] Wrap(Picture picture, byte[] bytes)
    {
        if (_format == "obu")
            return [.. _sets, .. WithLengths(bytes)];
        using var raw = new MemoryStream(_sets.Length + bytes.Length + 64);
        raw.Write(_sets);
        for (var at = 0; at + _lengthSize < bytes.Length;)
        {
            long size = 0;
            for (var i = 0; i < _lengthSize; i++)
                size = (size << 8) | bytes[at + i];
            at += _lengthSize;
            if (size <= 0 || at + size > bytes.Length)
                break;
            raw.Write([0, 0, 0, 1]);
            raw.Write(bytes, at, (int)size);
            at += (int)size;
        }
        return raw.ToArray();
    }

    /// <summary>AV1's units, the last one with its length: only in a file may it go without.</summary>
    private static byte[] WithLengths(byte[] bytes)
    {
        for (var at = 0; at < bytes.Length;)
        {
            var data = at + ((bytes[at] & 4) != 0 ? 2 : 1);
            if (data > bytes.Length)
                break;
            if ((bytes[at] & 2) == 0)
            {
                var length = new List<byte>();
                var left = bytes.Length - data;
                for (; left > 127; left >>= 7)
                    length.Add((byte)(left & 127 | 128));
                length.Add((byte)left);
                return [.. bytes[..at], (byte)(bytes[at] | 2), .. bytes[(at + 1)..data], .. length, .. bytes[data..]];
            }
            long size = 0;
            for (var shift = 0; data < bytes.Length && shift < 56; shift += 7)
            {
                size |= (long)(bytes[data] & 127) << shift;
                if (bytes[data++] < 128)
                    break;
            }
            if (size > bytes.Length - data)
                break;
            at = data + (int)size;
        }
        return bytes;
    }

    internal static async Task<PictureIndex?> ReadFileAsync(byte[] head, Func<long, int, Task<byte[]>> read)
    {
        // The index (moov) is in front of the pictures or behind them.
        long at = 0;
        for (var hops = 0; hops < 12; hops++)
        {
            var bytes = at + 16 <= head.Length
                ? head.AsMemory((int)at, 16)
                : (await read(at, 16).ConfigureAwait(false)).AsMemory();
            if (bytes.Length < 16)
                return null;
            var size = SizeOf(bytes.Span);
            if (size < 8)
                return null;
            if (bytes.Span[4..8].SequenceEqual("moov"u8))
            {
                if (size > LargestIndex)
                    return null;
                var moov = at + size <= head.Length
                    ? head[(int)at..(int)(at + size)]
                    : await read(at, (int)size).ConfigureAwait(false);
                return moov.Length < size ? null : Parse(moov);
            }
            at += size;
        }
        return null;
    }

    private static long SizeOf(ReadOnlySpan<byte> box)
    {
        long size = BinaryPrimitives.ReadUInt32BigEndian(box);
        return size == 1 ? BinaryPrimitives.ReadInt64BigEndian(box[8..]) : size;
    }

    /// <summary>The boxes inside a stretch of the index: their name and where their content is.</summary>
    private static IEnumerable<(string Name, int From, int To)> Boxes(byte[] b, int from, int to)
    {
        while (from + 8 <= to)
        {
            long size = BinaryPrimitives.ReadUInt32BigEndian(b.AsSpan(from));
            if (size < 8 || from + size > to)
                yield break;
            yield return (System.Text.Encoding.Latin1.GetString(b, from + 4, 4), from + 8, from + (int)size);
            from += (int)size;
        }
    }

    private static (int From, int To)? Find(byte[] b, (int From, int To)? inside, params string[] path)
    {
        foreach (var name in path)
        {
            if (inside is not { } box)
                return null;
            inside = null;
            foreach (var found in Boxes(b, box.From, box.To))
                if (found.Name == name)
                {
                    inside = (found.From, found.To);
                    break;
                }
        }
        return inside;
    }

    private static PictureIndex? Parse(byte[] b)
    {
        int Int(int at) => (int)BinaryPrimitives.ReadUInt32BigEndian(b.AsSpan(at));

        foreach (var trak in Boxes(b, 8, b.Length).Where(x => x.Name == "trak"))
        {
            (int, int)? track = (trak.From, trak.To);
            if (
                Find(b, track, "mdia", "hdlr") is not { } handler
                || !b.AsSpan(handler.From + 8, 4).SequenceEqual("vide"u8)
                || Find(b, track, "mdia", "mdhd") is not { } clock
                || Find(b, track, "mdia", "minf", "stbl") is not { } table
                || Find(b, table, "stsd") is not { } kinds
                || Find(b, table, "stss") is not { } full
                || Find(b, table, "stts") is not { } times
                || Find(b, table, "stsc") is not { } groups
                || Find(b, table, "stsz") is not { } sizes
            )
                continue;
            var wide = Find(b, table, "co64");
            if ((wide ?? Find(b, table, "stco")) is not { } places)
                continue;

            var longClock = b[clock.From] == 1;
            var scale = Int(clock.From + (longClock ? 20 : 12));
            var length = longClock
                ? BinaryPrimitives.ReadInt64BigEndian(b.AsSpan(clock.From + 24))
                : (uint)Int(clock.From + 16);
            if (scale <= 0 || Setup(b, kinds) is not { } setup)
                continue;

            var wanted = new int[Int(full.From + 4)];
            for (var i = 0; i < wanted.Length; i++)
                wanted[i] = Int(full.From + 8 + i * 4) - 1;

            // Walks the pictures once, a run of equal ones at a time.
            var seconds = new double[wanted.Length];
            long sample = 0, time = 0;
            var next = 0;
            for (var i = 0; i < Int(times.From + 4) && next < wanted.Length; i++)
            {
                var count = Int(times.From + 8 + i * 8);
                var step = Int(times.From + 12 + i * 8);
                for (; next < wanted.Length && wanted[next] < sample + count; next++)
                    seconds[next] = (time + (wanted[next] - sample) * step) / (double)scale;
                sample += count;
                time += (long)count * step;
            }

            var same = Int(sizes.From + 4);
            int SizeAt(int i) => same > 0 ? same : Int(sizes.From + 12 + i * 4);
            var pictures = new List<Picture>(wanted.Length);
            var (chunks, runs) = (Int(places.From + 4), Int(groups.From + 4));
            var (first, run) = (0, 0);
            next = 0;
            for (var chunk = 0; chunk < chunks && next < wanted.Length; chunk++)
            {
                while (run + 1 < runs && Int(groups.From + 8 + (run + 1) * 12) <= chunk + 1)
                    run++;
                var inChunk = Int(groups.From + 12 + run * 12);
                if (wanted[next] < first + inChunk)
                {
                    var place = wide is not null
                        ? BinaryPrimitives.ReadInt64BigEndian(b.AsSpan(places.From + 8 + chunk * 8))
                        : (uint)Int(places.From + 8 + chunk * 4);
                    for (var i = first; i < first + inChunk && next < wanted.Length; i++)
                    {
                        if (i == wanted[next])
                            pictures.Add(new Picture(seconds[next++], place, SizeAt(i)));
                        place += SizeAt(i);
                    }
                }
                first += inChunk;
            }
            // One for a whole film, as open groups of AV1 leave it: it would stand for every moment.
            if (pictures.Count == 0 || pictures.Count == 1 && length > 60L * scale)
                continue;

            return new Mp4Index
            {
                Pictures = [.. pictures],
                Seconds = length / (double)scale,
                Hdr = setup.Hdr,
                _sets = setup.Sets,
                _lengthSize = setup.LengthSize,
                _format = setup.Format,
            };
        }
        return null;
    }

    /// <summary>What the decoder needs before any picture; null for another codec.</summary>
    private static (string Format, byte[] Sets, int LengthSize, bool Hdr)? Setup(byte[] b, (int From, int To) kinds)
    {
        foreach (var entry in Boxes(b, kinds.From + 8, kinds.To))
        {
            var inside = (entry.From + 78, entry.To);
            var hdr =
                Find(b, inside, "colr") is { } colour
                && b.AsSpan(colour.From, 4).SequenceEqual("nclx"u8)
                && b[colour.From + 7] is 16 or 18;
            using var sets = new MemoryStream();

            // Each set comes with its length in two bytes.
            int Copy(int at, int count)
            {
                for (; count > 0; count--)
                {
                    var size = BinaryPrimitives.ReadUInt16BigEndian(b.AsSpan(at));
                    sets.Write([0, 0, 0, 1]);
                    sets.Write(b, at + 2, size);
                    at += 2 + size;
                }
                return at;
            }

            if (Find(b, inside, "avcC") is { } avc)
            {
                var at = Copy(avc.From + 6, b[avc.From + 5] & 31);
                Copy(at + 1, b[at]);
                return ("h264", sets.ToArray(), (b[avc.From + 4] & 3) + 1, hdr);
            }
            if (Find(b, inside, "hvcC") is { } hevc)
            {
                var at = hevc.From + 23;
                for (var arrays = b[hevc.From + 22]; arrays > 0; arrays--)
                    at = Copy(at + 3, BinaryPrimitives.ReadUInt16BigEndian(b.AsSpan(at + 1)));
                return ("hevc", sets.ToArray(), (b[hevc.From + 21] & 3) + 1, hdr);
            }
            // The mark a picture starts with, which an MP4 leaves out, then the settings as they are.
            if (Find(b, inside, "av1C") is { } av1)
                return ("obu", [0x12, 0x00, .. b.AsSpan(av1.From + 4, av1.To - av1.From - 4)], 0, hdr);
        }
        return null;
    }
}
