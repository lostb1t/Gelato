using System.Collections.Concurrent;
using System.Text;
using Gelato.Providers;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Controller.Subtitles;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Globalization;
using Microsoft.Extensions.Logging;

namespace Gelato.Services;

/// <summary>
/// The addon's subtitle in the place of one inside a stream's file that would take the whole film to read.
/// </summary>
/// <remarks>
/// It is not attached to the item: Jellyfin starts a film with any subtitle that is a file of its own, for
/// everyone whose subtitle mode is "Default".
/// </remarks>
public sealed class AddonSubtitles(
    Lazy<SubtitleProvider> provider,
    Lazy<ILibraryManager> library,
    ILocalizationManager localization,
    IApplicationPaths paths,
    ILogger<AddonSubtitles> log
)
{
    private static readonly string[] Kinds = [".vtt", ".srt", ".ass"];

    /// <summary>How many are tried when one cannot be downloaded.</summary>
    private const int Tries = 3;

    /// <summary>For all of them together: a host that stops in the middle of its answer must not hold everyone who asks.</summary>
    private static readonly TimeSpan AtMost = TimeSpan.FromSeconds(30);

    private readonly ConcurrentDictionary<string, Lazy<Task<string?>>> _downloads = new(StringComparer.Ordinal);

    // Jellyfin deletes what is in its cache after 30 days.
    private string Root => Path.Combine(paths.CachePath, "gelato", "subtitles");

    /// <summary>The two-letter code of a language, as the addon's subtitles are compared by; null for none.</summary>
    public string? CodeOf(string? language) =>
        string.IsNullOrEmpty(language)
            ? null
            : localization.FindLanguageInfo(language)?.TwoLetterISOLanguageName?.ToLowerInvariant() is { Length: > 0 } code
                ? code
                : null;

    /// <summary>The languages the addon has subtitles in for a source's title, as <see cref="CodeOf"/> names them.</summary>
    public async Task<HashSet<string>> LanguagesAsync(MediaSourceInfo source)
    {
        if (RowOf(source) is not { } row)
            return [];
        // The title's list: it was fetched when its page was opened.
        var request = RequestFor(row, "", automated: true);
        if (SubtitleProvider.SearchId(request) is not { Length: > 0 } id)
            return [];
        var all = await provider
            .Value.GetSubtitlesAsync(id, SubtitleProvider.MediaType(request), true, CancellationToken.None)
            .ConfigureAwait(false);
        return
        [
            .. all.Select(s => s.TwoLetterISOLanguageName(localization)?.Trim().ToLowerInvariant())
                .Where(l => !string.IsNullOrEmpty(l))
                // "pt-br" serves "pt", as in a search.
                .SelectMany(l => new[] { l!, l!.Split('-')[0] }),
        ];
    }

    /// <summary>
    /// The addon's best subtitle for a source in a language, as a file; null when it has none that can be had.
    /// </summary>
    public async Task<string?> FileAsync(MediaSourceInfo source, string? language)
    {
        if (CodeOf(language) is not { } code || RowOf(source) is not { } row)
            return null;
        var path = Path.Combine(Root, $"{PreviewFiles.KeyOf(row)}-{code}");
        foreach (var kind in Kinds)
            if (File.Exists(path + kind))
                return path + kind;
        // Once for everyone who asks: a player that waits asks again meanwhile.
        var download = _downloads.GetOrAdd(path, _ => new Lazy<Task<string?>>(() => DownloadAsync(row, language!, code, path)));
        try
        {
            return await download.Value.ConfigureAwait(false);
        }
        finally
        {
            _downloads.TryRemove(new KeyValuePair<string, Lazy<Task<string?>>>(path, download));
        }
    }

    private async Task<string?> DownloadAsync(Video row, string language, string code, string path)
    {
        using var ending = new CancellationTokenSource(AtMost);
        // Asked with the file's name first, then for the title.
        foreach (var automated in (bool[])[false, true])
        {
            var request = RequestFor(row, language, automated);
            request.TwoLetterISOLanguageName = code;
            var found = await provider.Value.Search(request, ending.Token).WaitAsync(ending.Token).ConfigureAwait(false);
            foreach (var subtitle in found.Take(Tries))
            {
                try
                {
                    var answer = await provider.Value.GetSubtitles(subtitle.Id, ending.Token).ConfigureAwait(false);
                    using var bytes = new MemoryStream();
                    await using (answer.Stream.ConfigureAwait(false))
                        await answer.Stream.CopyToAsync(bytes).ConfigureAwait(false);
                    var kind = answer.Format is "vtt" or "ass" ? "." + answer.Format : ".srt";
                    // A host's error page is no subtitle.
                    if (!Encoding.Latin1.GetString(bytes.ToArray()).Contains(kind == ".ass" ? "Dialogue:" : "-->", StringComparison.Ordinal))
                        continue;
                    Directory.CreateDirectory(Root);
                    var temp = $"{path}.{Guid.NewGuid():N}.tmp";
                    await File.WriteAllBytesAsync(temp, bytes.ToArray()).ConfigureAwait(false);
                    File.Move(temp, path + kind, true);
                    log.LogDebug("Subtitle {Language}: the addon's is there for {Id}", code, row.Id);
                    return path + kind;
                }
                catch (Exception ex) when (ex is not OutOfMemoryException && !ending.IsCancellationRequested)
                {
                    log.LogDebug("Subtitle {Language}: the addon's was not downloaded: {Error}", code, ex.GetType().Name);
                }
            }
        }
        return null;
    }

    /// <summary>The stream a source plays, in a library that takes the addon's subtitles.</summary>
    private Video? RowOf(MediaSourceInfo source) =>
        Guid.TryParse(source.ETag, out var id)
        && library.Value.GetItemById(id) is Video row
        && row.IsStreamRow()
        && !library
            .Value.GetLibraryOptions(row)
            .DisabledSubtitleFetchers.Contains(provider.Value.Name, StringComparer.OrdinalIgnoreCase)
            ? row
            : null;

    private static SubtitleSearchRequest RequestFor(Video row, string language, bool automated) =>
        new()
        {
            ContentType = row is Episode ? VideoContentType.Episode : VideoContentType.Movie,
            IndexNumber = row.IndexNumber,
            ParentIndexNumber = row.ParentIndexNumber,
            Language = language,
            MediaPath = row.Path,
            Name = row.Name,
            ProductionYear = row.ProductionYear,
            ProviderIds = row.ProviderIds,
            IsAutomated = automated,
        };
}
