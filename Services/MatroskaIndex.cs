using System.Buffers.Binary;

namespace Gelato.Services;

/// <summary>
/// Where the full pictures of a Matroska file are, read from its header and its cues: enough to fetch
/// one picture with one small request and hand it to ffmpeg as a file of its own.
/// </summary>
public sealed class MatroskaIndex : PictureIndex
{
    private const uint Ebml = 0x1A45DFA3;
    private const uint Segment = 0x18538067;
    private const uint SeekHead = 0x114D9B74;
    private const uint Info = 0x1549A966;
    private const uint Tracks = 0x1654AE6B;
    private const uint Cues = 0x1C53BB6B;
    private const uint Cluster = 0x1F43B675;

    /// <summary>The least a file needs in front of a cluster to be one.</summary>
    private byte[] Header { get; init; } = [];
    private int Track { get; init; }

    /// <summary>How long one tick of the file's clock is, in nanoseconds.</summary>
    private long Scale { get; init; }

    /// <summary>The same in seconds.</summary>
    public double Tick => Scale / 1e9;

    /// <summary>The subtitles the file's index lists line by line, by the number ffmpeg has for the stream.</summary>
    public IReadOnlyDictionary<int, EmbeddedSubtitle> Subtitles { get; private init; } =
        new Dictionary<int, EmbeddedSubtitle>();

    private readonly record struct Element(uint Id, int Start, int Data, long Size)
    {
        public long End => Data + Size;
    }

    public override string Format => "matroska";

    /// <summary>
    /// A cluster can hold several full pictures (mkvmerge writes some), and ffmpeg shows its first:
    /// from a picture's own block on, that is this one. The cluster in front of it says how long its
    /// size is only once it is read, so the read starts a few bytes before the block.
    /// </summary>
    public override long From(Picture picture) =>
        picture.Extra < 0 ? picture.Position : picture.Position + 4 + picture.Extra;

    public override byte[] Wrap(Picture picture, byte[] bytes)
    {
        if ((picture.Extra < 0 ? InCluster(picture, bytes) : BlockAt(bytes)) is not { } block)
            return [.. Header, .. bytes];
        return
        [
            .. Header,
            // A cluster of unknown size at 0 s.
            0x1F, 0x43, 0xB6, 0x75, 0x01, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xE7, 0x81, 0x00,
            .. bytes.AsSpan(block.Start),
        ];
    }

    /// <summary>The picture's block: after the rest of the cluster's size, 1 to 8 bytes.</summary>
    private Element? BlockAt(byte[] bytes)
    {
        for (var at = 1; at <= 8; at++)
        {
            if (VideoAt(bytes, at) is { } block)
                return block;
        }
        return null;
    }

    private Element? VideoAt(byte[] b, int at)
    {
        if (Next(b, at) is not { } e)
            return null;
        var data = e.Id switch
        {
            0xA3 => e.Data,
            0xA0 when Next(b, e.Data) is { Id: 0xA1 } block => block.Data,
            _ => -1,
        };
        return data > 0 && TrackOf(b, data) == Track ? e : null;
    }

