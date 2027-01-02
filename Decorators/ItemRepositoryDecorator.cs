#nullable disable
#pragma warning disable CS1591

using Jellyfin.Data.Enums;
using Jellyfin.Database.Implementations.Entities;
using Gelato.Services;
using MediaBrowser.Controller.Dto;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Persistence;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Querying;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace Gelato.Decorators;

public sealed class GelatoItemRepository(
    IItemRepository inner,
    IHttpContextAccessor http,
    ItemWriteCounter writes,
    ItemIdLookup lookup,
    ILogger<GelatoItemRepository> log
) : IItemRepository
{
    private static readonly BaseItemKind[] ListScopeMediaKinds =
    [
        BaseItemKind.Movie,
        BaseItemKind.Series,
        BaseItemKind.Episode,
    ];

    private static readonly BaseItemKind[] PremiereFilterMediaKinds =
    [
        BaseItemKind.Movie,
        BaseItemKind.Series,
        BaseItemKind.Season,
        BaseItemKind.Episode,
    ];

    private readonly IHttpContextAccessor _http =
        http ?? throw new ArgumentNullException(nameof(http));

    /// <remarks>
    /// Every item Jellyfin has not cached comes through here. One with many versions is loaded
    /// with a query per joined table: opening a movie with 800 versions took a gigabyte.
    /// </remarks>
    public BaseItem RetrieveItem(Guid id) =>
        lookup.HasManyLinks(id)
        && inner.GetItemList(LibraryLoads.ByIds([id])).FirstOrDefault() is { } item
            ? item
            : inner.RetrieveItem(id);

    public QueryResult<BaseItem> GetItems(InternalItemsQuery filter)
    {
        filter = ApplyFilters(filter);
        if (ListsSearchMatches(filter))
            return new QueryResult<BaseItem>();
        if (!MayHoldManyVersions(filter))
            return inner.GetItems(filter);

        // As Jellyfin's own GetItems: without a page to cut, the total is the list's length.
        if (
            !filter.EnableTotalRecordCount
            || (!filter.Limit.HasValue && (filter.StartIndex ?? 0) == 0)
        )
        {
            var all = GetIdsThenItems(filter);
            return new QueryResult<BaseItem>(filter.StartIndex, all.Count, all);
        }

        var start = filter.StartIndex ?? 0;
        var limit = filter.Limit;
        // Jellyfin adds these when it prepares a query that has a limit (PrepareFilterQuery).
        if (filter.EnableGroupByMetadataKey)
            limit += 4;

        // Every id, so the total comes with it, and the page is cut here.
        filter.StartIndex = null;
        filter.Limit = null;
        var ids = inner.GetItemIdsList(filter);
        filter.StartIndex = start;
        filter.Limit = limit;

        var page = ids.Skip(start).Take(limit ?? int.MaxValue).ToArray();
        return new QueryResult<BaseItem>(start, ids.Count, LoadSeparately(page, filter));
    }

    public IReadOnlyList<Guid> GetItemIdsList(InternalItemsQuery filter) =>
        inner.GetItemIdsList(ApplyFilters(filter));

    public IReadOnlyList<BaseItem> GetItemList(InternalItemsQuery filter)
    {
        filter = ApplyFilters(filter);
        if (ListsSearchMatches(filter))
            return [];
        return MayHoldManyVersions(filter)
            ? GetIdsThenItems(filter)
            : inner.GetItemList(filter);
    }

    /// <summary>
    /// Whether the query is a search's listing of its matches. It is answered with their ids, in
    /// <see cref="SearchListing"/>, and no items.
    /// </summary>
    private bool ListsSearchMatches(InternalItemsQuery filter)
    {
        var listing = _http.ReadRequest(ctx => SearchListing.Find(ctx, filter.ItemIds), null);
        if (listing is null)
            return false;

        listing.Ids = inner.GetItemIdsList(filter);
        return true;
    }

    private IReadOnlyList<BaseItem> GetIdsThenItems(InternalItemsQuery filter) =>
        // Jellyfin itself reads the ids first for a random order.
        filter.OrderBy.Any(o => o.OrderBy == ItemSortBy.Random)
            ? inner.GetItemList(filter)
            : LoadSeparately([.. inner.GetItemIdsList(filter)], filter);

    /// <summary>
    /// The items with those ids, in that order, with what <paramref name="filter"/> asks to load,
    /// each joined table with a query of its own.
    /// </summary>
    private IReadOnlyList<BaseItem> LoadSeparately(Guid[] ids, InternalItemsQuery filter)
    {
        // No ids would mean no filter: the whole library.
        if (ids.Length == 0)
            return [];

        log.LogDebug("Listing: loading {Count} item(s) by id", ids.Length);
        var query = LibraryLoads.ByIds(ids);
        query.DtoOptions = filter.DtoOptions;
        query.SkipDeserialization = filter.SkipDeserialization;
        query.IncludeExtras = filter.IncludeExtras;
        var items = inner.GetItemList(query).ToDictionary(i => i.Id);
        return [.. ids.Where(items.ContainsKey).Select(id => items[id])];
    }

    private static readonly BaseItemKind[] VersionedKinds =
    [
        BaseItemKind.Movie,
        BaseItemKind.Episode,
        BaseItemKind.Video,
        BaseItemKind.MusicVideo,
    ];

    /// <summary>
    /// Whether the query can return a title with so many versions that Jellyfin's joined query
    /// takes hundreds of megabytes for it (<see cref="LibraryLoads"/>). Then the ids are read
    /// first and the items by id. Every other listing goes to Jellyfin as it is.
    /// </summary>
    private bool MayHoldManyVersions(InternalItemsQuery filter)
    {
        var types = filter.IncludeItemTypes;
        if (types.Length != 0 && !types.Intersect(VersionedKinds).Any())
            return false;

        // Trailers load a table of their own that a query by id does not ask for.
        if (filter.TrailerTypes.Length != 0 || types.Contains(BaseItemKind.Trailer))
            return false;

        var titles = GetManyVersions();
        return titles.Count != 0
            && (filter.ItemIds.Length == 0 || filter.ItemIds.Any(titles.Contains));
    }

    private sealed record ManyVersions(long Version, IReadOnlySet<Guid> Ids);

    private volatile ManyVersions _manyVersions;

    // Kept like the unreleased set, until the next item write. Reading it costs 0.1 ms per
    // thousand links.
    private IReadOnlySet<Guid> GetManyVersions()
    {
        var version = writes.Version;
        var kept = _manyVersions;
        if (kept is not null && kept.Version == version)
            return kept.Ids;

        var read = new ManyVersions(version, lookup.WithManyVersions());
        if (writes.IsCounting)
            _manyVersions = read;
        return read.Ids;
    }

    private InternalItemsQuery ApplyFilters(InternalItemsQuery filter)
    {
        var includeTypes = filter.IncludeItemTypes;
        var includesPerson = includeTypes.Contains(BaseItemKind.Person);
        // Internal Gelato/library lookups should never be reshaped by listing filters.
        // Path-based queries are commonly used to resolve configured root folders.
        if (filter.IsDeadPerson == true || !string.IsNullOrWhiteSpace(filter.Path))
        {
            if (!includesPerson)
            {
                filter.IsDeadPerson = null;
            }
            return filter;
        }

        // Jellyfin loads a folder's children with this exact query and keeps the result in memory
        // for the rest of the server's life (Folder.GetCachedChildren, and the same shape again for
        // a library scan's GetChildrenForValidation). Rewriting it puts the listing filter's result
        // into that cache: a non-recursive listing then stayed short even after the filter was
        // turned off, and a scan would compare the library against a set of children it trimmed.
        if (
            filter.ParentId != Guid.Empty
            && filter.User is null
            && !filter.GroupByPresentationUniqueKey
            && includeTypes.Length == 0
        )
            return filter;

        // Targeted ItemIds lookups are generally internal existence/permission checks.
        // Keep those untouched so the caller gets strict results from the underlying query.
        // The ids must have come from the caller: Jellyfin 12 turns a searchTerm into a list of
        // ItemIds before querying, so treating any populated ItemIds as targeted would let every
        // search return the hidden stream rows alongside the item they belong to.
        var isListingIntent = _http.ReadRequest(
            ctx =>
                (ctx.IsApiListing() || ctx.IsHomeScreenSectionListing())
                && !(
                    (filter.ItemIds.Length > 0 && ctx.HasExplicitItemIds())
                    || ctx.IsSingleItemList()
                ),
            false
        );
        if (!isListingIntent)
            return filter;

        var bufferDays = GelatoPlugin.Instance!.Configuration.FilterUnreleasedBufferDays;
        var hasIncludeTypes = includeTypes.Length != 0;
        var isStreamTagQuery = filter.Tags.Contains(
            GelatoManager.StreamTag,
            StringComparer.OrdinalIgnoreCase
        );

        if (!includesPerson)
            filter.IsDeadPerson = null;

        if (!hasIncludeTypes || includeTypes.Contains(BaseItemKind.BoxSet))
        {
            var thin = GetThinCollections(ReleaseCutoff(bufferDays)).Ids;
            if (thin.Length > 0)
                filter.ExcludeItemIds = [.. filter.ExcludeItemIds, .. thin];
        }

        // Query-shape based media list detection: empty IncludeItemTypes is broad-list scope,
        // otherwise only media kinds we manage are considered for stream-row exclusion.
        var isMediaListQuery =
            !hasIncludeTypes || includeTypes.Intersect(ListScopeMediaKinds).Any();
        if (!isMediaListQuery)
            return filter;

        // Do not override queries that explicitly target stream-tagged rows. Resume queries list
        // the version that was played, and Jellyfin hides linked versions from all other lists.
        if (!isStreamTagQuery && filter.ExcludeTags.Length == 0 && filter.IsResumable != true)
            filter.ExcludeTags = [GelatoManager.StreamTag];

        ExcludePending(filter);

        // The Upcoming list asks for unaired episodes on purpose. HiddenListingFilter still
        // drops the episodes of a series the filter hides.
        if (
            filter.MaxPremiereDate is not null
            || _http.ReadRequest(ctx => ctx.IsUpcomingEpisodes(), false)
        )
            return filter;

        var isPremiereFilteredQuery =
            !hasIncludeTypes || includeTypes.Intersect(PremiereFilterMediaKinds).Any();
        if (isPremiereFilteredQuery)
            ExcludeUnreleased(filter);

        return filter;
    }

    /// <summary>
    /// Leaves the unreleased Gelato items out of a listing while the filter is on.
    /// </summary>
    private void ExcludeUnreleased(InternalItemsQuery filter)
    {
        if (GelatoPlugin.Instance?.Configuration is not { FilterUnreleased: true } config)
            return;

        // Gelato items carry their release in EndDate (digital for movies, premiere for
        // series/episodes; sentinel 9999 = no release date known). Setting MaxEndDate on the query
        // would also drop every row whose EndDate is null, which is every native item, collection,
        // playlist and library folder, so the unreleased Gelato items are excluded by id instead.
        // The buffer keeps an item hidden for that many days after its release, as the setting
        // says ("Items released within these many days will be hidden"), which is also how
        // StremioMeta.IsReleased reads it for the addon search. Adding the days to the cutoff
        // instead of subtracting them listed items that many days *before* their release: a buffer
        // of 120 put a film premiering in 89 days into the library.
        var unreleased = GetUnreleasedGelatoIds(ReleaseCutoff(config.FilterUnreleasedBufferDays));
        if (unreleased.Length > 0)
            filter.ExcludeItemIds = [.. filter.ExcludeItemIds, .. unreleased];
    }

    /// <summary>
    /// Leaves the titles other users opened from search out of a listing
    /// (<see cref="PrivateSearchTitles"/>), unless the listing is a search or lists what is inside
    /// one of them. Internal lookups carry no user and are left alone.
    /// </summary>
    private void ExcludePrivate(InternalItemsQuery filter)
    {
        var hidden = GetPrivateIdsForRequest();
        if (hidden.Count > 0)
            filter.ExcludeItemIds = [.. filter.ExcludeItemIds, .. hidden];
    }

    /// <summary>The private title ids the given user may not see.</summary>
    public IReadOnlySet<Guid> GetPrivateIdsForUser(Guid userId) =>
        !PrivateSearchTitles.IsEnabled() || userId == Guid.Empty
            ? new HashSet<Guid>()
            : GetPrivateFor(userId);

    /// <summary>
    /// The private titles (and their seasons and episodes) the user of the current request may not
    /// see in listings. Empty while the setting is off, for a search, for a request without a
    /// user, and for a request that lists what is inside one of them.
    /// </summary>
    public IReadOnlySet<Guid> GetPrivateIdsForRequest()
    {
        if (!PrivateSearchTitles.IsEnabled())
            return new HashSet<Guid>();

        var userId = _http.ReadRequest(
            ctx => ctx.IsSearchRequest() ? Guid.Empty
                : ctx.TryGetUserId(out var id) ? id
                : Guid.Empty,
            Guid.Empty
        );
        if (userId == Guid.Empty)
            return new HashSet<Guid>();

        var hidden = GetPrivateFor(userId);
        if (hidden.Count == 0 || _http.ReadRequest(ctx => IsInsidePending(ctx, hidden), true))
            return new HashSet<Guid>();
        return hidden;
    }

    private sealed record PrivateIds(
        long Version,
        Guid[] All,
        System.Collections.Concurrent.ConcurrentDictionary<Guid, HashSet<Guid>> ByUser
    );

    private volatile PrivateIds _private;

    // Kept until the next item write, like the pending set.
    private HashSet<Guid> GetPrivateFor(Guid userId)
    {
        var version = writes.Version;
        var kept = _private;
        if (kept is null || kept.Version != version)
        {
            var titles = lookup.WithTag(PrivateSearchTitles.Tag);
            kept = new PrivateIds(version, titles, new());
            if (writes.IsCounting)
                _private = kept;
        }

        if (kept.All.Length == 0)
            return [];

        return kept.ByUser.GetOrAdd(
            userId,
            id =>
            {
                var own = lookup.WithTag(PrivateSearchTitles.OwnerTag(id));
                var others = kept.All.Except(own).ToArray();
                if (others.Length == 0)
                    return [];
                return
                [
                    .. others,
                    .. inner.GetItemIdsList(new InternalItemsQuery { AncestorIds = others }),
                ];
            }
        );
    }

    /// <summary>
    /// Leaves the titles opened from search and not added to the library yet out of a listing,
    /// unless the listing is a search: a search still finds them.
    /// </summary>
    private void ExcludePending(InternalItemsQuery filter)
    {
        ExcludePrivate(filter);

        if (
            !GelatoPlugin.Instance!.Configuration.HidesSearchTitles
            || _http.ReadRequest(ctx => ctx.IsSearchRequest(), true)
        )
            return;

        var kept = GetPending();
        if (
            kept.Ids.Length > 0
            && !_http.ReadRequest(ctx => IsInsidePending(ctx, kept.Set), true)
        )
            filter.ExcludeItemIds = [.. filter.ExcludeItemIds, .. kept.Ids];
    }

    /// <summary>
    /// The library counts (<c>/Items/Counts</c>) leave the hidden titles out like the listings.
    /// </summary>
    public void ExcludePendingFromCounts(InternalItemsQuery filter)
    {
        if (_http.ReadRequest(ctx => ctx.GetActionName() == "GetItemCounts", false))
            ExcludePending(filter);
    }

    /// <summary>
    /// Whether the request lists what is inside a hidden title (its seasons, its episodes): the
    /// page of a title just opened from search shows them.
    /// </summary>
    public static bool IsInsidePending(HttpContext ctx, IReadOnlySet<Guid> hidden)
    {
        foreach (var key in (string[])["seriesId", "parentId", "seasonId"])
        {
            var value = ctx.Request.RouteValues[key]?.ToString() ?? ctx.Request.Query[key].ToString();
            if (Guid.TryParse(value, out var id) && hidden.Contains(id))
                return true;
        }

        return false;
    }

    /// <summary>
    /// The items <see cref="PendingSearchTitles"/> keeps out of listings: the titles, and a
    /// series' seasons and episodes with it. Empty while the setting is off.
    /// </summary>
    public IReadOnlySet<Guid> GetPendingIds() =>
        GelatoPlugin.Instance?.Configuration.HidesSearchTitles == true
            ? GetPending().Set
            : new HashSet<Guid>();

    private sealed record PendingIds(long Version, Guid[] Ids, HashSet<Guid> Set);

    private volatile PendingIds _pending;

    // Kept like the unreleased set, until the next item write: the mark is one, and a series'
    // episodes arrive with its refresh.
    private PendingIds GetPending()
    {
        var version = writes.Version;
        var kept = _pending;
        if (kept is not null && kept.Version == version)
            return kept;

        var titles = lookup.WithTag(PendingSearchTitles.Tag);
        Guid[] ids = titles.Length == 0
            ? []
            :
            [
                .. titles,
                .. inner.GetItemIdsList(new InternalItemsQuery { AncestorIds = titles }),
            ];
        var read = new PendingIds(version, ids, [.. ids]);
        if (writes.IsCounting)
            _pending = read;
        return read;
    }

    /// <summary>
    /// The Gelato items the unreleased filter hides, for the configured buffer. Jellyfin answers a
    /// non-recursive listing from a folder's cached children instead of querying the repository,
    /// so <see cref="Filters.HiddenListingFilter"/> needs the same set to finish the job on the
    /// response.
    /// </summary>
    public IReadOnlySet<Guid> GetUnreleasedIds(int bufferDays) =>
        GetUnreleased(ReleaseCutoff(bufferDays)).Set;

    /// <summary>
    /// A title is released once its release instant, plus the buffer, has passed, as
    /// <c>StremioMeta.IsReleased</c> reads it for the addon search. Release dates carry a time
    /// (<c>00:00:00.005</c>, an air time), so a cutoff at midnight hid them for the whole release
    /// day. Cut to the minute, so that the sets kept for a cutoff serve more than one listing.
    /// </summary>
    private static DateTime ReleaseCutoff(int bufferDays)
    {
        var now = DateTime.UtcNow;
        return now.AddTicks(-(now.Ticks % TimeSpan.TicksPerMinute)).AddDays(-bufferDays);
    }

    /// <summary>
    /// Makes the next listing read the unreleased set again, whatever was written since.
    /// </summary>
    public void ForgetUnreleasedIds() => writes.Bump();

    private Guid[] GetUnreleasedGelatoIds(DateTime cutoff) => GetUnreleased(cutoff).Ids;

    private sealed record UnreleasedIds(long Cutoff, long Version, Guid[] Ids, HashSet<Guid> Set);

    private volatile UnreleasedIds _unreleased;

    // Every listing asks for the set, a home screen about twenty times, and reading it walks
    // every movie, series, season and episode (15 to 17 ms on a library of 4.7k), for a set that
    // changes a few times a day. It is kept until the next item write (ItemWriteCounter), the
    // next minute or another buffer (both move the cutoff), and a saved configuration or a purge
    // (GelatoManager.ClearCache). The count is taken before the query: a write that lands while
    // it runs leaves the answer stored under a count that is no longer current, so the next
    // listing reads again. Neither the array nor the set is ever changed after it is stored.
    // Nothing is kept while nobody counts the writes (the persistence service is not decorated,
    // which should not happen): a set that is never thrown away would hide and show the wrong
    // items for good.
    private UnreleasedIds GetUnreleased(DateTime cutoff)
    {
        var version = writes.Version;
        var kept = _unreleased;
        if (kept is not null && kept.Cutoff == cutoff.Ticks && kept.Version == version)
            return kept;

        var ids = QueryUnreleasedGelatoIds(cutoff);
        var read = new UnreleasedIds(cutoff.Ticks, version, ids, [.. ids]);
        if (writes.IsCounting)
            _unreleased = read;
        return read;
    }

    /// <summary>
    /// The collections Jellyfin made by itself ("Automatically add to collection") that fewer than
    /// two listed movies are left in: they stay out of listings until a second one is listed.
    /// </summary>
    /// <remarks>
    /// Jellyfin's CollectionPostScanTask makes one once two movies share a TMDB collection,
    /// counting every movie in the database, so also an unreleased one or one opened from search
    /// that Gelato keeps out of listings, and it never deletes one or takes a movie out of it.
    /// That listed collections of one movie (or none). Collections a user or a catalog made are
    /// left alone, whatever their name.
    /// </remarks>
    public IReadOnlySet<Guid> GetThinCollectionIds()
    {
        var bufferDays = GelatoPlugin.Instance?.Configuration.FilterUnreleasedBufferDays ?? 0;
        return GetThinCollections(ReleaseCutoff(bufferDays)).Set;
    }

    private sealed record ThinCollections(long Cutoff, long Version, Guid[] Ids, HashSet<Guid> Set);

    private volatile ThinCollections _thin;

    // Kept like the unreleased set, until the next item write: a collection's members change with
    // a save of the collection, a movie's release with a save of the movie.
    private ThinCollections GetThinCollections(DateTime cutoff)
    {
        var version = writes.Version;
        var kept = _thin;
        if (kept is not null && kept.Cutoff == cutoff.Ticks && kept.Version == version)
            return kept;

        var config = GelatoPlugin.Instance?.Configuration;
        var hidden = new HashSet<Guid>(GetPendingIds());
        if (config?.FilterUnreleased == true)
            hidden.UnionWith(GetUnreleased(cutoff).Ids);

        Guid[] ids =
        [
            .. lookup
                .AutomaticCollections()
                .Where(c => c.Movies.Count(m => !hidden.Contains(m)) < 2)
                .Select(c => c.Id),
        ];
        var read = new ThinCollections(cutoff.Ticks, version, ids, [.. ids]);
        if (writes.IsCounting)
            _thin = read;
        return read;
    }

    private Guid[] QueryUnreleasedGelatoIds(DateTime cutoff) =>
        inner
            .GetItemIdsList(
                new InternalItemsQuery
                {
                    IncludeItemTypes = PremiereFilterMediaKinds,
                    // MinEndDate is inclusive; items released at the cutoff itself stay listed.
                    MinEndDate = cutoff.AddTicks(1),
                    HasAnyProviderId = new Dictionary<string, string>
                    {
                        ["Stremio"] = string.Empty,
                    },
                    ExcludeTags = [GelatoManager.StreamTag],
                }
            )
            .ToArray();

    public IReadOnlyList<BaseItem> GetLatestItemList(
        InternalItemsQuery filter,
        CollectionType collectionType
    )
    {
        ExcludePending(filter);
        // The limit is applied in this query: titles dropped from its answer
        // (HiddenListingFilter) left the row short, or empty after an import of upcoming titles.
        // The shows' row is chosen from episodes, whose own dates the set goes by.
        if (_http.ReadRequest(ctx => ctx.IsApiListing() || ctx.IsHomeScreenSectionListing(), false))
            ExcludeUnreleased(filter);
        if (!MayHoldManyVersions(filter))
            return inner.GetLatestItemList(filter, collectionType);

        // There is no query for the ids of this list, so it is asked for without the tables that
        // multiply a title's versions, and its items are loaded after it.
        var (options, skip) = (filter.DtoOptions, filter.SkipDeserialization);
        filter.DtoOptions = new DtoOptions(false) { EnableImages = false, EnableUserData = false };
        filter.SkipDeserialization = true;
        Guid[] ids;
        try
        {
            ids = [.. inner.GetLatestItemList(filter, collectionType).Select(i => i.Id)];
        }
        finally
        {
            (filter.DtoOptions, filter.SkipDeserialization) = (options, skip);
        }

        return LoadSeparately(ids, filter);
    }

    public QueryResult<(BaseItem Item, ItemCounts ItemCounts)> GetGenres(
        InternalItemsQuery filter
    ) => inner.GetGenres(filter);

    public QueryResult<(BaseItem Item, ItemCounts ItemCounts)> GetMusicGenres(
        InternalItemsQuery filter
    ) => inner.GetMusicGenres(filter);

    public QueryResult<(BaseItem Item, ItemCounts ItemCounts)> GetStudios(
        InternalItemsQuery filter
    ) => inner.GetStudios(filter);

    public QueryResult<(BaseItem Item, ItemCounts ItemCounts)> GetArtists(
        InternalItemsQuery filter
    ) => inner.GetArtists(filter);

    public QueryResult<(BaseItem Item, ItemCounts ItemCounts)> GetAlbumArtists(
        InternalItemsQuery filter
    ) => inner.GetAlbumArtists(filter);

    public QueryResult<(BaseItem Item, ItemCounts ItemCounts)> GetAllArtists(
        InternalItemsQuery filter
    ) => inner.GetAllArtists(filter);

    public IReadOnlyList<string> GetMusicGenreNames() => inner.GetMusicGenreNames();

    public IReadOnlyList<string> GetStudioNames() => inner.GetStudioNames();

    public IReadOnlyList<string> GetGenreNames() => inner.GetGenreNames();

    public IReadOnlyList<string> GetAllArtistNames() => inner.GetAllArtistNames();

    public IReadOnlyList<string> GetMediaStreamLanguages(
        InternalItemsQuery filter,
        MediaStreamType mediaStreamType
    ) => inner.GetMediaStreamLanguages(filter, mediaStreamType);

    // The tag lists of a library's filters (/Items/Filters, /Items/Filters2) leave out Gelato's
    // mark for a title opened from search.
    public QueryFiltersLegacy GetQueryFiltersLegacy(InternalItemsQuery filter)
    {
        var filters = inner.GetQueryFiltersLegacy(filter);
        if (filters.Tags is { } tags)
            filters.Tags = WithoutPendingTag(tags);
        return filters;
    }

    public IReadOnlyList<string> GetTagNames(InternalItemsQuery filter) =>
        WithoutPendingTag(inner.GetTagNames(filter));

    private static string[] WithoutPendingTag(IEnumerable<string> tags) =>
        [
            .. tags.Where(t =>
                !t.Equals(PendingSearchTitles.Tag, StringComparison.OrdinalIgnoreCase)
                && !PrivateSearchTitles.IsMark(t)
            ),
        ];

    public Task<bool> ItemExistsAsync(Guid id) => inner.ItemExistsAsync(id);

    public bool GetIsPlayed(User user, Guid id, bool recursive) =>
        inner.GetIsPlayed(user, id, recursive);
}
