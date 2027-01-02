using Gelato.Services;
using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Globalization;
using Microsoft.Extensions.Logging;

namespace Gelato;

public class GelatoStremioProvider(
    string baseUrl,
    Services.StremioAddonClient addon,
    Services.TmdbClient tmdb,
    ILogger<GelatoStremioProvider> log,
    Services.GelatoCache cache
)
{
    /// <summary>The addon's URL, as a key for what depends on the addon.</summary>
    internal string AddonUrl => baseUrl;

    private StremioManifest? _manifest;
    private StremioCatalog? _movieSearchCatalog;
    private StremioCatalog? _seriesSearchCatalog;
    // The memos are regions of the cache (Services/GelatoCache.cs). The addon's metas are per
    // addon URL and type, as the request is: TMDB numbers movies and series apart, so tmdb:550 is
    // one of each. TMDB's answers do not depend on the addon.
    private string MetaKey(StremioMediaType mediaType, string id) =>
        $"{baseUrl}|{mediaType}|{id.ToLowerInvariant()}";

    private static string TmdbKey(string kind, string id) => $"{kind}|{id.ToLowerInvariant()}";

    /// <summary>
    /// Whether the addon is AIOStreams. Instances can rebrand the manifest id
    /// (<c>com.aiostreams.viren070</c> by default) and name, but keep the product in one of them.
    /// </summary>
    private static bool IsAioStreams(StremioManifest? manifest) =>
        manifest is not null
        && (
            manifest.Id.Contains("aiostreams", StringComparison.OrdinalIgnoreCase)
            || manifest.Name.Contains("aiostreams", StringComparison.OrdinalIgnoreCase)
        );

    // A manifest, when it is read again and whether a save asked for it (GelatoCache.Invalidate).
    private DateTime _manifestDue;
    private volatile bool _manifestExpired;
    private Task<StremioManifest?>? _manifestReading;
    private readonly object _manifestLock = new();

    // How often Expire ran, and how often when the read in flight started: one started before the
    // latest save may have gone out before a change in AIOStreams, so its answer is not taken.
    private int _expiries;
    private int _manifestReadingFrom;

    /// <summary>
    /// Makes the next use read the manifest again, and wait for it, (a save empties the metas
    /// read from the addon as it was).
    /// </summary>
    public void Expire()
    {
        lock (_manifestLock)
        {
            _expiries++;
            _manifestExpired = true;
        }
    }

    /// <summary>
    /// The addon's manifest. Read once and used for <see cref="Services.GelatoCache.ManifestLifetime"/>;
    /// the first use after that reads it again in the background and gets the one it has. After a
    /// configuration save, or with <paramref name="force"/>, the read is waited for. A read that
    /// fails keeps the manifest there was and is tried again after
    /// <see cref="Services.GelatoCache.ManifestRetry"/>, and so is one without a search catalog for
    /// movies or for series: AIOStreams leaves out an addon that does not answer in time, and
    /// says nothing about it.
    /// </summary>
    public async Task<StremioManifest?> GetManifestAsync(bool force = false)
    {
        var kept = _manifest;
        if (kept is null || force || _manifestExpired)
            return await ReadManifestOnce().ConfigureAwait(false);

        if (DateTime.UtcNow >= _manifestDue)
            _ = ReadManifestOnce();
        return kept;
    }

    private Task<StremioManifest?> ReadManifestOnce()
    {
        lock (_manifestLock)
        {
            if (_manifestReading is { IsCompleted: false } reading && _manifestReadingFrom == _expiries)
                return reading;
            _manifestReadingFrom = _expiries;
            return _manifestReading = ReadManifestAsync(_expiries);
        }
    }

    private async Task<StremioManifest?> ReadManifestAsync(int from)
    {
        // Before the request: a save while it runs asks for another one.
        _manifestExpired = false;
        try
        {
            var m = await addon.GetManifestAsync().ConfigureAwait(false);
            // A save came in meanwhile: the read after it decides. Without a manifest yet, this one
            // is kept until then rather than leaving its waiters with none.
            if (from != Volatile.Read(ref _expiries) && _manifest is not null)
                return _manifest;
            if (m is null)
            {
                _manifestDue = DateTime.UtcNow + Services.GelatoCache.ManifestRetry;
                return _manifest;
            }

            StremioCatalog? SearchCatalog(StremioMediaType type) =>
                m.Catalogs?.Where(c =>
                        string.Equals(
                            c.Type,
                            type.ToString(),
                            StringComparison.CurrentCultureIgnoreCase
                        ) && c.IsSearchCapable()
                    )
                    .OrderBy(c => c.Id.Contains("people", StringComparison.OrdinalIgnoreCase))
                    .FirstOrDefault();

            var movie = SearchCatalog(StremioMediaType.Movie);
            var series = SearchCatalog(StremioMediaType.Series);
            // Said on the first read and when it changes, not on every read after the lifetime.
            var first = _manifest is null;
            if (first || movie?.Id != _movieSearchCatalog?.Id)
            {
                if (movie == null)
                    log.LogWarning("manifest has no search-capable movie catalog");
                else
                    log.LogDebug("manifest uses movie search catalog: {Id}", movie.Id);
            }

            if (first || series?.Id != _seriesSearchCatalog?.Id)
            {
                if (series == null)
                    log.LogWarning("manifest has no search-capable series catalog");
                else
                    log.LogDebug("manifest uses series search catalog: {Id}", series.Id);
            }

            _movieSearchCatalog = movie;
            _seriesSearchCatalog = series;
            _manifest = m;
            var lifetime = Services.GelatoCache.ManifestLifetime;
            var retry = Services.GelatoCache.ManifestRetry;
            _manifestDue =
                DateTime.UtcNow
                + ((movie is null || series is null) && retry < lifetime ? retry : lifetime);
            return m;
        }
        catch (Exception ex)
        {
            log.LogWarning(ex, "GetManifestAsync: cannot fetch manifest");
            _manifestDue = DateTime.UtcNow + Services.GelatoCache.ManifestRetry;
            return _manifest;
        }
    }

    /// <summary>
    /// Whether the manifest in use has a search catalog for movies and for series; null before the
    /// first read.
    /// </summary>
    internal (bool Movie, bool Series)? SearchInUse =>
        _manifest is null ? null : (_movieSearchCatalog is not null, _seriesSearchCatalog is not null);

    public async Task<bool> IsReady()
    {
        var m = await GetManifestAsync();
        return m is not null;
    }

    public async Task<StremioMeta?> GetMetaAsync(
        string id,
        StremioMediaType mediaType,
        TimeSpan? ttl = null
    )
    {
        return await cache
            .GetOrAddAsync(
                Services.GelatoCache.Addon,
                MetaKey(mediaType, id),
                () => addon.GetMetaAsync(id, mediaType),
                ttl: ttl
            )
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Fetches the meta of a catalog result by every id it carries: its own (<c>tt</c>,
    /// <c>tmdb:</c>, ...) and, when it has one, its <c>imdb_id</c>. An addon's meta resource does
    /// not have to accept both formats - AIOStreams' tmdb-addon preset declares only <c>tmdb:</c>
    /// and answers 404 for an IMDb id - so asking for one id alone can fail although the addon has
    /// the meta under the other one. The answer keeps the result's TMDB id
    /// (<see cref="StremioMeta.WithTmdbId"/>).
    /// </summary>
    public async Task<StremioMeta?> GetMetaAsync(StremioMeta meta, TimeSpan? ttl = null)
    {
        var answer = await GetMetaAsync([meta.ImdbId, meta.Id], meta.Type, ttl)
            .ConfigureAwait(false);
        return answer?.WithTmdbId(meta.TmdbIdOfId(), meta.Type);
    }

    /// <summary>
    /// The addon meta ids an item's provider ids stand for, best first: the IMDb and TMDB ids
    /// every catalog keys on, then the addon's own id and the ids <see cref="GelatoManager.IntoBaseItem"/>
    /// writes for the namespaces an anime addon hands out.
    /// </summary>
    /// <remarks>
    /// Only IMDb and TMDB used to be looked at, so an item carrying neither could never have its
    /// meta fetched again: the tree sync and the series page both gave up on it ("has no imdb and
    /// tmdb ID"), and the seasons it was created with were all it ever got (lostb1t/Gelato#225).
    /// Anime is where that happens - the catalogs hand out <c>kitsu:</c>, <c>mal:</c>,
    /// <c>anilist:</c> and <c>anidb:</c> ids, and plenty of titles have no IMDb or TMDB id at all -
    /// while playback kept working, because <see cref="StremioUri.FromBaseItem"/> has always fallen
    /// back to the addon's own id.
    /// </remarks>
    private static IEnumerable<string?> MetaIdCandidates(
        IReadOnlyDictionary<string, string> providerIds
    )
    {
        string? Id(string provider, string prefix = "")
        {
            return
                providerIds.TryGetValue(provider, out var value)
                && !string.IsNullOrWhiteSpace(value)
                ? prefix + value
                : null;
        }

        yield return Id(nameof(MetadataProvider.Imdb));
        yield return Id(nameof(MetadataProvider.Tmdb), "tmdb:");
        // The id the addon itself gave the item, already in the addon's own format.
        yield return Id("Stremio");
        yield return Id("Kitsu", "kitsu:");
        yield return Id("Mal", "mal:");
        yield return Id("Anilist", "anilist:");
        yield return Id("AniDB", "anidb:");
        yield return Id(nameof(MetadataProvider.Tvdb), "tvdb:");
        yield return Id(nameof(MetadataProvider.TvMaze), "tvmaze:");
    }

    /// <summary>
    /// Whether those provider ids name anything the addon's meta resource could be asked for.
    /// </summary>
    public static bool HasMetaId(IReadOnlyDictionary<string, string> providerIds) =>
        MetaIdCandidates(providerIds).Any(id => !string.IsNullOrWhiteSpace(id));

    /// <inheritdoc cref="GetMetaAsync(StremioMeta, TimeSpan?)"/>
    public async Task<StremioMeta?> GetMetaAsync(
        IReadOnlyDictionary<string, string> providerIds,
        StremioMediaType mediaType,
        TimeSpan? ttl = null
    )
    {
        return await GetMetaAsync(MetaIdCandidates(providerIds), mediaType, ttl)
            .ConfigureAwait(false);
    }

    public async Task<StremioMeta?> GetMetaAsync(BaseItem item)
    {
        // Not a failure: the meta is looked up under the item's other ids too.
        if (item.GetProviderId("Imdb") is null)
            log.LogDebug("GetMetaAsync: {Name} has no imdb ID", item.Name);

        if (!HasMetaId(item.ProviderIds))
        {
            log.LogWarning("GetMetaAsync: {Name} has no id the addon could serve", item.Name);
            return null;
        }

        return await GetMetaAsync(item.ProviderIds, item.GetBaseItemKind().ToStremio())
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Asks for the meta under each of <paramref name="ids"/> until one answers. The addon's
    /// manifest decides the order: an id whose prefix its meta resource declares goes first, so
    /// the id the addon cannot serve is only ever tried as a fallback. Blanks and duplicates drop
    /// out; the last id's failure is the caller's, as a single-id lookup's always was.
    /// </summary>
    private async Task<StremioMeta?> GetMetaAsync(
        IEnumerable<string?> ids,
        StremioMediaType mediaType,
        TimeSpan? ttl = null
    )
    {
        var candidates = ids.Where(id => !string.IsNullOrWhiteSpace(id))
            .Select(id => id!)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (candidates.Count == 0)
            return null;

        if (candidates.Count > 1)
        {
            var prefixes = await MetaIdPrefixesAsync(mediaType).ConfigureAwait(false);
            if (prefixes.Count > 0)
                candidates = candidates
                    .OrderByDescending(id =>
                        prefixes.Any(p => id.StartsWith(p, StringComparison.OrdinalIgnoreCase))
                    )
                    .ToList();
        }

        for (var i = 0; i < candidates.Count; i++)
        {
            var last = i == candidates.Count - 1;
            try
            {
                var meta = await GetMetaAsync(candidates[i], mediaType, ttl).ConfigureAwait(false);
                if (meta is not null || last)
                    return meta;
            }
            catch (Exception ex) when (!last)
            {
                // The line below says a fallback follows; the exception is for debugging.
                log.LogDebug(
                    ex,
                    "GetMetaAsync: {Addon} cannot serve meta for {Id}",
                    Redact.Url(baseUrl),
                    candidates[i]
                );
            }

            log.LogInformation(
                "GetMetaAsync: no meta for {Id}, asking for {Fallback} instead",
                candidates[i],
                candidates[i + 1]
            );
        }

        return null;
    }

    /// <summary>
    /// Whether the addon's meta resource takes <c>tmdb:</c> ids for this type: it declares that
    /// prefix, or none at all. One that declares only <c>tt</c> (Cinemeta) cannot open a title
    /// known by its TMDB id alone.
    /// </summary>
    public async Task<bool> ServesTmdbMetaAsync(StremioMediaType mediaType)
    {
        var prefixes = await MetaIdPrefixesAsync(mediaType).ConfigureAwait(false);
        return prefixes.Count == 0
            || prefixes.Any(p => p.StartsWith("tmdb", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// The id prefixes the addon's meta resource declares for this type. Empty when the manifest
    /// is unreachable or says nothing about them - the ids are then all tried in order.
    /// </summary>
    private async Task<List<string>> MetaIdPrefixesAsync(StremioMediaType mediaType)
    {
        var manifest = await GetManifestAsync().ConfigureAwait(false);
        if (manifest is null)
            return [];

        var type = mediaType.ToString().ToLowerInvariant();
        return manifest
            .Resources.Where(r =>
                string.Equals(r.Name, "meta", StringComparison.OrdinalIgnoreCase)
                && (
                    r.Types.Count == 0
                    || r.Types.Any(t => string.Equals(t, type, StringComparison.OrdinalIgnoreCase))
                )
            )
            .SelectMany(r => r.IdPrefixes)
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .ToList();
    }

    /// <summary>
    /// How long a movie's TMDB release dates and watch providers are kept. Search asks for every
    /// movie hit that premiered within the last year, and the same titles come up again and
    /// again; both lists change at most daily.
    /// </summary>
    private sealed record ReleaseInfo(TmdbReleaseDatesContainer Dates, bool HasWatchProviders);

    /// <summary>
    /// Fetches TMDB release dates and whether TMDB lists a watch provider for the given movie
    /// meta, memoised per movie.
    /// </summary>
    public async Task EnrichDigitalReleaseDateAsync(
        StremioMeta meta,
        CancellationToken cancellationToken
    )
    {
        if (meta.App_Extras?.ReleaseDates is not null)
            return;

        if (
            cache.TryGet(
                Services.GelatoCache.Tmdb,
                TmdbKey("release", meta.Id),
                out ReleaseInfo? known
            ) && known is not null
        )
        {
            meta.App_Extras ??= new StremioAppExtras();
            meta.App_Extras.ReleaseDates = known.Dates;
            meta.App_Extras.HasWatchProviders = known.HasWatchProviders;
            return;
        }

        await FetchReleaseInfoAsync(meta, cancellationToken).ConfigureAwait(false);

        if (meta.App_Extras?.ReleaseDates is { } dates)
        {
            cache.Set(
                Services.GelatoCache.Tmdb,
                TmdbKey("release", meta.Id),
                new ReleaseInfo(dates, meta.App_Extras.HasWatchProviders)
            );
        }
    }

    /// <summary>
    /// Sets a series' TMDB content ratings, per country, memoised per series for
    /// the TMDB region's lifetime: what the parental control of a user judges a series the
    /// library does not hold by. A series TMDB does not know gets an empty list, so it is unrated
    /// rather than unknown; one TMDB did not answer for keeps none.
    /// </summary>
    public async Task EnrichContentRatingsAsync(
        StremioMeta meta,
        CancellationToken cancellationToken
    )
    {
        if (meta.Type != StremioMediaType.Series || meta.App_Extras?.ContentRatings is not null)
            return;

        if (
            cache.TryGet(
                Services.GelatoCache.Tmdb,
                TmdbKey("ratings", meta.Id),
                out List<TmdbContentRating>? known
            ) && known is not null
        )
        {
            meta.App_Extras ??= new StremioAppExtras();
            meta.App_Extras.ContentRatings = known;
            return;
        }

        var providerIds = meta.GetProviderIds();
        try
        {
            var tmdbId = providerIds.GetValueOrDefault(nameof(MetadataProvider.Tmdb));
            if (
                string.IsNullOrWhiteSpace(tmdbId)
                && providerIds.GetValueOrDefault(nameof(MetadataProvider.Imdb)) is
                { Length: > 0 } imdbId
            )
            {
                tmdbId = await tmdb.FindSeriesIdByImdbIdAsync(imdbId, cancellationToken)
                    .ConfigureAwait(false);
            }

            var ratings = new List<TmdbContentRating>();
            if (!string.IsNullOrWhiteSpace(tmdbId))
            {
                ratings = await tmdb.GetContentRatingsAsync(tmdbId, cancellationToken)
                    .ConfigureAwait(false);
            }

            meta.App_Extras ??= new StremioAppExtras();
            meta.App_Extras.ContentRatings = ratings;
            cache.Set(Services.GelatoCache.Tmdb, TmdbKey("ratings", meta.Id), ratings);
        }
        catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            meta.App_Extras ??= new StremioAppExtras();
            meta.App_Extras.ContentRatings = [];
            cache.Set(
                Services.GelatoCache.Tmdb,
                TmdbKey("ratings", meta.Id),
                new List<TmdbContentRating>()
            );
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException)
        {
            log.LogDebug(ex, "EnrichContentRatings: no answer for {Id} ({Name})", meta.Id, meta.Name);
        }
    }

    private async Task FetchReleaseInfoAsync(StremioMeta meta, CancellationToken cancellationToken)
    {
        log.LogDebug("EnrichDigitalReleaseDate: asking TMDB for {Id} ({Name})", meta.Id, meta.Name);
        var providerIds = meta.GetProviderIds();
        var tmdbId = providerIds.GetValueOrDefault(nameof(MetadataProvider.Tmdb));
        if (string.IsNullOrWhiteSpace(tmdbId))
        {
            // An addon that reports no TMDB id of its own leaves only the imdb id the catalog
            // keys on. TMDB's movie details take that id, so one request answers both which
            // movie it is and its release dates; /find and then /release_dates took two round
            // trips, 0.3 s each, on every movie opened from search.
            var imdbId = providerIds.GetValueOrDefault(nameof(MetadataProvider.Imdb));
            if (string.IsNullOrWhiteSpace(imdbId))
                return;

            if (
                !cache.TryGet(
                    Services.GelatoCache.TmdbIds,
                    TmdbKey("by-imdb", imdbId),
                    out tmdbId
                )
            )
            {
                await EnrichByImdbIdAsync(meta, imdbId, cancellationToken).ConfigureAwait(false);
                return;
            }
            if (string.IsNullOrWhiteSpace(tmdbId))
                return;
        }

        try
        {
            // The movie details with both lists appended, not /release_dates alone: the watch
            // providers come along in the same request.
            ApplyTmdbMovie(
                meta,
                await tmdb.GetMovieReleaseDatesAsync(tmdbId, cancellationToken)
                    .ConfigureAwait(false)
            );
        }
        // An addon can map the movie to a TMDB id TMDB does not have (deleted or merged there).
        // Asking with that id again on every run would leave the movie without a digital release
        // date, so unreleased for good: look the movie up by its imdb id instead.
        catch (HttpRequestException ex)
            when (ex.StatusCode == HttpStatusCode.NotFound
                && providerIds.GetValueOrDefault(nameof(MetadataProvider.Imdb)) is { Length: > 0 } imdbId
                // TMDB already said it has no movie under that imdb id either.
                && !(
                    cache.TryGet(
                        Services.GelatoCache.TmdbIds,
                        TmdbKey("by-imdb", imdbId),
                        out string? known
                    ) && known is null
                )
            )
        {
            log.LogDebug(
                "EnrichDigitalReleaseDate: TMDB has no tmdb:{TmdbId} ({Name}, {Id}), looking it up by {ImdbId}",
                tmdbId,
                meta.Name,
                meta.Id,
                imdbId
            );
            await EnrichByImdbIdAsync(meta, imdbId, cancellationToken).ConfigureAwait(false);
        }
        // Any other error from TMDB is not transient either.
        catch (HttpRequestException ex) when (ex.StatusCode is not null)
        {
            log.LogWarning(
                "EnrichDigitalReleaseDate: TMDB answered {Status} for tmdb:{TmdbId} ({Name}, {Id}), no digital release date",
                (int)ex.StatusCode,
                tmdbId,
                meta.Name,
                meta.Id
            );
        }
        catch (Exception ex)
        {
            log.LogDebug(ex, "EnrichDigitalReleaseDate: failed for tmdb:{TmdbId}", tmdbId);
        }
    }

    /// <summary>
    /// The IMDb id TMDB lists for a movie or series, or null when it lists none or cannot be
    /// asked. For a meta provider that serves <c>tt</c> ids only (Cinemeta) and a caller that has
    /// a TMDB id alone.
    /// </summary>
    public Task<string?> GetImdbIdFromTmdbAsync(
        string tmdbId,
        StremioMediaType mediaType,
        CancellationToken cancellationToken
    ) => tmdb.GetExternalIdAsync(tmdbId, mediaType, "imdb_id", cancellationToken);

    /// <summary>
    /// TMDB's imdb ids by kind and TMDB id, as <see cref="GetImdbIdFromTmdbAsync"/> answered
    /// them: a title's imdb id does not change, so it is asked for once.
    /// </summary>
    /// <summary>
    /// <see cref="GetImdbIdFromTmdbAsync"/>, remembered. A failed request is not remembered.
    /// </summary>
    public async Task<string?> GetCachedImdbIdFromTmdbAsync(
        string tmdbId,
        StremioMediaType mediaType,
        CancellationToken cancellationToken
    )
    {
        return await cache
            .GetOrAddAsync(
                Services.GelatoCache.TmdbIds,
                TmdbKey("imdb", $"{mediaType}:{tmdbId}"),
                () => GetImdbIdFromTmdbAsync(tmdbId, mediaType, cancellationToken),
                ct: cancellationToken
            )
            .ConfigureAwait(false);
    }

    /// <summary>
    /// TMDB's TVDB ids of series by TMDB id: a series' TVDB id does not change, so it is asked
    /// for once.
    /// </summary>
    /// <summary>
    /// The TVDB id TMDB lists for a series, remembered, or null when it lists none or cannot be
    /// asked. A failed request is not remembered.
    /// </summary>
    public async Task<string?> GetCachedTvdbIdFromTmdbAsync(
        string tmdbId,
        CancellationToken cancellationToken
    )
    {
        return await cache
            .GetOrAddAsync(
                Services.GelatoCache.TmdbIds,
                TmdbKey("tvdb", tmdbId),
                () =>
                    tmdb.GetExternalIdAsync(
                        tmdbId,
                        StremioMediaType.Series,
                        "tvdb_id",
                        cancellationToken
                    ),
                ct: cancellationToken
            )
            .ConfigureAwait(false);
    }

    /// <summary>
    /// A person's movie and series credits from TMDB, in <paramref name="language"/>, memoised
    /// per person and language (a filmography changes rarely, and a person page asks for it once
    /// per section), or null when TMDB does not answer.
    /// </summary>
    public async Task<TmdbPersonCredits?> GetPersonCreditsAsync(
        string tmdbPersonId,
        string? language,
        CancellationToken cancellationToken
    )
    {
        var key = TmdbKey("credits", $"{tmdbPersonId}|{language}");
        if (
            cache.TryGet(Services.GelatoCache.Tmdb, key, out TmdbPersonCredits? known)
            && known is not null
        )
        {
            log.LogDebug("GetPersonCredits: person {TmdbId} from the cache", tmdbPersonId);
            return known;
        }

        var credits = await tmdb.GetPersonCreditsAsync(tmdbPersonId, language, cancellationToken)
            .ConfigureAwait(false);
        if (credits is not null)
            cache.Set(Services.GelatoCache.Tmdb, key, credits);
        return credits;
    }

    /// <summary>
    /// TMDB's recommendations for a movie or series, or null when TMDB does not answer. Not
    /// memoised: <see cref="Services.TmdbTitleLists"/> keeps them.
    /// </summary>
    public Task<List<TmdbTitle>?> GetRecommendationsAsync(
        StremioMediaType mediaType,
        string id,
        string? language,
        CancellationToken cancellationToken
    ) => tmdb.GetRecommendationsAsync(mediaType, id, language, cancellationToken);

    /// <summary>
    /// The TMDB id of the movie or series TMDB knows under an imdb or TVDB id, "" when TMDB
    /// knows none, null when it does not answer.
    /// </summary>
    public Task<string?> FindTmdbIdAsync(
        string externalId,
        string source,
        StremioMediaType mediaType,
        CancellationToken cancellationToken
    ) => tmdb.FindIdAsync(externalId, source, mediaType, cancellationToken);

    /// <summary>
    /// Sets the release dates of the movie TMDB knows under <paramref name="imdbId"/>, and
    /// memoises its TMDB id. A movie TMDB does not know (404) is memoised as null, so a library
    /// full of movies without a digital release date does not ask for the same id over and over.
    /// </summary>
    private async Task EnrichByImdbIdAsync(
        StremioMeta meta,
        string imdbId,
        CancellationToken cancellationToken
    )
    {
        try
        {
            var movie = await tmdb.GetMovieReleaseDatesAsync(imdbId, cancellationToken)
                .ConfigureAwait(false);
            cache.Set(
                Services.GelatoCache.TmdbIds,
                TmdbKey("by-imdb", imdbId),
                movie?.Id?.ToString(CultureInfo.InvariantCulture)
            );
            ApplyTmdbMovie(meta, movie);
        }
        catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            cache.Set<string?>(Services.GelatoCache.TmdbIds, TmdbKey("by-imdb", imdbId), null);
        }
        catch (Exception ex)
        {
            log.LogDebug(ex, "EnrichDigitalReleaseDate: failed for {ImdbId}", imdbId);
        }
    }

    /// <summary>
    /// How long a stream answer asked for ahead waits to be taken. The addon's own timeout: an
    /// answer that took longer than that is not coming.
    /// </summary>
    private static readonly TimeSpan StreamsAheadLifetime = TimeSpan.FromSeconds(30);

    private AheadOfTime<List<StremioStream>>? _streamsAhead;

    // A request that nobody took was one too many: it is logged, so that it can be counted.
    private AheadOfTime<List<StremioStream>> StreamsAhead =>
        LazyInitializer.EnsureInitialized(
            ref _streamsAhead,
            () =>
                new AheadOfTime<List<StremioStream>>(
                    StreamsAheadLifetime,
                    key =>
                        log.LogDebug(
                            "StartStreamsAhead: nobody took the streams asked for ahead for {Key}",
                            key
                        )
                )
        );

    private static string StreamsKey(StremioUri uri) => $"{uri.MediaType}:{uri.ExternalId}";

    /// <summary>
    /// Asks for a title's streams before anything needs them, for the next
    /// <see cref="GetStreamsAsync(StremioUri)"/> of the same title to take. Whoever knows that a
    /// stream sync is about to follow calls this: the answer is the addon's slowest (0.6 to
    /// 1.5 s), and it does not depend on what the caller does in between.
    /// </summary>
    public void StartStreamsAhead(StremioUri uri) =>
        StreamsAhead.Start(
            StreamsKey(uri),
            () =>
            {
                log.LogDebug(
                    "StartStreamsAhead: asking for the streams of {Id} ahead of their sync",
                    uri.ExternalId
                );
                return GetStreamsAsync(uri.ExternalId, uri.MediaType);
            }
        );

    private static void ApplyTmdbMovie(StremioMeta meta, TmdbMovieReleaseDates? movie)
    {
        if (movie?.ReleaseDates is not { } container)
            return;

        meta.App_Extras ??= new StremioAppExtras();
        meta.App_Extras.ReleaseDates = container;
        meta.App_Extras.HasWatchProviders = movie.WatchProviders?.Any() ?? false;
    }

    public async Task<List<StremioStream>> GetStreamsAsync(StremioUri uri)
    {
        if (StreamsAhead.TryTake(StreamsKey(uri)) is { } ahead)
        {
            log.LogDebug(
                "GetStreamsAsync: taking the answer asked for ahead for {Id}",
                uri.ExternalId
            );
            return await ahead.ConfigureAwait(false);
        }

        return await GetStreamsAsync(uri.ExternalId, uri.MediaType);
    }

    private async Task<List<StremioStream>> GetStreamsAsync(string id, StremioMediaType mediaType)
    {
        var manifest = await GetManifestAsync().ConfigureAwait(false);
        return await addon.GetStreamsAsync(id, mediaType, IsAioStreams(manifest));
    }

    public async Task<List<StremioSubtitle>> GetSubtitlesAsync(
        string id,
        StremioMediaType mediaType,
        SubtitleExtras? extras = null
    )
    {
        return await addon.GetSubtitlesAsync(id, mediaType, extras);
    }

    public async Task<IReadOnlyList<StremioMeta>> GetCatalogMetasAsync(
        string id,
        string mediaType,
        string? search = null,
        int? skip = null
    )
    {
        return await addon.GetCatalogAsync(id, mediaType, search, skip);
    }

    public async Task<IReadOnlyList<StremioMeta>> SearchAsync(
        string query,
        StremioMediaType mediaType,
        int? skip = null
    )
    {
        var manifest = await GetManifestAsync();
        if (manifest == null)
            return [];

        StremioCatalog? Catalog() =>
            mediaType switch
            {
                StremioMediaType.Movie => _movieSearchCatalog,
                StremioMediaType.Series => _seriesSearchCatalog,
                _ => null,
            };

        // Nothing to search with, and the manifest is being read again: this search waits for it
        // rather than finding nothing once more.
        if (Catalog() is null && _manifestReading is { IsCompleted: false } reading)
            await reading.ConfigureAwait(false);

        var catalog = Catalog();
        if (catalog == null)
        {
            log.LogError(
                "SearchAsync: the addon has no search catalog for {mediaType}. Either none is enabled in AIOStreams, or its metadata addon did not answer; the manifest is read again in a few minutes.",
                mediaType
            );
            return [];
        }

        return await GetCatalogMetasAsync(catalog.Id, mediaType.ToString(), query, skip);
    }
}

#region Request Models

// ReSharper disable ClassNeverInstantiated.Global
// ReSharper disable CollectionNeverUpdated.Global
// ReSharper disable UnusedAutoPropertyAccessor.Global
public class StremioManifest
{
    public string Name { get; set; } = "";
    public string Id { get; set; } = "";
    public string Version { get; set; } = "";
    public string? Description { get; set; }
    public List<StremioCatalog> Catalogs { get; set; } = new();
    public List<StremioResource> Resources { get; set; } = new();
    public List<string> Types { get; set; } = new();
    public string? Background { get; set; }
    public string? Logo { get; set; }
    public StremioBehaviorHints? BehaviorHints { get; set; }
    public List<StremioCatalog> AddonCatalogs { get; set; } = new();
}

public class StremioCatalog
{
    // we dont cast to enum cause types is not a static set
    public string Type { get; set; } = "";
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public List<StremioExtra> Extra { get; set; } = new();

    public bool IsSearchCapable()
    {
        return Extra.Any(e => string.Equals(e.Name, "search", StringComparison.OrdinalIgnoreCase));
    }

    // should not have required extras
    public bool IsImportable()
    {
        return !Extra.Any(e => e.IsRequired == true);
    }
}

public class StremioExtra
{
    public string Name { get; set; } = "";
    public bool IsRequired { get; set; }
    public List<string> Options { get; set; } = new();
}

public class StremioResource
{
    public string Name { get; set; } = "";
    public List<string> Types { get; set; } = new();
    public List<string> IdPrefixes { get; set; } = new();
}

public class StremioCatalogResponse
{
    public List<StremioMeta>? Metas { get; set; }
}

public struct StremioSubtitle
{
    public string Id { get; set; }
    public string Url { get; set; }
    public string? Lang { get; set; }
    public int? SubId { get; set; }
    public bool? AiTranslated { get; set; }
    public bool? FromTrusted { get; set; }
    public int? UploaderId { get; set; }

    [JsonPropertyName("lang_code")]
    public string? LangCode { get; set; }
    public string? Title { get; set; }
    public string? Moviehash { get; set; }

    /// <summary>
    /// The release name to show and rank by. OpenSubtitles V3+ sends it as Title; SubSource and SubDL
    /// only put it in Id, as "name_<n>" (OpenSubtitles ids look like "v3+|<n>|name.lang").
    /// </summary>
    [JsonIgnore]
    public readonly string DisplayName
    {
        get
        {
            if (!string.IsNullOrWhiteSpace(Title))
                return Title;
            var name = Id ?? "";
            if (name.StartsWith("v3+|", StringComparison.Ordinal))
            {
                var bar = name.IndexOf('|', 4);
                if (bar >= 0)
                    name = name[(bar + 1)..];
            }
            var us = name.LastIndexOf('_');
            if (us > 0 && us < name.Length - 1 && name.Skip(us + 1).All(char.IsAsciiDigit))
                name = name[..us];
            return name;
        }
    }

    private static readonly Dictionary<string, string> OpenSubtitlesVariants = new(
        StringComparer.OrdinalIgnoreCase
    )
    {
        ["pob"] = "pt-br",
        ["spl"] = "es-419",
        ["zht"] = "zh-tw",
        ["zhe"] = "ze",
    };

    public string? TwoLetterISOLanguageName(ILocalizationManager localization)
    {
        // AIOStreams sends lang as the ISO 639-2/B code ("ger") and lang_code as the two-letter one ("de").
        if (LangCode is { Length: 2 })
        {
            return LangCode.ToLowerInvariant();
        }

        var lng = Lang ?? LangCode;
        if (string.IsNullOrWhiteSpace(lng))
        {
            return null;
        }

        // OpenSubtitles' own codes for variants, which are in no ISO list. The values are the
        // ones Jellyfin lists for them (iso6392.txt).
        if (OpenSubtitlesVariants.TryGetValue(lng, out var variant))
        {
            return variant;
        }

        // CultureInfo only knows the T codes (deu), Jellyfin's list the B codes (ger) as well.
        return lng.Length == 3
            ? localization.FindLanguageInfo(lng)?.TwoLetterISOLanguageName?.ToLowerInvariant()
            : lng.ToLowerInvariant();
    }
}

public struct StremioSubtitleResponse
{
    public List<StremioSubtitle> Subtitles { get; set; }
}

public class StremioMetaResponse
{
    public StremioMeta Meta { get; set; } = null!;
}

public class StremioMeta
{
    public required string Id { get; set; }

    [JsonConverter(typeof(JsonStringEnumConverter))]
    public StremioMediaType Type { get; set; } = StremioMediaType.Unknown;
    public string? Name { get; set; }
    public string? Title { get; set; }
    public string? Poster { get; set; }
    public List<string>? Genres { get; set; }

    // sometimes string, sometimes number... disable for now
    // public string? ImdbRating { get; set; }
    [JsonConverter(typeof(NullableStringLenientConverter))]
    public string? ReleaseInfo { get; set; }
    public string? Description { get; set; }
    public string? Overview { get; set; }
    public List<StremioTrailer>? Trailers { get; set; }
    public List<StremioLink>? Links { get; set; }
    public string? Background { get; set; }
    public string? Logo { get; set; }
    public List<StremioMeta>? Videos { get; set; }
    public string? Runtime { get; set; }
    public string? Country { get; set; }

    [JsonConverter(typeof(StringOrArrayConverter))]
    public string? Director { get; set; }

    [JsonConverter(typeof(StringOrArrayConverter))]
    public string? Writer { get; set; }

    // Cinemeta's actors: names only, where AIOMetadata and the TMDB addon fill app_extras.cast.
    [JsonConverter(typeof(StringOrArrayConverter))]
    public string? Cast { get; set; }
    public string? LandscapePoster { get; set; }

    [JsonConverter(typeof(NullableFloatLenientConverter))]
    public float? ImdbRating { get; set; }

    public StremioBehaviorHints? BehaviorHints { get; set; }
    public List<string>? Genre { get; set; }

    [JsonPropertyName("imdb_id")]
    public string? ImdbId { get; set; }

    [JsonPropertyName("_tmdbId")]
    public string? TmdbIdExtra { get; set; }

    [JsonPropertyName("_tvdbId")]
    public string? TvdbIdExtra { get; set; }

    /// <summary>Where AIOMetadata got the title from: "tmdb", "tvdb", ...</summary>
    [JsonPropertyName("_metaProvider")]
    public string? MetaProvider { get; set; }

    /// <summary>The weekdays a running series airs on, from AIOMetadata 3.6 and later.</summary>
    [JsonConverter(typeof(StringOrArrayConverter))]
    public string? AirDays { get; set; }

    /// <summary>
    /// The time of day it airs at ("03:00"), sent along with <see cref="AirDays"/> and left out
    /// when the provider has none.
    /// </summary>
    [JsonConverter(typeof(StringOrArrayConverter))]
    public string? AirTime { get; set; }

    /// <summary>
    /// The TMDB id the title was asked for by, when the addon answered under another id.
    /// </summary>
    [JsonIgnore]
    public string? KnownTmdbId { get; private set; }

    public DateTime? Released { get; set; }

    [JsonConverter(typeof(SafeStringEnumConverter<StremioStatus>))]
    // ReSharper disable once MemberCanBePrivate.Global
    public StremioStatus? Status { get; set; } = StremioStatus.Unknown;

    [JsonConverter(typeof(NullableIntLenientConverter))]
    public int? Year { get; set; }
    public string? Slug { get; set; }
    public List<StremioTrailerStream>? TrailerStreams { get; set; }

    // ReSharper disable once InconsistentNaming
    public StremioAppExtras? App_Extras { get; set; }
    public string? Thumbnail { get; set; }
    public int? Episode { get; set; }
    public int? Season { get; set; }
    public int? Number { get; set; }
    public DateTime? FirstAired { get; set; }
    public Guid? Guid { get; set; }

    public string? TvdbEpisodeId()
    {
        if (!Uri.TryCreate(Thumbnail, UriKind.Absolute, out var uri))
            return null;

        if (!uri.Host.Contains("thetvdb.com", StringComparison.OrdinalIgnoreCase))
            return null;

        var lastSegment = uri.Segments.Last().TrimEnd('/');

        return int.TryParse(lastSegment, out _) ? lastSegment : null;
    }

    public string GetName()
    {
        if (!string.IsNullOrWhiteSpace(Title))
        {
            return Title;
        }
        if (!string.IsNullOrWhiteSpace(Name))
        {
            return Name;
        }
        return "";
    }

    public Dictionary<string, string> GetProviderIds()
    {
        var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        // AIOStreams reports the ids it resolved next to the Stremio one. The Stremio id itself is
        // an imdb id for almost every catalog, so without these the meta carries no TMDB id at all.
        if (!string.IsNullOrWhiteSpace(TmdbIdExtra))
        {
            dict[nameof(MetadataProvider.Tmdb)] = TmdbIdExtra;
        }

        // The id the library item gets, so what is looked up for it goes by the same one.
        if (KnownTmdbId is not null)
        {
            dict[nameof(MetadataProvider.Tmdb)] = KnownTmdbId;
        }

        if (!string.IsNullOrWhiteSpace(TvdbIdExtra))
        {
            dict[nameof(MetadataProvider.Tvdb)] = TvdbIdExtra;
        }

        if (!string.IsNullOrWhiteSpace(Id))
        {
            if (Id.StartsWith("tmdb:", StringComparison.OrdinalIgnoreCase))
            {
                dict[nameof(MetadataProvider.Tmdb)] = Id["tmdb:".Length..];
            }
            else if (Id.StartsWith("tt", StringComparison.OrdinalIgnoreCase))
            {
                dict[nameof(MetadataProvider.Imdb)] = Id;
            }
        }

        if (!string.IsNullOrWhiteSpace(ImdbId))
        {
            dict[nameof(MetadataProvider.Imdb)] = ImdbId;
        }

        return dict;
    }

    public int? GetYear()
    {
        if (Year is not null)
            return Year;

        if (Released is { } dt)
            return dt.Year;

        // "2007-2019", "2020-", or "2015"
        if (!string.IsNullOrWhiteSpace(ReleaseInfo))
        {
            var s = ReleaseInfo.Trim();

            if (
                s.Length >= 4
                && int.TryParse(s.AsSpan(0, 4), out var startYear)
                && startYear is > 1800 and < 2200
            )
                return startYear;

            var dashIndex = s.IndexOf('-');
            if (
                dashIndex > 0
                && int.TryParse(s[..dashIndex], out var year2)
                && year2 is > 1800 and < 2200
            )
                return year2;

            if (int.TryParse(s, out var plainYear) && plainYear is > 1800 and < 2200)
                return plainYear;
        }

        return null;
    }

    public DateTime? GetPremiereDate()
    {
        if (Released is { } dt)
            return dt;

        var year = GetYear();
        if (year is null)
        {
            return null;
        }
        return new DateTime(year.Value, 1, 1);
    }

    /// <summary>
    /// Moves guessed release times of a series and its episodes to the start of the release day.
    /// </summary>
    /// <remarks>
    /// Without an air time AIOMetadata sends 20:00 in the country of origin (noon UTC for a country
    /// it does not know). The unreleased filter hid an episode out since the morning until then.
    /// A real 20:00 looks the same, so a time is moved only when the meta says it is a guess
    /// (<see cref="HasGuessedReleaseTimes"/>). Only for a meta as the addon sent it: a second call
    /// would take the start of the day for a guess.
    /// </remarks>
    public void ReleaseFromStartOfDay()
    {
        if (Type != StremioMediaType.Series || !HasGuessedReleaseTimes())
            return;

        Released = StartOfReleaseDay(Released);
        foreach (var video in Videos ?? [])
            video.Released = StartOfReleaseDay(video.Released);
    }

    /// <summary>
    /// Whether AIOMetadata had no air time for the series: TMDB never has one, TVDB has none when
    /// the meta names the air days without a time. Without the days it says nothing (an older
    /// AIOMetadata, an ended series), so the times count as real. TVmaze is left out: its episodes
    /// carry times of their own, whatever the series says.
    /// </summary>
    private bool HasGuessedReleaseTimes() =>
        MetaProvider?.ToLowerInvariant() switch
        {
            "tmdb" => true,
            "tvdb" => !string.IsNullOrWhiteSpace(AirDays) && string.IsNullOrWhiteSpace(AirTime),
            _ => false,
        };

    /// <summary>
    /// Midnight in the country of origin, 20 hours before the guess, but not before the release
    /// date begins in UTC: Jellyfin shows an episode's date in UTC, and midnight in Seoul would
    /// show the day before.
    /// </summary>
    private static DateTime? StartOfReleaseDay(DateTime? guess)
    {
        if (guess?.ToUniversalTime() is not { } time)
            return null;

        // 20:00 is between 07:00 UTC (New Zealand) and 06:00 UTC the day after (Hawaii).
        var date = time.AddHours(-7).Date;
        var midnight = time.AddHours(-20);
        return midnight > date ? midnight : date;
    }

    /// <summary>
    /// Returns the earliest digital (TMDB type 4) release date across all countries, or null if unavailable.
    /// </summary>
    public DateTime? GetDigitalReleaseDate()
    {
        var results = App_Extras?.ReleaseDates?.Results;
        if (results is null)
            return null;

        DateTime? earliest = null;
        foreach (var country in results)
        {
            if (country.ReleaseDates is null)
                continue;
            foreach (var rd in country.ReleaseDates)
            {
                if (rd.Type == 4 && rd.ReleaseDate.HasValue)
                {
                    if (earliest is null || rd.ReleaseDate.Value < earliest.Value)
                        earliest = rd.ReleaseDate.Value;
                }
            }
        }
        return earliest;
    }

    /// <summary>
    /// How old a premiere has to be before a watch provider counts as a release. A film still in
    /// cinemas can list one: a pre-order to buy, or a single regional service.
    /// </summary>
    public const int WatchProviderMinAgeDays = 60;

    /// <summary>
    /// The date a movie counts as released from, the value its EndDate carries for the unreleased
    /// filter, or null while it is not released. TMDB's digital release date decides when there is
    /// one. Without it, TMDB often still lists where the film streams (regional films mostly have
    /// no digital date), and failing that the film is taken as released once
    /// <paramref name="premiere"/> is a year old.
    /// </summary>
    public DateTime? GetMovieReleaseDate(DateTime? premiere)
    {
        if (GetDigitalReleaseDate() is { } digital)
            return digital;
        if (premiere is not { } date)
            return null;

        var now = DateTime.UtcNow;
        if (App_Extras?.HasWatchProviders == true && date < now.AddDays(-WatchProviderMinAgeDays))
            return date;

        return date < now.AddYears(-1) ? date : null;
    }

    /// <summary>
    /// Whether the movie's release is still open to TMDB data the addon does not send: no digital
    /// release date, and a premiere within the last year. Only for such a movie is TMDB asked.
    /// </summary>
    public bool NeedsReleaseLookup()
    {
        if (Type != StremioMediaType.Movie || App_Extras?.ReleaseDates is not null)
            return false;
        var now = DateTime.UtcNow;
        return GetPremiereDate() is { } premiere && premiere <= now && premiere >= now.AddYears(-1);
    }

    /// <summary>
    /// A copy to hand out of a meta that a cache keeps: what reads and fills in a meta replaces
    /// its properties and those of its <see cref="App_Extras"/>, so those two levels are copied.
    /// </summary>
    public StremioMeta Copy()
    {
        var copy = (StremioMeta)MemberwiseClone();
        copy.App_Extras = App_Extras?.Copy();
        return copy;
    }

    /// <summary>The TMDB id this meta's own id is, or null when that is another kind of id.</summary>
    public string? TmdbIdOfId() =>
        Id.StartsWith("tmdb:", StringComparison.OrdinalIgnoreCase) && Id.Length > "tmdb:".Length
            ? Id["tmdb:".Length..]
            : null;

    /// <summary>
    /// This meta with the TMDB id it was asked for by, when its own id is not one. An addon
    /// answers a <c>tmdb:</c> title under its IMDb id, and TMDB does not know the IMDb id of every
    /// title it has: the TMDB id was gone for good then. Not the addon's <c>_tmdbId</c>, which has
    /// been wrong. A copy, since the cache's meta also answers items identified as something else.
    /// </summary>
    public StremioMeta WithTmdbId(string? tmdbId, StremioMediaType type)
    {
        if (string.IsNullOrWhiteSpace(tmdbId) || type != Type || TmdbIdOfId() is not null)
            return this;

        var copy = Copy();
        copy.KnownTmdbId = tmdbId;
        return copy;
    }

    public bool IsValid()
    {
        return !Id.Contains("error");
    }

    public bool IsReleased(int bufferDays = 0)
    {
        var now = DateTime.UtcNow;

        if (Type == StremioMediaType.Movie)
        {
            var digital = GetDigitalReleaseDate();
            if (digital.HasValue)
                return digital.Value.ToUniversalTime().AddDays(bufferDays) <= now;

            // No digital release date: the rule GelatoManager.IntoBaseItem writes into EndDate for
            // the library listing filter. Falling through to the generic premiere check below made
            // the addon search offer films that the library view hides.
            return GetMovieReleaseDate(GetPremiereDate()) is not null;
        }

        if (Released.HasValue)
        {
            // A date with an offset is read as the server's local time.
            return Released.Value.ToUniversalTime().AddDays(bufferDays) <= now;
        }

        // Check FirstAired for TV episodes
        if (FirstAired.HasValue)
        {
            return FirstAired.Value.ToUniversalTime().AddDays(bufferDays) <= now;
        }

        if (Status is not null)
        {
            if (Status == StremioStatus.Upcoming)
                return false;
            if (Status == StremioStatus.Ended || Status == StremioStatus.Continuing)
                return true;
        }

        // Fall back to year-based check
        var year = GetYear();
        if (year.HasValue)
        {
            var estimatedRelease = new DateTime(year.Value, 1, 1).AddDays(bufferDays);
            return estimatedRelease <= now;
        }

        // If we have no release information, assume it's not released
        return false;
    }

    public StremioStatus? GetStatus()
    {
        // Explicit status field takes priority
        if (Status is not null and not StremioStatus.Unknown)
            return Status;

        // releaseInfo: "1994-" → continuing, "1994-2004" → ended, "2026" → unreleased
        if (!string.IsNullOrWhiteSpace(ReleaseInfo))
        {
            var trimmed = ReleaseInfo.Trim();
            if (trimmed.EndsWith('-'))
                return StremioStatus.Continuing;
            if (trimmed.Contains('-'))
                return StremioStatus.Ended;
            // Single year — fall through to episode check below
        }

        // Check S1E1: if it exists and hasn't been released yet → Upcoming
        var s1e1 = Videos?.FirstOrDefault(v => v.Season == 1 && v.Episode == 1);
        if (s1e1 is not null)
        {
            if (s1e1.Released.HasValue && s1e1.Released.Value > DateTime.UtcNow)
                return StremioStatus.Upcoming;
            if (s1e1.Released.HasValue)
                return StremioStatus.Continuing;
        }

        // Single year in releaseInfo with no other signals → Upcoming
        if (!string.IsNullOrWhiteSpace(ReleaseInfo) && !ReleaseInfo.Contains('-'))
            return StremioStatus.Upcoming;

        return null;
    }
}

public class StremioTrailer
{
    public string? Source { get; set; }
    public string? Type { get; set; }
}

public class StremioLink
{
    public string? Name { get; set; }
    public string? Category { get; set; }
    public string? Url { get; set; }
}

public class StremioVideo
{
    public string Id { get; set; } = "";
    public string? Name { get; set; }
    public DateTime? Released { get; set; }
    public string? Thumbnail { get; set; }
    public int? Episode { get; set; }
    public int? Season { get; set; }
    public string? Overview { get; set; }
    public int? Number { get; set; }
    public string? Description { get; set; }
    public string? Rating { get; set; }
    public DateTime? FirstAired { get; set; }
}

public class StremioTrailerStream
{
    public string? Title { get; set; }
    public string? YtId { get; set; }
}

public class StremioAppExtras
{
    internal StremioAppExtras Copy() => (StremioAppExtras)MemberwiseClone();

    public List<StremioCast>? Cast { get; set; }
    public List<StremioCast>? Directors { get; set; }
    public List<StremioCast>? Writers { get; set; }
    public string? Certification { get; set; }

    [JsonConverter(typeof(SeasonPostersConverter))]
    public StremioSeasonPosters? SeasonPosters { get; set; }

    /// <summary>
    /// The keyed map AIOMetadata sent next to the legacy list before 3.0 moved it into
    /// <see cref="SeasonPosters"/>.
    /// </summary>
    [JsonConverter(typeof(SeasonPostersConverter))]
    public StremioSeasonPosters? SeasonPosterByNumber { get; set; }

    [JsonPropertyName("releaseDates")]
    public TmdbReleaseDatesContainer? ReleaseDates { get; set; }

    /// <summary>A series' TMDB content ratings (<see cref="GelatoStremioProvider.EnrichContentRatingsAsync"/>).</summary>
    [JsonIgnore]
    public List<TmdbContentRating>? ContentRatings { get; set; }

    /// <summary>
    /// Whether TMDB lists a service the movie streams, rents or sells on, in any country. Set
    /// together with <see cref="ReleaseDates"/> when those come from TMDB.
    /// </summary>
    [JsonIgnore]
    public bool HasWatchProviders { get; set; }

    /// <summary>The poster for a season, preferring a map keyed by season number over the list.</summary>
    public string? GetSeasonPoster(int seasonNumber, IEnumerable<StremioMeta>? videos) =>
        SeasonPosterByNumber?.ByNumber is not null
            ? SeasonPosterByNumber.Get(seasonNumber, videos)
            : SeasonPosters?.Get(seasonNumber, videos);
}

/// <summary>
/// Season posters as the addon sends them. AIOMetadata 3.0 keys them by season number
/// (<c>{"0": url, "1": url}</c>); older versions send a bare list in the order of the provider's
/// seasons, specials first when the show has them, without saying which season is which.
/// Only AIOMetadata sends season posters; with other meta addons this is absent.
/// </summary>
public class StremioSeasonPosters
{
    public Dictionary<int, string>? ByNumber { get; set; }
    public List<string?>? Ordered { get; set; }

    /// <summary>
    /// The poster for a season, or null. For the legacy list the position is mapped onto the
    /// seasons the meta's videos carry; when those do not line up with the list, index 0 is
    /// taken as specials only if the videos have a season 0.
    /// </summary>
    public string? Get(int seasonNumber, IEnumerable<StremioMeta>? videos)
    {
        if (ByNumber is not null)
            return ByNumber.TryGetValue(seasonNumber, out var keyed) ? keyed : null;

        if (Ordered is not { Count: > 0 } list)
            return null;

        var seasons = (videos ?? [])
            .Where(v => v.Season.HasValue)
            .Select(v => v.Season!.Value)
            .Distinct()
            .Order()
            .ToList();

        int index;
        if (seasons.Count == list.Count)
            index = seasons.IndexOf(seasonNumber);
        else
            index = seasons.Contains(0) ? seasonNumber : seasonNumber - 1;

        var poster = index >= 0 && index < list.Count ? list[index] : null;
        return string.IsNullOrWhiteSpace(poster) ? null : poster;
    }
}

/// <summary>
/// Reads <c>seasonPosters</c> as either the keyed object of AIOMetadata 3.0 or the legacy list.
/// Anything else, or a key that is not a season number, is skipped.
/// </summary>
public sealed class SeasonPostersConverter : JsonConverter<StremioSeasonPosters?>
{
    public override StremioSeasonPosters? Read(
        ref Utf8JsonReader r,
        Type t,
        JsonSerializerOptions o
    )
    {
        switch (r.TokenType)
        {
            case JsonTokenType.StartObject:
                var byNumber = new Dictionary<int, string>();
                while (r.Read() && r.TokenType != JsonTokenType.EndObject)
                {
                    var key = r.GetString();
                    r.Read();
                    if (
                        r.TokenType == JsonTokenType.String
                        && int.TryParse(
                            key,
                            NumberStyles.Integer,
                            CultureInfo.InvariantCulture,
                            out var n
                        )
                        && r.GetString() is { } url
                        && !string.IsNullOrWhiteSpace(url)
                    )
                        byNumber[n] = url;
                    else
                        r.Skip();
                }
                return new StremioSeasonPosters { ByNumber = byNumber };
            case JsonTokenType.StartArray:
                var ordered = new List<string?>();
                while (r.Read() && r.TokenType != JsonTokenType.EndArray)
                {
                    ordered.Add(r.TokenType == JsonTokenType.String ? r.GetString() : null);
                    r.Skip();
                }
                return new StremioSeasonPosters { Ordered = ordered };
            default:
                r.Skip();
                return null;
        }
    }

    public override void Write(Utf8JsonWriter w, StremioSeasonPosters? v, JsonSerializerOptions o)
    {
        if (v?.ByNumber is { } byNumber)
        {
            w.WriteStartObject();
            foreach (var (n, url) in byNumber)
                w.WriteString(n.ToString(CultureInfo.InvariantCulture), url);
            w.WriteEndObject();
        }
        else if (v?.Ordered is { } ordered)
            JsonSerializer.Serialize(w, ordered, o);
        else
            w.WriteNullValue();
    }
}

public class TmdbPersonCredits
{
    public List<TmdbPersonCredit> Cast { get; set; } = [];
    public List<TmdbPersonCredit> Crew { get; set; } = [];
}

/// <summary>A movie or series as TMDB lists it: in a person's credits or a title's recommendations.</summary>
public class TmdbTitle
{
    public int Id { get; set; }

    [JsonPropertyName("media_type")]
    public string? MediaType { get; set; }

    public string? Title { get; set; }
    public string? Name { get; set; }
    public string? Overview { get; set; }

    [JsonPropertyName("poster_path")]
    public string? PosterPath { get; set; }

    [JsonPropertyName("backdrop_path")]
    public string? BackdropPath { get; set; }

    [JsonPropertyName("release_date")]
    public string? ReleaseDate { get; set; }

    [JsonPropertyName("first_air_date")]
    public string? FirstAirDate { get; set; }

    public double Popularity { get; set; }

    [JsonPropertyName("vote_average")]
    public float VoteAverage { get; set; }

    [JsonPropertyName("vote_count")]
    public int VoteCount { get; set; }

    [JsonPropertyName("genre_ids")]
    public List<int>? GenreIds { get; set; }

    public bool Adult { get; set; }
}

public class TmdbPersonCredit : TmdbTitle
{
    public string? Character { get; set; }
    public string? Job { get; set; }
    public string? Department { get; set; }
}

public class TmdbMovieReleaseDates
{
    public int? Id { get; set; }

    [JsonPropertyName("release_dates")]
    public TmdbReleaseDatesContainer? ReleaseDates { get; set; }

    [JsonPropertyName("watch/providers")]
    public TmdbWatchProvidersContainer? WatchProviders { get; set; }
}

public class TmdbWatchProvidersContainer
{
    /// <summary>
    /// Per country: a "link" string and one provider list per kind (flatrate, rent, buy, free,
    /// ads).
    /// </summary>
    public Dictionary<string, Dictionary<string, JsonElement>>? Results { get; set; }

    public bool Any() =>
        Results?.Values.Any(country =>
            country.Values.Any(v => v.ValueKind == JsonValueKind.Array && v.GetArrayLength() > 0)
        ) ?? false;
}

public class TmdbReleaseDatesContainer
{
    public List<TmdbReleaseDateCountry>? Results { get; set; }
}

public class TmdbResults<T>
{
    public List<T>? Results { get; set; }
}

public class TmdbContentRating
{
    [JsonPropertyName("iso_3166_1")]
    public string? Iso31661 { get; set; }

    public string? Rating { get; set; }
}

public class TmdbReleaseDateCountry
{
    [JsonPropertyName("iso_3166_1")]
    public string? Iso31661 { get; set; }

    [JsonPropertyName("release_dates")]
    public List<TmdbReleaseDateItem>? ReleaseDates { get; set; }
}

public class TmdbReleaseDateItem
{
    [JsonPropertyName("release_date")]
    public DateTime? ReleaseDate { get; set; }

    /// <summary>TMDB release type: 1=Premiere, 2=LimitedTheatrical, 3=Theatrical, 4=Digital, 5=Physical, 6=TV</summary>
    public int Type { get; set; }

    public string? Certification { get; set; }
}

public class StremioCast
{
    public string? Name { get; set; }
    public string? Character { get; set; }
    public string? Photo { get; set; }
}

public class StremioStreamsResponse
{
    public List<StremioStream> Streams { get; set; } = new();

}

public class StremioStream
{
    public string Url { get; set; } = "";
    public string? Title { get; set; }
    public string? Name { get; set; }
    public string? Description { get; set; }
    public string? Quality { get; set; }
    public string? Subtitle { get; set; }
    public string? Audio { get; set; }
    public string? InfoHash { get; set; }
    public int? FileIdx { get; set; }
    public List<string>? Sources { get; set; }
    public StremioBehaviorHints? BehaviorHints { get; set; }

    /// <summary>
    /// AIOStreams' details of the stream (torrent, size, file name, …). Not part of the Stremio
    /// protocol and only sent to clients AIOStreams chooses, so read loosely: a different shape
    /// from another addon must not fail the whole response.
    /// </summary>
    public JsonElement? StreamData { get; set; }

    /// <summary>
    /// Whether <see cref="Url"/> was built by <see cref="UseStreamingServer"/>.
    /// </summary>
    [JsonIgnore]
    public bool OnStreamingServer { get; private set; }

    /// <summary>
    /// Gives a torrent stream, an info hash without a link, the link a Stremio streaming server
    /// serves its file at: <c>/{infoHash}/{fileIdx}</c>, where -1 lets the server pick the
    /// largest video file, with the stream's sources as <c>tr</c> parameters, prefixes included,
    /// as Stremio's own client sends them.
    /// </summary>
    public void UseStreamingServer(string? streamingServerUrl)
    {
        if (
            !string.IsNullOrWhiteSpace(Url)
            || !IsInfoHash(InfoHash)
            || StreamLinks.AsHttpUri(streamingServerUrl) is null
        )
        {
            return;
        }

        var query = string.Join(
            '&',
            (Sources ?? []).Select(s => "tr=" + Uri.EscapeDataString(s))
        );

        Url =
            $"{streamingServerUrl!.TrimEnd('/')}/{InfoHash!.ToLowerInvariant()}/{StreamingServerFileIdx}"
            + (query.Length > 0 ? "?" + query : "");
        OnStreamingServer = true;
    }

    private int StreamingServerFileIdx => FileIdx ?? -1;

    /// <summary>
    /// Whether the stream's debrid service has the file (AIOStreams'
    /// <c>streamData.service.cached</c>); null when the stream does not say. A stream that is
    /// not cached answers with the service's short "not cached" clip.
    /// </summary>
    public bool? IsCached() =>
        StreamData is { ValueKind: JsonValueKind.Object } data
        && data.TryGetProperty("service", out var service)
        && service.ValueKind == JsonValueKind.Object
        && service.TryGetProperty("cached", out var cached)
        && cached.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? cached.GetBoolean()
            : null;

    /// <summary>
    /// Whether the entry is a button rather than a stream of the title, such as "Refresh Library"
    /// (AIOStreams' <c>streamData.type</c>). Its link is as valid as a stream's.
    /// </summary>
    public bool IsInfo() =>
        StreamData is { ValueKind: JsonValueKind.Object } data
        && data.TryGetProperty("type", out var type)
        && type.ValueKind == JsonValueKind.String
        && type.ValueEquals("info");

    /// <summary>
    /// What identifies the stream's file for RemuxDB. The torrent comes from AIOStreams'
    /// stream data, or from a URL that carries its info hash as a path segment (Torrentio and
    /// similar debrid resolve URLs).
    /// </summary>
    public RemuxDb.StreamIdentity GetIdentity()
    {
        var data = StreamData is { ValueKind: JsonValueKind.Object } d ? d : (JsonElement?)null;
        var torrent =
            data is { } sd
            && sd.TryGetProperty("torrent", out var t)
            && t.ValueKind == JsonValueKind.Object
                ? t
                : (JsonElement?)null;

        var infoHash = torrent is { } tor ? GetString(tor, "infoHash") : null;
        infoHash = IsInfoHash(infoHash) ? infoHash : InfoHashFromUrl(Url);

        int? fileIdx =
            torrent is { } tor2 && GetLong(tor2, "fileIdx") is { } idx && idx is >= 0 and <= int.MaxValue
                ? (int)idx
                : null;

        var size = data is { } sd2 ? GetLong(sd2, "size") : null;
        size = size is > 0 ? size : BehaviorHints?.VideoSize;

        var filename = BehaviorHints?.Filename;
        if (string.IsNullOrWhiteSpace(filename) && data is { } sd3)
            filename = GetString(sd3, "filename");

        return new RemuxDb.StreamIdentity(
            infoHash?.ToLowerInvariant(),
            fileIdx,
            size is > 0 ? size : null,
            string.IsNullOrWhiteSpace(filename) ? null : filename
        );

        static string? GetString(JsonElement obj, string name) =>
            obj.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
                ? v.GetString()
                : null;

        static long? GetLong(JsonElement obj, string name) =>
            obj.TryGetProperty(name, out var v)
                ? v.ValueKind switch
                {
                    JsonValueKind.Number when v.TryGetInt64(out var n) => n,
                    JsonValueKind.String
                        when long.TryParse(
                            v.GetString(),
                            NumberStyles.None,
                            CultureInfo.InvariantCulture,
                            out var n
                        ) => n,
                    _ => null,
                }
                : null;
    }

    private static bool IsInfoHash(string? value) =>
        value is { Length: 40 } && value.All(char.IsAsciiHexDigit);

    private static string? InfoHashFromUrl(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri)
            ? uri.AbsolutePath.Split('/').FirstOrDefault(IsInfoHash)
            : null;

    public string GetName()
    {
        if (!string.IsNullOrWhiteSpace(Title))
        {
            return Title;
        }
        return !string.IsNullOrWhiteSpace(Name) ? Name : "";
    }

    public Guid GetGuid()
    {
        string key;

        // A streaming server link changes with the server's address and the trackers listed;
        // the file it plays does not.
        if (OnStreamingServer)
        {
            key = $"{InfoHash!.ToLowerInvariant()}/{StreamingServerFileIdx}";
        }
        // Prefer URL identity when a direct URL exists, even if InfoHash is present.
        // Some providers attach the same InfoHash to multiple hosters (e.g. Dropload/SuperVideo).
        else if (!string.IsNullOrEmpty(Url))
        {
            key = Url;
        }
        else if (!string.IsNullOrEmpty(InfoHash))
        {
            key = InfoHash;
        }
        else if (
            !string.IsNullOrEmpty(BehaviorHints?.BingeGroup)
            && !string.IsNullOrEmpty(BehaviorHints?.Filename)
        )
        {
            key = $"{BehaviorHints?.BingeGroup}{BehaviorHints?.Filename}";
        }
        else
        {
            throw new Exception("Cannot build guid for stream");
        }

        var bytes = System.Text.Encoding.UTF8.GetBytes(key);
        var hash = System.Security.Cryptography.MD5.HashData(bytes);
        return new Guid(hash);
    }

    public bool IsValid()
    {
        if (string.IsNullOrWhiteSpace(Url))
            return false;

        if (!Uri.TryCreate(Url, UriKind.Absolute, out var uri))
            return false;

        return !(uri.PathAndQuery == "/" || string.IsNullOrEmpty(uri.PathAndQuery));
    }

    public bool IsTorrent()
    {
        return !string.IsNullOrWhiteSpace(InfoHash);
    }
}

public class StremioBehaviorHints
{
    public string? BingeGroup { get; set; }
    public string? VideoHash { get; set; }
    public long? VideoSize { get; set; }
    public string? Filename { get; set; }
    public bool Configurable { get; set; }
    public bool ConfigurationRequired { get; set; }
}

public class StremioOptions
{
    public string BaseUrl { get; set; } = "https://your-stremio-addon";
    public TimeSpan Timeout { get; set; } = TimeSpan.FromSeconds(8);
}

public enum StremioMediaType
{
    Unknown = 0,
    Movie,
    Series,
    Episode, // doesnt exist in stremio. But we wanna know
    Channel,
    Collections,
    Anime,
    Other,
    Tv,
    Events,
}

public enum StremioStatus
{
    Unknown = 0,
    Upcoming,
    Ended,
    Continuing,
}

// ReSharper restore UnusedAutoPropertyAccessor.Global
// ReSharper restore CollectionNeverUpdated.Global
// ReSharper restore ClassNeverInstantiated.Global

#endregion

public class SafeStringEnumConverter<T> : JsonConverter<T>
    where T : struct, Enum
{
    public override T Read(
        ref Utf8JsonReader reader,
        Type typeToConvert,
        JsonSerializerOptions options
    )
    {
        if (reader.TokenType == JsonTokenType.String)
        {
            var s = reader.GetString();
            if (Enum.TryParse<T>(s, true, out var value))
                return value;
            if (Enum.TryParse<T>("Unknown", true, out var fallback))
                return fallback;
        }
        if (reader.TokenType == JsonTokenType.Number)
        {
            if (reader.TryGetInt32(out var i) && Enum.IsDefined(typeof(T), i))
                return (T)Enum.ToObject(typeof(T), i);
        }
        reader.Skip();
        return Enum.TryParse<T>("Unknown", true, out var fb) ? fb : default;
    }

    public override void Write(Utf8JsonWriter writer, T value, JsonSerializerOptions options) =>
        writer.WriteStringValue(value.ToString());
}

public sealed class NullableIntLenientConverter : JsonConverter<int?>
{
    public override int? Read(ref Utf8JsonReader r, Type t, JsonSerializerOptions o)
    {
        switch (r.TokenType)
        {
            case JsonTokenType.Number:
                return r.TryGetInt32(out var i) ? i : null;
            case JsonTokenType.String:
                var s = r.GetString();
                if (string.IsNullOrWhiteSpace(s))
                    return null;

                return int.TryParse(
                    s,
                    NumberStyles.Integer,
                    CultureInfo.InvariantCulture,
                    out var v
                )
                    ? v
                    : null;
            case JsonTokenType.Null:
            default:
                return null;
        }
    }

    public override void Write(Utf8JsonWriter w, int? v, JsonSerializerOptions o)
    {
        if (v.HasValue)
            w.WriteNumberValue(v.Value);
        else
            w.WriteNullValue();
    }
}

public sealed class NullableStringLenientConverter : JsonConverter<string?>
{
    public override string? Read(ref Utf8JsonReader r, Type t, JsonSerializerOptions o)
    {
        return r.TokenType switch
        {
            JsonTokenType.String => r.GetString(),
            JsonTokenType.Number => r.TryGetInt64(out var i)
                ? i.ToString(CultureInfo.InvariantCulture)
                : r.GetDouble().ToString(CultureInfo.InvariantCulture),
            _ => null,
        };
    }

    public override void Write(Utf8JsonWriter w, string? v, JsonSerializerOptions o)
    {
        if (v is not null)
            w.WriteStringValue(v);
        else
            w.WriteNullValue();
    }
}

public sealed class NullableFloatLenientConverter : JsonConverter<float?>
{
    public override float? Read(ref Utf8JsonReader r, Type t, JsonSerializerOptions o)
    {
        switch (r.TokenType)
        {
            case JsonTokenType.Number:
                return r.TryGetSingle(out var f) ? f : null;
            case JsonTokenType.String:
                var s = r.GetString();
                return float.TryParse(
                    s,
                    NumberStyles.Float,
                    CultureInfo.InvariantCulture,
                    out var v
                )
                    ? v
                    : null;
            case JsonTokenType.Null:
            default:
                return null;
        }
    }

    public override void Write(Utf8JsonWriter w, float? v, JsonSerializerOptions o)
    {
        if (v.HasValue)
            w.WriteNumberValue(v.Value);
        else
            w.WriteNullValue();
    }
}

/// <summary>
/// Handles fields that can be either a JSON string or an array of strings.
/// Arrays are joined with ", ". Numbers are coerced to string. Null/other → null.
/// </summary>
public sealed class StringOrArrayConverter : JsonConverter<string?>
{
    public override string? Read(ref Utf8JsonReader r, Type t, JsonSerializerOptions o)
    {
        switch (r.TokenType)
        {
            case JsonTokenType.String:
                return r.GetString();
            case JsonTokenType.Number:
                return r.TryGetInt64(out var i)
                    ? i.ToString(CultureInfo.InvariantCulture)
                    : r.GetDouble().ToString(CultureInfo.InvariantCulture);
            case JsonTokenType.StartArray:
                var parts = new List<string>();
                while (r.Read() && r.TokenType != JsonTokenType.EndArray)
                {
                    if (r.TokenType == JsonTokenType.String)
                    {
                        var s = r.GetString();
                        if (!string.IsNullOrWhiteSpace(s))
                            parts.Add(s);
                    }
                }
                return parts.Count > 0 ? string.Join(", ", parts) : null;
            default:
                return null;
        }
    }

    public override void Write(Utf8JsonWriter w, string? v, JsonSerializerOptions o)
    {
        if (v is not null)
            w.WriteStringValue(v);
        else
            w.WriteNullValue();
    }
}