    internal static async Task<PictureIndex?> ReadFileAsync(byte[] head, Func<long, int, Task<byte[]>> read)
    {
        if (Next(head, 0) is not { Id: Ebml } ebml || Next(head, (int)ebml.End) is not { Id: Segment } segment)
            return null;

        long cuesAt = -1;
        byte[]? info = null;
        byte[]? tracks = null;
        var scale = 1_000_000L;
        var length = 0d;
        for (var e = Next(head, segment.Data); e is { } x; e = x.End < head.Length ? Next(head, (int)x.End) : null)
        {
            if (x.Id == Cluster)
                break;
            if (x.Id == Cues)
                cuesAt = x.Start;
            if (x.End > head.Length)
                continue;
            switch (x.Id)
            {
                case SeekHead:
                    foreach (var seek in Children(head, x).Where(c => c.Id == 0x4DBB))
                    {
                        var parts = Children(head, seek).ToDictionary(c => c.Id);
                        if (
                            parts.TryGetValue(0x53AB, out var id)
                            && parts.TryGetValue(0x53AC, out var at)
                            && Number(head, id) == Cues
                        )
                            cuesAt = segment.Data + Number(head, at);
                    }
                    break;
                case Info:
                    info = head[x.Start..(int)x.End];
                    foreach (var c in Children(head, x).Where(c => c.Id == 0x2AD7B1))
                        scale = Number(head, c);
                    foreach (var c in Children(head, x).Where(c => c.Id == 0x4489))
                        length = c.Size == 4
                            ? BinaryPrimitives.ReadSingleBigEndian(head.AsSpan(c.Data, 4))
                            : BinaryPrimitives.ReadDoubleBigEndian(head.AsSpan(c.Data, 8));
                    break;
                case Tracks:
                    tracks = head[x.Start..(int)x.End];
                    break;
            }
        }

        if (cuesAt < 0 || info is null || tracks is null)
            return null;

        var (track, hdr) = VideoTrack(tracks);
        if (track == 0)
            return null;

        var cues = await read(cuesAt, 64 * 1024).ConfigureAwait(false);
        if (Next(cues, 0) is not { Id: Cues } whole || whole.End > 32 * 1024 * 1024)
            return null;
        if (whole.End > cues.Length)
            cues =
            [
                .. cues,
                .. await read(cuesAt + cues.Length, (int)whole.End - cues.Length).ConfigureAwait(false),
            ];

        var pictures = new List<Picture>();
        // Only the ones with every line in the index: MakeMKV lists none, others may list some.
        var subtitles = ListsEveryLine(info) ? SubtitleTracks(tracks) : [];
        foreach (var point in Children(cues, whole).Where(c => c.Id == 0xBB))
        {
            var second = 0d;
            foreach (var c in Children(cues, point))
            {
                if (c.Id == 0xB3)
                    second = Number(cues, c) * (double)scale / 1e9;
                if (c.Id != 0xB7)
                    continue;
                long on = 0, position = -1, relative = -1, lasts = 0;
                foreach (var p in Children(cues, c))
                {
                    if (p.Id == 0xF7)
                        on = Number(cues, p);
                    if (p.Id == 0xF1)
                        position = Number(cues, p);
                    if (p.Id == 0xF0)
                        relative = Number(cues, p);
                    if (p.Id == 0xB2)
                        lasts = Number(cues, p);
                }
                if (position >= 0 && relative >= 0 && subtitles.TryGetValue(on, out var subtitle))
                    subtitle.Lines.Add(
                        new EmbeddedSubtitle.Line(second, lasts * (double)scale / 1e9, segment.Data + position + 4 + relative)
                    );
                if (on == track && position >= 0)
                    pictures.Add(new Picture(second, segment.Data + position, relative));
            }
        }
        if (pictures.Count == 0)
            return null;

        return new MatroskaIndex
        {
            Header =
            [
                .. head[..(int)ebml.End],
                // A segment of unknown size: whatever follows belongs to it.
                0x18, 0x53, 0x80, 0x67, 0x01, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF,
                .. info,
                .. tracks,
            ],
            Hdr = hdr,
            Seconds = length * scale / 1e9,
            After = tracks.AsSpan().IndexOf("V_AV1"u8) >= 0 ? 384 * 1024 : 0,
            Track = track,
            Scale = scale,
            Pictures = [.. pictures.OrderBy(p => p.Second)],
            Subtitles = subtitles
                .Values.Where(s => s.Lines.Count is > 0 and <= EmbeddedSubtitle.AtMost)
                .ToDictionary(s => s.Stream),
        };
    }

    /// <summary>mkvmerge and ffmpeg put each line of a subtitle into the index.</summary>
    private static bool ListsEveryLine(byte[] info)
    {
        foreach (var app in Children(info, Next(info, 0)!.Value).Where(c => c.Id is 0x4D80 or 0x5741))
        {
            var name = info.AsSpan(app.Data, (int)app.Size);
            if (app.Id == 0x5741 ? name.StartsWith("mkvmerge"u8) : name.StartsWith("Lavf"u8))
                return true;
        }
        return false;
    }

