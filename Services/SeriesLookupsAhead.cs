using System.Collections.Concurrent;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Providers;
using Microsoft.Extensions.Logging;

namespace Gelato.Services;

/// <summary>
/// Asks Jellyfin's TMDB and OMDb providers for a series opened from search next to the addon's
/// meta, and hands their answers to the refresh that puts the series into the library.
/// </summary>
/// <remarks>
/// That refresh has to end before the series is answered, since the first page shows what only
/// these providers know (studios, tags, trailers, the TMDB id). It asked them one after the other
/// and after the meta. Handed over is only an answer the refresh would have got itself: the same
/// provider, asked with the same id, language and country, and about the title of that id
/// (<see cref="IsForTheSameTitle"/>). The refresh that finds it under way waits for the rest of it,
/// and gets its failure too instead of asking the failing service again. Everything else runs in
/// the refresh as before: other providers, and a lookup whose id only the meta brings.
/// </remarks>
public sealed class SeriesLookupsAhead(
    Lazy<IProviderManager> providerManager,
    Lazy<ILibraryManager> libraryManager,
    ILogger<SeriesLookupsAhead> log
)
{
    private const string Tmdb = "TheMovieDb";
    private const string Omdb = "The Open Movie Database";

    private sealed class Lookup(SeriesInfo asked, Task<MetadataResult<Series>> answer)
    {
        private int _taken;

        public SeriesInfo Asked => asked;

        public Task<MetadataResult<Series>> Answer => answer;

        // A refresh merges the answer into the item, so no two get the same one.
        public bool Take() => Interlocked.Exchange(ref _taken, 1) == 0;
    }

    private readonly ConcurrentDictionary<string, Lookup> _lookups = new(StringComparer.Ordinal);

    /// <summary>
    /// Starts the lookups of <paramref name="result"/>, the item a search result would become in
    /// <paramref name="root"/>. They are kept until the returned lease is disposed of and they have
    /// ended; one that is there already is not started again, as when two devices open the title.
    /// </summary>
    public IDisposable? Start(Series result, Folder root)
    {
        List<KeyValuePair<string, Lookup>> started = [];
        try
        {
            // The library decides which providers run and the language they are asked in.
            result.ParentId = root.Id;
            var providers = providerManager.Value.GetMetadataProviders<Series>(
                result,
                libraryManager.Value.GetLibraryOptions(result)
            );
            foreach (var listed in providers)
            {
                var provider = listed is Handover handover ? handover.Inner : listed;
                var info = result.GetLookupInfo();
                if (
                    provider is not IRemoteMetadataProvider<Series, SeriesInfo> remote
                    || KeyOf(remote, info) is not { } key
                )
                    continue;

                lock (_lookups)
                {
                    if (_lookups.ContainsKey(key))
                        continue;

                    var lookup = new Lookup(
                        info,
                        Task.Run(() => remote.GetMetadata(info, CancellationToken.None))
                    );
                    _lookups[key] = lookup;
                    started.Add(new(key, lookup));
                }
            }
        }
        catch (Exception ex)
        {
            // The refresh asks for itself then.
            log.LogWarning(ex, "Could not look up {Name} ahead of its refresh", result.Name);
        }

        return started.Count == 0 ? null : new Lease(this, started);
    }

    /// <summary>
    /// The providers of a series' refresh, with the ones a lookup is kept for handing it over.
    /// </summary>
    public IEnumerable<IMetadataProvider<T>> HandOver<T>(IEnumerable<IMetadataProvider<T>> providers)
        where T : BaseItem =>
        typeof(T) != typeof(Series) || _lookups.IsEmpty
            ? providers
            : providers.Select(p =>
                p is IRemoteMetadataProvider<Series, SeriesInfo> remote && IsAskedAhead(remote)
                    ? (IMetadataProvider<T>)(object)new Handover(this, remote)
                    : p
            );

    /// <summary>
    /// Jellyfin's own two only. Both go by a title's id first, which the search result has already.
    /// </summary>
    private static bool IsAskedAhead(IMetadataProvider provider) =>
        provider.Name is Tmdb or Omdb
        && provider.GetType().Assembly.GetName().Name == "MediaBrowser.Providers";

    /// <summary>
    /// What the provider's answer depends on, or null when it is not asked ahead. TMDB goes by its
    /// own id before the IMDb id, OMDb by the IMDb id. A title with neither, as an anime under a
    /// <c>kitsu:</c> id, is left to the refresh: the meta may bring the id.
    /// </summary>
    private static string? KeyOf(IMetadataProvider provider, SeriesInfo info)
    {
        if (!IsAskedAhead(provider))
            return null;

        var imdb = info.GetProviderId(MetadataProvider.Imdb);
        var tmdb = provider.Name == Tmdb ? info.GetProviderId(MetadataProvider.Tmdb) : null;
        var id = !string.IsNullOrEmpty(tmdb) ? $"tmdb:{tmdb}" : imdb;
        return string.IsNullOrWhiteSpace(id)
            ? null
            : $"{provider.Name}|{id}|{info.MetadataLanguage}|{info.MetadataCountryCode}";
    }

    /// <summary>
    /// Whether the answer to a lookup asked ahead is the one <paramref name="info"/> would get.
    /// </summary>
    /// <remarks>
    /// An IMDb id TMDB does not know sends its provider on to the TVDB id and then to a search by
    /// name and year. Asked ahead it had the search result's, and the meta may have others: the
    /// answer can be another series then, or none. It is right when TMDB names the IMDb id asked
    /// for, or when the refresh would ask with the very same. <c>QueriedById</c> does not tell:
    /// the provider leaves it unset on every series it found. TMDB's own id and OMDb's lookup by
    /// IMDb id have no such second way.
    /// </remarks>
    private static bool IsForTheSameTitle(
        IMetadataProvider provider,
        SeriesInfo asked,
        SeriesInfo info,
        MetadataResult<Series> answer
    )
    {
        if (provider.Name != Tmdb || !string.IsNullOrEmpty(asked.GetProviderId(MetadataProvider.Tmdb)))
            return true;

        return string.Equals(
                answer.Item?.GetProviderId(MetadataProvider.Imdb),
                asked.GetProviderId(MetadataProvider.Imdb),
                StringComparison.OrdinalIgnoreCase
            )
            || (
                asked.Name == info.Name
                && asked.Year == info.Year
                && asked.GetProviderId(MetadataProvider.Tvdb)
                    == info.GetProviderId(MetadataProvider.Tvdb)
            );
    }

    private async Task<MetadataResult<Series>> AskAsync(
        IRemoteMetadataProvider<Series, SeriesInfo> provider,
        SeriesInfo info,
        CancellationToken ct
    )
    {
        if (
            KeyOf(provider, info) is not { } key
            || !_lookups.TryGetValue(key, out var lookup)
            || !lookup.Take()
        )
            return await provider.GetMetadata(info, ct).ConfigureAwait(false);

        log.LogDebug(
            "{Provider} was asked for {Name} ahead, {State}",
            provider.Name,
            info.Name,
            lookup.Answer.IsCompleted ? "answered" : "waiting"
        );
        try
        {
            var answer = await lookup.Answer.WaitAsync(ct).ConfigureAwait(false);
            if (IsForTheSameTitle(provider, lookup.Asked, info, answer))
                return answer;
        }
        catch (OperationCanceledException ex) when (!ct.IsCancellationRequested)
        {
            // A request that timed out. As a cancellation it would end the whole refresh, and the
            // open with it, instead of only this provider's part.
            throw new TimeoutException($"{provider.Name} did not answer in time", ex);
        }

        // Cheap when the answer was right after all: the provider keeps what TMDB said for an hour.
        log.LogDebug(
            "{Provider} may have answered for another title than {Name}, asking again",
            provider.Name,
            info.Name
        );
        return await provider.GetMetadata(info, ct).ConfigureAwait(false);
    }

    private sealed class Lease(
        SeriesLookupsAhead owner,
        List<KeyValuePair<string, Lookup>> started
    ) : IDisposable
    {
        public void Dispose()
        {
            foreach (var entry in started)
            {
                // Kept while it runs: OMDb's provider writes its answer to a file, and a second
                // request for the title would find that file locked.
                _ = entry.Value.Answer.ContinueWith(
                    t =>
                    {
                        // Looked at, so that it does not surface as an unobserved exception.
                        _ = t.Exception;
                        owner._lookups.TryRemove(entry);
                    },
                    CancellationToken.None,
                    TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default
                );
            }
        }
    }

    private sealed class Handover(
        SeriesLookupsAhead owner,
        IRemoteMetadataProvider<Series, SeriesInfo> inner
    ) : IRemoteMetadataProvider<Series, SeriesInfo>
    {
        public IRemoteMetadataProvider<Series, SeriesInfo> Inner => inner;

        public string Name => inner.Name;

        public Task<MetadataResult<Series>> GetMetadata(SeriesInfo info, CancellationToken ct) =>
            owner.AskAsync(inner, info, ct);

        public Task<IEnumerable<RemoteSearchResult>> GetSearchResults(
            SeriesInfo searchInfo,
            CancellationToken ct
        ) => inner.GetSearchResults(searchInfo, ct);

        public Task<HttpResponseMessage> GetImageResponse(string url, CancellationToken ct) =>
            inner.GetImageResponse(url, ct);
    }
}
