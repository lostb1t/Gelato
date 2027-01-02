using System.Globalization;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Entities;

namespace Gelato.Services;

/// <summary>
/// The pictures of a stream's chapters: its scrubbing previews of those moments.
/// </summary>
/// <remarks>
/// Only previews that were made already: nothing is fetched for a page that is opened.
/// <see cref="InstantTrickplay"/> makes them once the stream has played a while. A client asks for
/// a chapter's picture by the id of the movie, whoever it is shown to, and the request carries no
/// user: the tag it got with the chapter says which version's picture it was.
/// </remarks>
public sealed class ChapterPictures(PreviewFiles files, Lazy<ILibraryManager> library)
{
    /// <summary>
    /// The preview that shows a chapter: the first one due after its start, which is often black.
    /// </summary>
    public static int IndexOf(long startTicks) =>
        (int)(startTicks / TimeSpan.TicksPerMillisecond / InstantTrickplay.IntervalMs) + 1;

    /// <summary>Tags the chapters that have a picture, for clients to ask for it.</summary>
    /// <param name="title">The movie or episode the version belongs to.</param>
    /// <param name="rowId">The version the chapters are of.</param>
    public void Tag(Guid title, Guid rowId, IEnumerable<ChapterInfo> chapters)
    {
        // Most titles of a list were never played.
        if (!files.HasAny(title) || library.Value.GetItemById(rowId) is not Video row || !row.IsStreamRow())
            return;

        foreach (var chapter in chapters)
        {
            if (FileOf(row, chapter) is not null)
                chapter.ImageTag = TagOf(row);
        }
    }

    /// <summary>
    /// A chapter with its picture, for a request that carries the tag from <see cref="Tag"/>; null
    /// when there is none.
    /// </summary>
    /// <param name="itemId">The item it was asked for: the title or the version itself.</param>
    /// <param name="chaptersOf">The chapters stored for a version.</param>
    public ChapterInfo? Find(
        Guid itemId,
        int index,
        string? tag,
        Func<Guid, IReadOnlyList<ChapterInfo>> chaptersOf
    )
    {
        if (
            index < 0
            || tag is not { Length: > 32 }
            || !Guid.TryParseExact(tag[..32], "N", out var rowId)
            || library.Value.GetItemById(rowId) is not Video row
            || !row.IsStreamRow()
            || (row.Id != itemId && row.PrimaryVersionId != itemId)
            || tag != TagOf(row)
        )
            return null;

        var chapter = chaptersOf(rowId).OrderBy(c => c.StartPositionTicks).ElementAtOrDefault(index);
        if (chapter is null || FileOf(row, chapter) is not { } file)
            return null;

        return new ChapterInfo
        {
            StartPositionTicks = chapter.StartPositionTicks,
            Name = chapter.Name,
            ImagePath = file,
            ImageDateModified = File.GetLastWriteTimeUtc(file),
        };
    }

    private string? FileOf(Video row, ChapterInfo chapter)
    {
        var index = IndexOf(chapter.StartPositionTicks);
        // A chapter that starts within the last seconds has none after its start.
        return files.PictureOf(row, index) ?? files.PictureOf(row, index - 1);
    }

    // With the file: another one under the same row has other pictures, and clients keep them.
    private static string TagOf(Video row) =>
        row.Id.ToString("N", CultureInfo.InvariantCulture) + PreviewFiles.KeyOf(row)[..8];
}