    /// <summary>The text subtitles that can be read, by their track's number.</summary>
    private static Dictionary<long, EmbeddedSubtitle> SubtitleTracks(byte[] tracks)
    {
        var found = new Dictionary<long, EmbeddedSubtitle>();
        var stream = -1;
        foreach (var entry in Children(tracks, Next(tracks, 0)!.Value).Where(c => c.Id == 0xAE))
        {
            var parts = Children(tracks, entry).ToList();
            var type = parts.Where(p => p.Id == 0x83).Select(p => Number(tracks, p)).FirstOrDefault();
            // As ffmpeg counts them: video, audio, subtitles and metadata.
            if (type is not (1 or 2 or 0x11 or 0x21))
                continue;
            stream++;
            if (type != 0x11)
                continue;
            var codec = parts.Where(p => p.Id == 0x86).Select(p => Text(tracks, p)).FirstOrDefault();
            var ass = codec is "S_TEXT/ASS" or "S_TEXT/SSA";
            if (!ass && codec is not ("S_TEXT/UTF8" or "S_TEXT/ASCII"))
                continue;
            if (!TryPacking(tracks, parts, out var zlib, out var stripped))
                continue;
            found[parts.Where(p => p.Id == 0xD7).Select(p => Number(tracks, p)).FirstOrDefault()] = new EmbeddedSubtitle
            {
                Stream = stream,
                Ass = ass,
                Header = parts.Where(p => p.Id == 0x63A2).Select(p => Text(tracks, p)).FirstOrDefault() ?? "",
                Zlib = zlib,
                Stripped = stripped,
            };
        }
        return found;
    }

    /// <summary>How a track's lines are packed; false for a way that is not read here.</summary>
    private static bool TryPacking(byte[] b, List<Element> track, out bool zlib, out byte[] stripped)
    {
        zlib = false;
        stripped = [];
        var ways = track.Where(p => p.Id == 0x6D80).SelectMany(p => Children(b, p)).Where(p => p.Id == 0x6240).ToList();
        if (ways.Count == 0)
            return true;
        if (ways.Count > 1)
            return false;
        var way = Children(b, ways[0]).ToList();
        // For something else than its lines, or encrypted.
        if (way.Any(p => p.Id == 0x5032 && Number(b, p) != 1 || p.Id == 0x5033 && Number(b, p) != 0))
            return false;
        var packing = way.Where(p => p.Id == 0x5034).SelectMany(p => Children(b, p)).ToList();
        var by = packing.Where(p => p.Id == 0x4254).Select(p => Number(b, p)).FirstOrDefault();
        zlib = by == 0;
        if (by == 3)
            stripped = packing.Where(p => p.Id == 0x4255).Select(p => b[p.Data..(int)p.End]).FirstOrDefault() ?? [];
        return by is 0 or 3;
    }

    private static string Text(byte[] b, Element e) =>
        System.Text.Encoding.UTF8.GetString(b, e.Data, (int)e.Size).TrimEnd('\0');

    /// <summary>A subtitle's line out of the bytes read from its place on; null when it is not in them.</summary>
    /// <param name="end">How many bytes it needs, when those are too few.</param>
    public static (byte[] Text, long? Lasts)? LineIn(byte[] bytes, out long end)
    {
        end = 0;
        // Behind the rest of its cluster's size, 1 to 8 bytes.
        for (var at = 1; at <= 8; at++)
        {
            if (Next(bytes, at) is not { Id: 0xA0 or 0xA3 } e || e.Size > 1024 * 1024)
                continue;
            if (e.End > bytes.Length)
            {
                end = Math.Max(end, e.End);
                continue;
            }
            var block = e.Id == 0xA3 ? e : Children(bytes, e).FirstOrDefault(c => c.Id == 0xA1);
            if (block.Size < 4)
                continue;
            var data = block.Data;
            Length(bytes, ref data);
            long? lasts = null;
            if (e.Id == 0xA0)
                foreach (var c in Children(bytes, e).Where(c => c.Id == 0x9B))
                    lasts = Number(bytes, c);
            // Its time and flags; several lines in one block are not written for subtitles.
            return (bytes[data + 2] & 0x06) != 0 ? null : (bytes[(data + 3)..(int)block.End], lasts);
        }
        return null;
    }

