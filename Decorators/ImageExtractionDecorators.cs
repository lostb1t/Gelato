using Jellyfin.Database.Implementations.Entities;
using MediaBrowser.Controller.Chapters;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Controller.Trickplay;
using MediaBrowser.Model.Configuration;
using MediaBrowser.Model.Entities;
using Microsoft.AspNetCore.Http;

namespace Gelato.Decorators;

/// <summary>
/// Keeps Jellyfin's chapter image extraction away from Gelato's items, and answers a stream's
/// chapter images with its scrubbing previews (<see cref="Services.ChapterPictures"/>).
/// </summary>
/// <remarks>
/// The "Extract chapter images" task refreshes chapter images for every non-virtual video. A
/// stream row that has been probed has chapters and a video stream, so Jellyfin runs ffmpeg
/// against its debrid URL once per chapter, and when that fails it writes the path, URL and API
/// key included, to <c>cache/chapter-failures.txt</c>. Gelato's own probe is not affected because
/// it marks the item as a shortcut while it runs.
///
/// The inner call still runs, with <c>extractImages</c> off: Jellyfin then runs no ffmpeg,
/// reports success and only clears image paths that no longer exist. Local files with a Stremio
/// id are passed through.
/// </remarks>
public sealed class ChapterManagerDecorator(
    IChapterManager inner,
    Services.ChapterPictures pictures,
    IHttpContextAccessor http
) : IChapterManager
{
    public bool Supports(BaseItem item) => inner.Supports(item);

    public void SaveChapters(BaseItem item, IReadOnlyList<ChapterInfo> chapters) =>
        inner.SaveChapters(item, chapters);

    public ChapterInfo? GetChapter(Guid baseItemId, int index) =>
        pictures.Find(
            baseItemId,
            index,
            http.ReadRequest(ctx => ctx.Request.Query["tag"].FirstOrDefault(), null),
            inner.GetChapters
        ) ?? inner.GetChapter(baseItemId, index);

    public IReadOnlyList<ChapterInfo> GetChapters(Guid baseItemId) => inner.GetChapters(baseItemId);

    public Task<bool> RefreshChapterImages(
        Video video,
        IDirectoryService directoryService,
        IReadOnlyList<ChapterInfo> chapters,
        bool extractImages,
        bool saveChapters,
        CancellationToken cancellationToken
    ) =>
        inner.RefreshChapterImages(
            video,
            directoryService,
            chapters,
            extractImages && !video.IsGelatoPlaybackItem(),
            saveChapters,
            cancellationToken
        );

    public Task DeleteChapterDataAsync(Guid itemId, CancellationToken cancellationToken) =>
        inner.DeleteChapterDataAsync(itemId, cancellationToken);
}

/// <summary>
/// Keeps Jellyfin's trickplay generation away from Gelato's items.
/// </summary>
/// <remarks>
/// The "Generate Trickplay Images" task and library scans refresh trickplay for every non-virtual
/// video. Jellyfin only skips items without media streams, so a stream row that has been probed
/// passes, and trickplay then checks <c>File.Exists</c> on its URL and logs
/// "Media not found at {Path}" as a warning, once per configured width on every run. That URL
/// carries the debrid API key. Streams get theirs from <see cref="Services.InstantTrickplay"/>, and
/// with extraction disabled the same refresh would delete any trickplay data the item has.
/// Local files with a Stremio id are passed through.
/// </remarks>
public sealed class TrickplayManagerDecorator(
    ITrickplayManager inner,
    Services.InstantTrickplay instant,
    Lazy<MediaBrowser.Controller.Library.ILibraryManager> library
) : ITrickplayManager
{
    public Task RefreshTrickplayDataAsync(
        Video video,
        bool replace,
        LibraryOptions libraryOptions,
        CancellationToken cancellationToken
    ) =>
        video.IsGelatoPlaybackItem()
            ? Task.CompletedTask
            : inner.RefreshTrickplayDataAsync(video, replace, libraryOptions, cancellationToken);

    public Task MoveGeneratedTrickplayDataAsync(
        Video video,
        LibraryOptions libraryOptions,
        CancellationToken cancellationToken
    ) =>
        video.IsGelatoPlaybackItem()
            ? Task.CompletedTask
            : inner.MoveGeneratedTrickplayDataAsync(video, libraryOptions, cancellationToken);

    public TrickplayInfo CreateTiles(
        IReadOnlyList<string> images,
        int width,
        TrickplayOptions options,
        string outputDir
    ) => inner.CreateTiles(images, width, options, outputDir);

    public Task<Dictionary<int, TrickplayInfo>> GetTrickplayResolutions(Guid itemId) =>
        inner.GetTrickplayResolutions(itemId);

    public Task<IReadOnlyList<TrickplayInfo>> GetTrickplayItemsAsync(int limit, int offset) =>
        inner.GetTrickplayItemsAsync(limit, offset);

    public Task SaveTrickplayInfo(TrickplayInfo info) => inner.SaveTrickplayInfo(info);

    public Task DeleteTrickplayDataAsync(Guid itemId, CancellationToken cancellationToken) =>
        inner.DeleteTrickplayDataAsync(itemId, cancellationToken);

    public async Task<Dictionary<string, Dictionary<int, TrickplayInfo>>> GetTrickplayManifest(
        BaseItem item
    )
    {
        if (item is not Video video || !video.IsGelatoPlaybackItem())
            return await inner.GetTrickplayManifest(item).ConfigureAwait(false);

        var title = video.PrimaryVersionId is { } primary
            ? library.Value.GetItemById(primary) as Video ?? video
            : video;
        var versions = library.Value.GetLinkedAlternateVersions(title).ToList();
        // Jellyfin builds every version's media source for its answer, and has none for a stream:
        // only worth it for a file somebody merged in.
        var manifest =
            !title.IsGelatoPlaybackItem() || versions.Any(v => !v.IsStreamRow())
                ? await inner.GetTrickplayManifest(item).ConfigureAwait(false)
                : [];
        foreach (var (source, info) in instant.Listed(title, [.. versions.Where(v => v.IsStreamRow())]))
            manifest.TryAdd(source.ToString("N"), new() { [info.Width] = info });
        return manifest;
    }

    public async Task<string> GetTrickplayTilePathAsync(
        BaseItem item,
        int width,
        int index,
        bool saveWithMedia
    ) =>
        width == Services.InstantTrickplay.Width
        && item.IsGelatoPlaybackItem()
        && instant.RowOf(item) is { } row
        && instant.Describe(row) is not null
            ? await instant.GetAsync(row, index).ConfigureAwait(false) ?? string.Empty
            : await inner
                .GetTrickplayTilePathAsync(item, width, index, saveWithMedia)
                .ConfigureAwait(false);

    public string GetTrickplayDirectory(
        BaseItem item,
        int tileWidth,
        int tileHeight,
        int width,
        bool saveWithMedia = false
    ) => inner.GetTrickplayDirectory(item, tileWidth, tileHeight, width, saveWithMedia);

    public Task<string?> GetHlsPlaylist(Guid itemId, int width, string? apiKey) =>
        inner.GetHlsPlaylist(itemId, width, apiKey);
}
