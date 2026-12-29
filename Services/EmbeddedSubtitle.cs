using System.Globalization;
using System.IO.Compression;
using System.Text;

namespace Gelato.Services;

/// <summary>A text subtitle inside a Matroska file, and where the file's index says its lines are.</summary>
public sealed class EmbeddedSubtitle
{
    /// <summary>
    /// The most lines read one by one, a request each: a debrid node shut an address out, its playback
    /// too, after some 400 of them. A forced subtitle has 20 or so, a full one 1000.
    /// </summary>
    public const int AtMost = 50;

    /// <summary>What is read for a line at first: a longer one is read again.</summary>
    public const int Usual = 2048;

    /// <param name="Second">When it shows.</param>
    /// <param name="Lasts">For how long, 0 when the index does not say.</param>
    /// <param name="Position">Where to read it from.</param>
    public readonly record struct Line(double Second, double Lasts, long Position);

    /// <summary>The number ffmpeg has for it.</summary>
    public int Stream { get; init; }
    public bool Ass { get; init; }

    /// <summary>What stands in front of an ASS subtitle's lines.</summary>
    public string Header { get; init; } = "";
    public bool Zlib { get; init; }

    /// <summary>What each line begins with and the file leaves out.</summary>
    public byte[] Stripped { get; init; } = [];
    public List<Line> Lines { get; } = [];

    /// <summary>The subtitle as a file, SubRip or ASS as it is in the film.</summary>
    /// <param name="read">What was read for each of <see cref="Lines"/>.</param>
    /// <param name="tick">How long one tick of the film's clock is, in seconds.</param>
    public string Write((byte[] Text, long? Lasts)[] read, double tick)
    {
        var shown = Lines
            .Zip(read, (line, r) => (line.Second, Lasts: r.Lasts * tick ?? line.Lasts, Text: Unpack(r.Text)))
            .OrderBy(l => l.Second)
            .ToList();
        var file = new StringBuilder();
        if (Ass)
        {
            // Jellyfin does the same to the ones it extracts.
            file.Append(Header.Replace(",Arial,", ",Arial Unicode MS,", StringComparison.Ordinal).TrimEnd()).Append('\n');
            if (!Header.Contains("[Events]", StringComparison.OrdinalIgnoreCase))
                file.Append(
                    "\n[Events]\nFormat: Layer, Start, End, Style, Name, MarginL, MarginR, MarginV, Effect, Text\n"
                );
        }
        var number = 0;
        for (var i = 0; i < shown.Count; i++)
        {
            var (start, lasts, text) = shown[i];
            if (text.Length == 0)
                continue;
            // Without an end: until the next one.
            if (lasts <= 0)
                lasts = i + 1 < shown.Count ? Math.Clamp(shown[i + 1].Second - start, 0.5, 5) : 5;
            if (!Ass)
            {
                file.Append(CultureInfo.InvariantCulture, $"{++number}\n{Srt(start)} --> {Srt(start + lasts)}\n{text}\n\n");
                continue;
            }
            // In the film: its place in the order, its layer, and the rest as in the file.
            if (text.Split(',', 3) is [_, var layer, var rest])
                file.Append(CultureInfo.InvariantCulture, $"Dialogue: {layer},{AssTime(start)},{AssTime(start + lasts)},{rest}\n");
        }
        return file.ToString();
    }

    private string Unpack(byte[] text)
    {
        if (Zlib)
        {
            using var packed = new ZLibStream(new MemoryStream(text), CompressionMode.Decompress);
            using var plain = new MemoryStream();
            packed.CopyTo(plain);
            text = plain.ToArray();
        }
        return Encoding.UTF8.GetString([.. Stripped, .. text]).Trim('\0', '\r', '\n').ReplaceLineEndings(Ass ? "\\N" : "\n");
    }

    private static string Srt(double second) =>
        TimeSpan.FromMilliseconds(Math.Round(second * 1000)).ToString(@"hh\:mm\:ss\,fff", CultureInfo.InvariantCulture);

    private static string AssTime(double second) =>
        TimeSpan.FromMilliseconds(Math.Round(second * 100) * 10).ToString(@"h\:mm\:ss\.ff", CultureInfo.InvariantCulture);
}