    public override long? EndOf(Picture picture, byte[] bytes)
    {
        if (picture.Extra >= 0)
            return BlockAt(bytes)?.End;
        // Not read as far as the picture: it is somewhere in the rest of its cluster.
        return InCluster(picture, bytes)?.End ?? (Next(bytes, 0) is { Id: Cluster } c ? c.End : null);
    }

    /// <summary>
    /// The picture's block in the cluster the bytes start with, for an index that does not say where
    /// in it. MakeMKV starts a cluster with each of them, mkvmerge of 2007 has them anywhere in one:
    /// it is the block of the picture's time.
    /// </summary>
    private Element? InCluster(Picture picture, byte[] bytes)
    {
        if (Next(bytes, 0) is not { Id: Cluster } cluster)
            return null;
        var wanted = (long)Math.Round(picture.Second * 1e9 / Scale);
        var start = 0L;
        for (long at = cluster.Data; at < bytes.Length && Next(bytes, (int)at) is { } e; at = e.End)
        {
            if (e.Id == 0xE7 && e.End <= bytes.Length)
                start = Number(bytes, e);
            if (VideoAt(bytes, (int)at) is not { } block)
                continue;
            var time = e.Id == 0xA0 ? Next(bytes, e.Data)!.Value.Data : e.Data;
            Length(bytes, ref time);
            if (
                time + 2 <= bytes.Length
                && Math.Abs(start + BinaryPrimitives.ReadInt16BigEndian(bytes.AsSpan(time)) - wanted) <= 1
            )
                return block;
        }
        return null;
    }

    private static (int Track, bool Hdr) VideoTrack(byte[] tracks)
    {
        foreach (var entry in Children(tracks, Next(tracks, 0)!.Value).Where(c => c.Id == 0xAE))
        {
            var parts = Children(tracks, entry).ToList();
            if (!parts.Any(p => p.Id == 0x83 && Number(tracks, p) == 1))
                continue;
            var transfer = parts
                .Where(p => p.Id == 0xE0)
                .SelectMany(v => Children(tracks, v))
                .Where(p => p.Id == 0x55B0)
                .SelectMany(v => Children(tracks, v))
                .Where(p => p.Id == 0x55BA)
                .Select(p => Number(tracks, p))
                .FirstOrDefault();
            var number = parts.Where(p => p.Id == 0xD7).Select(p => (int)Number(tracks, p)).FirstOrDefault();
            return (number, transfer is 16 or 18);
        }
        return (0, false);
    }

    private static long TrackOf(byte[] b, int at) => Length(b, ref at) ?? -1;

    private static IEnumerable<Element> Children(byte[] b, Element parent)
    {
        var end = Math.Min(parent.End, b.Length);
        long at = parent.Data;
        while (at < end && Next(b, (int)at) is { } e)
        {
            if (e.End > end)
                yield break;
            yield return e;
            at = e.End;
        }
    }

    private static Element? Next(byte[] b, int at)
    {
        if (at < 0 || at >= b.Length || b[at] == 0)
            return null;
        var start = at;
        var idBytes = System.Numerics.BitOperations.LeadingZeroCount((uint)b[at]) - 23;
        if (idBytes > 4 || at + idBytes > b.Length)
            return null;
        uint id = 0;
        for (var i = 0; i < idBytes; i++)
            id = id << 8 | b[at++];
        return Length(b, ref at) is { } size ? new Element(id, start, at, size) : null;
    }

    private static long? Length(byte[] b, ref int at)
    {
        if (at >= b.Length || b[at] == 0)
            return null;
        var bytes = System.Numerics.BitOperations.LeadingZeroCount((uint)b[at]) - 23;
        if (at + bytes > b.Length)
            return null;
        long value = b[at++] & ((0x80 >> (bytes - 1)) - 1);
        for (var i = 1; i < bytes; i++)
            value = value << 8 | b[at++];
        // All ones: the size is not known, so it reaches as far as anything can.
        return value == (1L << (7 * bytes)) - 1 ? long.MaxValue / 4 : value;
    }

    private static long Number(byte[] b, Element e)
    {
        Span<byte> value = stackalloc byte[8];
        var size = (int)Math.Min(8, e.Size);
        b.AsSpan(e.Data, size).CopyTo(value[(8 - size)..]);
        return BinaryPrimitives.ReadInt64BigEndian(value);
    }
}
