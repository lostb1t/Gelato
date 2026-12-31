namespace Gelato.Services;

/// <summary>Where a video file keeps its full pictures, the ones that need no other to be decoded.</summary>
public abstract class PictureIndex
{
    /// <param name="Second">When it shows.</param>
    /// <param name="Position">Where to read from.</param>
    /// <param name="Extra">What the kind of file needs to know besides.</param>
    public readonly record struct Picture(double Second, long Position, long Extra);

    public bool Hdr { get; protected init; }

    /// <summary>The length the file says it has; 0 when it does not say.</summary>
    public double Seconds { get; protected init; }

    /// <summary>How much after a full picture its decoder needs: AV1 in a Matroska file may show it only with a later one.</summary>
    public int After { get; protected init; }
    public Picture[] Pictures { get; protected init; } = [];

    /// <summary>What ffmpeg calls the bytes <see cref="Wrap"/> makes.</summary>
    public abstract string Format { get; }

    /// <summary>Where to read a picture from.</summary>
    public virtual long From(Picture picture) => picture.Position;

    /// <summary>How many bytes from there reach to its end; null while that is not in them.</summary>
    public abstract long? EndOf(Picture picture, byte[] bytes);

    /// <summary>The bytes read for a picture as something ffmpeg can open.</summary>
    public abstract byte[] Wrap(Picture picture, byte[] bytes);

    /// <summary>The index of a Matroska or MP4 file, or null when it has none.</summary>
    /// <param name="head">The file's first bytes.</param>
    /// <param name="read">Reads bytes of the file from a position.</param>
    public static async Task<PictureIndex?> ReadAsync(byte[] head, Func<long, int, Task<byte[]>> read) =>
        head.Length > 8 && head.AsSpan(4, 4).SequenceEqual("ftyp"u8)
            ? await Mp4Index.ReadFileAsync(head, read).ConfigureAwait(false)
            : await MatroskaIndex.ReadFileAsync(head, read).ConfigureAwait(false);

    /// <summary>
    /// Whether the film can be cut into pieces of that length where it has full pictures, each no
    /// more than two pieces late.
    /// </summary>
    public bool Allows(int seconds)
    {
        var pieces = 1;
        foreach (var picture in Pictures)
        {
            // As ffmpeg cuts: at the first one from there on, one piece at a time.
            if (picture.Second < pieces * seconds)
                continue;
            if (picture.Second > (pieces + 2) * seconds)
                return false;
            pieces++;
        }
        return pieces > 1;
    }

    /// <summary>The full picture closest to a second.</summary>
    public Picture Closest(double second)
    {
        int low = 0, high = Pictures.Length - 1;
        while (low < high)
        {
            var middle = (low + high) / 2;
            if (Pictures[middle].Second < second)
                low = middle + 1;
            else
                high = middle;
        }
        return low > 0 && second - Pictures[low - 1].Second < Pictures[low].Second - second
            ? Pictures[low - 1]
            : Pictures[low];
    }
}
