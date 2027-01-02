using System.Reflection;
using Gelato.Services;
using Jellyfin.Database.Implementations.Entities;
using MediaBrowser.Controller.Dto;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.MediaInfo;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Mvc.Infrastructure;
using Microsoft.Extensions.Logging;

namespace Gelato.Filters;

public class InsertActionFilter(
    GelatoManager manager,
    IUserManager userManager,
    ILibraryManager libraryManager,
    PrivateSearchTitles privateTitles,
    ParentalRatings parental,
    SearchActionFilter search,
    SeriesLookupsAhead seriesLookups,
    Timings timings,
    ILogger<InsertActionFilter> log
) : IAsyncActionFilter, IOrderedFilter
{
    private readonly KeyLock _lock = new();
    public int Order => 1;

    public async Task OnActionExecutionAsync(
        ActionExecutingContext ctx,
        ActionExecutionDelegate inner
    )
    {
        var viewer = ctx.TryGetUserId(out var viewerId) ? userManager.GetUserById(viewerId) : null;
        // The action runs with the media source it names kept for the request (see
        // KeepMediaSourceId), taken after the ids below are redirected.
        async Task<ActionExecutedContext> next()
        {
            // A client plays the version it listed, whose row a stream sync may have replaced
            // since. Not for writes: deleting a version that is gone must not delete another.
            if (ctx.IsPlayOrReadRequest())
            {
                var asking = ctx.TryGetUserId(out var id) ? id : Guid.Empty;
                ctx.RedirectReplacedRows(
                    row => manager.ReplacementFor(row, asking),
                    ctx.NamesSourceAsItem()
                );
            }
            KeepMediaSourceId(ctx);

            // Opening a private title shares it for future listings. Use the resolved id, and
            // only share after Jellyfin has successfully answered an open, not a menu or write.
            var canShare = viewer is not null
                && PrivateSearchTitles.IsEnabled()
                && ctx.ListsMediaSources()
                && !ctx.HttpContext.IsItemMenuRead();
            var openedId = canShare && ctx.TryGetRouteGuid(out var resolved) ? resolved : Guid.Empty;
            var answered = await inner();
            if (
                viewer is not null
                && openedId != Guid.Empty
                && !answered.Canceled
                && answered.Exception is null
                && answered.Result is not IStatusCodeActionResult { StatusCode: < 200 or >= 300 }
                && answered.Result is ObjectResult
                {
                    Value: BaseItemDto or PlaybackInfoResponse { ErrorCode: null, MediaSources.Count: > 0 }
                }
                && libraryManager.GetItemById<BaseItem>(openedId, viewer) is { } opened
            )
                privateTitles.Share(opened, viewer.Id);
            return answered;
        }

        // An add to a collection or a playlist, or the creation of one, names its items in a list,
        // and nothing has to have opened them: a multi-select or a script sends search results as
        // they are. Each one goes into the library first, so the redirect below knows an item for
        // every id. Jellyfin answered 400 for such a collection add, and 204 for a playlist add
        // that added nothing.
        if (ctx.IsGroupAddAction())
            await MaterializeIdListAsync(ctx);

        // A client that opened a search result keeps the result's id in its page URL: the
        // reload, images, seasons, episodes, similar items and playback all name it. Every such
        // id goes to the item the result became, whatever the action. Not to one this user cannot
        // see: a title opened into the user's own folder that a catalog import took back to a
        // library the user cannot open answered 404. That id goes on below as a search result.
        if (
            ctx.RedirectGuids(searchId =>
                manager.GetInsertedId(searchId) is { } id
                && (viewer is null || libraryManager.GetItemById<BaseItem>(id, viewer) is not null)
                    ? id
                    : null
            )
        )
        {
            await next();
            return;
        }

        var insertable = ctx.IsInsertableAction();
        var searchResultWrite = !insertable && ctx.IsSearchResultWriteAction();
        if (
            (!insertable && !searchResultWrite && !ctx.IsCanonicalIdRead())
            || !(
                searchResultWrite
                    ? ctx.TryGetRouteItemOrSeriesGuid(out var guid)
                    : ctx.TryGetRouteGuid(out guid)
            )
            || !ctx.TryGetUserId(out var userId)
            || userManager.GetUserById(userId) is not { } user
        )
        {
            await next();
            return;
        }

        // Handle local (non-gelato) series: sync or clean tree on demand
        if (
            insertable
            && libraryManager.GetItemById(guid) is Series localSeries
            && !localSeries.HasStremioId()
            && !localSeries.IsChannelItem()
        )
        {
            await HandleLocalSeriesAsync(userId, localSeries, ctx.HttpContext.RequestAborted);
            await next();
            return;
        }

        if (manager.GetStremioMeta(guid) is not { } stremioMeta)
        {
            await next();
            return;
        }

        var copy = manager.IsSearchCopy(userId, guid);
        // A season or episode listing names its series as seriesId, which ReplaceGuid leaves.
        void Redirect(Guid to)
        {
            ctx.ReplaceGuid(to);
            ctx.RedirectGuids(g => g == guid ? to : null);
        }

        if (FindExisting(guid, stremioMeta, userId, user, copy) is { } existing)
        {
            Redirect(existing.Id);
            await next();
            return;
        }

        // The item menu of a search result: answered as the search answered the result. Jellyfin
        // has no item under the result's id, and the menu's actions name it in their own requests,
        // which put the title in.
        if (ctx.HttpContext.IsItemMenuRead())
        {
            if (
                await AllowsAsync(guid, stremioMeta, userId, user, ctx.HttpContext.RequestAborted)
                && manager.IntoBaseItem(stremioMeta) is { } unknown
            )
            {
                var dto = search.GetUnknownItemDto(
                    unknown,
                    new DtoOptions(true) { EnableUserData = false }
                );
                dto.Id = guid;
                ctx.Result = new OkObjectResult(dto);
            }
            else
            {
                ctx.Result = new NotFoundResult();
            }
            return;
        }

        // A read answers for what the library has; it never puts a title in. The result stays a
        // search result until something opens it.
        if (!insertable && !searchResultWrite)
        {
            await next();
            return;
        }

        // A title the user's parental control hides is not the user's to put in: answered as
        // Jellyfin answers for an item it hides from the user.
        if (!await AllowsAsync(guid, stremioMeta, userId, user, ctx.HttpContext.RequestAborted))
        {
            ctx.Result = new NotFoundResult();
            return;
        }

        // A played write reaches a series' episodes, and the tree it just created is still growing:
        // the metadata refresh brings the episodes the first pass did not have. The answer goes out
        // without waiting for it (that took up to a minute on a long series), and the state is
        // applied again behind it, by the same call that runs the refresh the insert would queue.
        var wantsPlayed =
            stremioMeta.Type == StremioMediaType.Series ? ctx.WantsPlayedState() : null;
        var timing = timings.Start(
            stremioMeta.Type == StremioMediaType.Series
                ? TimedOperation.OpenSeries
                : TimedOperation.OpenMovie
        );
        BaseItem? baseItem;
        try
        {
            baseItem = await InsertAsync(
                guid,
                stremioMeta,
                userId,
                user,
                copy,
                refreshItem: wantsPlayed is null,
                streamSyncFollows: ctx.ListsMediaSources(),
                pending: true,
                timing: timing
            );
        }
        catch (Exception ex)
        {
            if (timing[TimedPhase.Meta] == 0)
                timing.Mark(TimedPhase.Meta);
            timing.Failed(ex, ctx.HttpContext.RequestAborted);
            throw;
        }
        if (baseItem is null)
            timing.Failed();
        else
            Redirect(baseItem.Id);

        // What a playback started from the result waits for next is timed as its own.
        if (ctx.HttpContext.IsPlaybackInfoAction())
            timing.Done();
        var answered = await next();
        timing.Mark(TimedPhase.Page);
        if (answered.Exception is { } failure)
            timing.Failed(failure, ctx.HttpContext.RequestAborted);
        else
            timing.Done();

        if (baseItem is not null && wantsPlayed is bool played)
        {
            manager.RefreshAndReapplyPlayedState(baseItem, user, played);
        }
    }

    private async Task HandleLocalSeriesAsync(Guid userId, Series series, CancellationToken ct)
    {
        var cfg = GelatoPlugin.Instance!.GetConfig(userId);

        if (manager.ExtendsLocalTree(cfg, series))
        {
            if (manager.HasExtendedTree(series))
            {
                manager.RemoveShadowedEpisodes(series, ct);
                return;
            }

            // Extended on a later visit: the scan has not numbered the series' own episodes yet,
            // and Gelato would fill the slots they are about to hold.
            if (manager.IsBeingScanned(series))
                return;

            if (cfg.Stremio is not { } stremio)
                return;

            log.LogInformation(
                "InsertActionFilter: syncing local series tree for {Name} ({Id})",
                series.Name,
                series.Id
            );

            var meta = await stremio.GetMetaAsync(series).ConfigureAwait(false);
            if (meta is null)
                return;

            await manager
                .SyncSeriesTreesAsync(cfg, meta, ct, existingSeries: series)
                .ConfigureAwait(false);
        }
        else
        {
            // Setting disabled, or not for this library — clean any virtual items that may exist
            // for this series
            manager.CleanVirtualTreeItem(series, ct);
        }
    }

    public async Task<BaseItem?> InsertMetaAsync(
        Guid guid,
        Folder root,
        StremioMeta meta,
        User user,
        bool refreshItem = true,
        bool copy = false,
        bool pending = false,
        Timing? timing = null
    )
    {
        BaseItem? baseItem = null;
        var created = false;

        await _lock.RunQueuedAsync(
            guid,
            async ct =>
            {
                meta.Guid = guid;
                (baseItem, created) = await manager.InsertMeta(
                    root,
                    meta,
                    user,
                    false,
                    refreshItem,
                    false,
                    ct,
                    copy,
                    savePeople: true,
                    pending: pending,
                    timing: timing
                );
            }
        );

        if (baseItem is not null && created)
        {
            log.LogInformation("inserted new media: {Name}", baseItem.Name);

            // Opened from search: listed for this user only (PrivateSearchTitles).
            privateTitles.Claim(baseItem, user.Id);
        }

        return baseItem;
    }

    /// <summary>
    /// Puts every search result among the ids of the request into the library, unless it is
    /// there already. An id that is no search result, or one that cannot be put in, is left as
    /// it is and reaches Jellyfin unchanged.
    /// </summary>
    private async Task MaterializeIdListAsync(ActionExecutingContext ctx)
    {
        if (!ctx.TryGetUserId(out var userId) || userManager.GetUserById(userId) is not { } user)
            return;

        foreach (var guid in ctx.GetIdList())
        {
            if (
                manager.GetInsertedId(guid) is not null
                || manager.GetStremioMeta(guid) is not { } stremioMeta
            )
                continue;

            var copy = manager.IsSearchCopy(userId, guid);
            if (
                FindExisting(guid, stremioMeta, userId, user, copy) is null
                && await AllowsAsync(guid, stremioMeta, userId, user, ctx.HttpContext.RequestAborted)
            )
                await InsertAsync(guid, stremioMeta, userId, user, copy);
        }
    }

    /// <summary>
    /// Whether the user's parental control lets the user see the search result in the folder it
    /// would go into (<see cref="ParentalRatings"/>).
    /// </summary>
    private async Task<bool> AllowsAsync(
        Guid guid,
        StremioMeta stremioMeta,
        Guid userId,
        User user,
        CancellationToken ct
    )
    {
        if (
            !ParentalRatings.Restricts(user)
            || GelatoPlugin.Instance!.GetConfig(userId).Stremio is not { } stremio
            || await parental
                .AllowsAsync(stremioMeta, GetRoot(guid, stremioMeta, userId), user, stremio, ct)
                .ConfigureAwait(false)
        )
            return true;

        log.LogInformation(
            "{Name} ({Id}) is hidden from {User} by parental control: not put into the library",
            stremioMeta.GetName(),
            stremioMeta.Id,
            user.Username
        );
        return false;
    }

    /// <summary>
    /// The library item a search result already is, remembered for the redirect. A result found
    /// inside a Gelato library for a title the user has as a file elsewhere is not that file: it
    /// becomes a copy in the library that was searched.
    /// </summary>
    private BaseItem? FindExisting(
        Guid guid,
        StremioMeta stremioMeta,
        Guid userId,
        User user,
        bool copy
    )
    {
        var copyInto = copy
            ? GetRoot(guid, stremioMeta, userId)
            : null;

        // Also when it is in a library this user cannot open: inserting it again would take it
        // out of that library.
        if (
            manager.IntoBaseItem(stremioMeta) is not { } item
            || (
                manager.FindExistingItem(item, user, copyInto)
                ?? manager.FindOutsideDefaultFolders(item)
            )
                is not { } existing
        )
            return null;

        log.LogInformation("Media already exists; redirecting to canonical id {Id}", existing.Id);
        manager.RememberInsertedId(guid, existing.Id);
        return existing;
    }

    /// <summary>
    /// Puts a search result into the library and remembers the item it became.
    /// </summary>
    private async Task<BaseItem?> InsertAsync(
        Guid guid,
        StremioMeta stremioMeta,
        Guid userId,
        User user,
        bool copy,
        bool refreshItem = true,
        bool streamSyncFollows = false,
        bool pending = false,
        Timing? timing = null
    )
    {
        var isSeries = stremioMeta.Type == StremioMediaType.Series;
        var root = GetRoot(guid, stremioMeta, userId);
        if (root is null)
        {
            log.LogWarning("No {Type} folder configured", isSeries ? "Series" : "Movie");
            return null;
        }

        // The answer this request builds lists the item's sources, which syncs its streams:
        // they are asked for now, next to the meta, instead of after it.
        if (streamSyncFollows)
            manager.StartStreamSyncAhead(stremioMeta, userId);

        // A series is refreshed before it is answered: TMDB and OMDb are asked next to the meta too.
        using var lookups =
            isSeries && manager.IntoBaseItem(stremioMeta) is Series result
                ? seriesLookups.Start(result, root)
                : null;

        // Fetch full metadata
        var cfg = GelatoPlugin.Instance!.GetConfig(userId);
        var meta = await cfg.Stremio.GetMetaAsync(stremioMeta);
        timing?.Mark(TimedPhase.Meta);
        if (meta is null)
        {
            log.LogError(
                "aio meta not found for {Id} {Type}, maybe try aiometadata as meta addon.",
                stremioMeta.Id,
                stremioMeta.Type
            );
            return null;
        }

        var baseItem = await InsertMetaAsync(
            guid,
            root,
            meta,
            user,
            refreshItem,
            copy,
            pending,
            timing
        );
        timing?.Mark(TimedPhase.Import);
        if (baseItem is not null)
        {
            manager.RememberInsertedId(guid, baseItem.Id);
            manager.RemoveStremioMeta(guid);
        }

        return baseItem;
    }

    /// <summary>
    /// The folder a search result goes into: the library it was searched in, when the search was
    /// scoped to one the user can open and that has a Gelato folder; else the user's movie or
    /// series folder.
    /// </summary>
    private Folder? GetRoot(Guid guid, StremioMeta stremioMeta, Guid userId) =>
        manager.GetSearchFolder(userId, guid)
        ?? (
            stremioMeta.Type == StremioMediaType.Series
                ? manager.TryGetSeriesFolder(userId)
                : manager.TryGetMovieFolder(userId)
        );
    private const string MediaSourceIdKey = "MediaSourceId";
    private static readonly string[] MediaSourceIdInputKeys = ["MediaSourceId", "RouteMediaSourceId"];

    /// <summary>
    /// Keeps the media source id a request names, as "MediaSourceId" or "RouteMediaSourceId" in
    /// its arguments, a body's properties, its route or its query, under "MediaSourceId" in the
    /// request's items: MediaSourceManagerDecorator prepares that source for playback.
    /// </summary>
    private static void KeepMediaSourceId(ActionExecutingContext ctx)
    {
        if (ctx.HttpContext.Items.ContainsKey(MediaSourceIdKey))
            return;

        if (
            TryFromArgs(ctx.ActionArguments, out var id)
            || TryFromRoute(ctx, out id)
            || TryFromQuery(ctx.HttpContext.Request, out id)
        )
        {
            if (!string.IsNullOrWhiteSpace(id))
                ctx.HttpContext.Items[MediaSourceIdKey] = id;
        }
    }

    private static bool TryFromArgs(IDictionary<string, object?> args, out string? id)
    {
        foreach (var kv in args)
        {
            if (kv.Value is null)
                continue;

            foreach (var key in MediaSourceIdInputKeys)
            {
                if (
                    kv.Key.Equals(key, StringComparison.OrdinalIgnoreCase)
                    && kv.Value is string s
                    && !string.IsNullOrWhiteSpace(s)
                )
                {
                    id = s;
                    return true;
                }
            }
        }

        foreach (var kv in args)
        {
            var v = kv.Value;
            if (v is null)
                continue;

            var type = v.GetType();
            foreach (var key in MediaSourceIdInputKeys)
            {
                var prop = type.GetProperty(
                    key,
                    BindingFlags.Public | BindingFlags.Instance | BindingFlags.IgnoreCase
                );
                if (prop?.GetValue(v) is string s && !string.IsNullOrWhiteSpace(s))
                {
                    id = s;
                    return true;
                }
            }
        }

        id = null;
        return false;
    }

    private static bool TryFromRoute(ActionExecutingContext ctx, out string? id)
    {
        foreach (var key in MediaSourceIdInputKeys)
        {
            if (
                ctx.RouteData.Values.TryGetValue(key, out var val)
                && val is string s
                && !string.IsNullOrWhiteSpace(s)
            )
            {
                id = s;
                return true;
            }
        }

        id = null;
        return false;
    }

    private static bool TryFromQuery(HttpRequest req, out string? id)
    {
        foreach (var key in MediaSourceIdInputKeys)
        {
            var val = req.Query[key];
            if (!string.IsNullOrWhiteSpace(val))
            {
                id = val.ToString();
                return true;
            }
        }

        id = null;
        return false;
    }
}
