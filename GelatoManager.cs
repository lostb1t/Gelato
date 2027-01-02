using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using Gelato.Config;
using Gelato.Decorators;
using Gelato.Decorators.MediaSources;
using Gelato.Providers;
using Gelato.RemuxDb;
using Gelato.Services;
using Jellyfin.Data.Enums;
using Jellyfin.Database.Implementations.Entities;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Common.Net;
using MediaBrowser.Controller.BaseItemManager;
using MediaBrowser.Controller.Configuration;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Persistence;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.IO;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;

namespace Gelato;

public sealed class GelatoManager(
    ILoggerFactory loggerFactory,
    IProviderManager provider,
    GelatoItemRepository repo,
    IItemPersistenceService persistence,
    IFileSystem fileSystem,
    ILibraryManager libraryManager,
    IDirectoryService directoryService,
    IApplicationPaths appPaths,
    IUserManager userManager,
    IUserDataManager userDataManager,
    RemuxDbService remuxDb,
    ItemIdLookup idLookup,
    GelatoCache cache,
    IBaseItemManager baseItemManager,
    Timings timings,
    PreviewFiles previews,
    PendingSearchTitles pendingTitles
)
{
    public const string StreamTag = "gelato-stream";
    public const string TreeSyncedTag = "gelato-tree-synced";

    /// <summary>Name of the file Gelato seeds into its library folders.</summary>
    public const string SeedFileName = "stub.txt";

    /// <summary>
    /// Content of the seed file. Unchanged since the file was introduced, so a stub written by
    /// any earlier Gelato build is recognised as ours.
    /// </summary>
    public const string SeedFileContent =
        "This is a seed file created by Gelato so that library scans are triggered. Do not remove.";

    private readonly ILogger<GelatoManager> _log = loggerFactory.CreateLogger<GelatoManager>();

    // Orders a stream sync and a reset. Not the wall clock: when it is set back between the two,
    // a reset gets the older stamp and the sync before it counts as the newer one.
    private static long _streamSyncSeq;

    /// <summary>Taken before a stream sync starts, for <see cref="SetStreamSync"/>.</summary>
    public int CacheGeneration => cache.Generation;

    /// <summary>
    /// Remembers that the streams behind the key were synced, unless a save came in since the sync
    /// started (<paramref name="generation"/>, <see cref="CacheGeneration"/>): it may have asked
    /// the old addon.
    /// </summary>
    public void SetStreamSync(string guid, int generation)
    {
        cache.Set(
            GelatoCache.StreamSync,
            guid,
            Interlocked.Increment(ref _streamSyncSeq),
            TimeSpan.FromSeconds(GelatoPlugin.Instance!.Configuration.StreamTTL),
            generation
        );
    }

    /// <summary>
    /// Whether the streams behind the key were synced within StreamTTL and the movie/episode was
    /// not reset since (<see cref="ResetStreamSync"/>).
    /// </summary>
    public bool HasStreamSync(string guid, Guid itemId) =>
        IsSinceReset(GelatoCache.StreamSync, guid, itemId);

    private bool IsSinceReset(CacheRegion region, string guid, Guid itemId)
    {
        if (!cache.TryGet(region, guid, out long setAt))
            return false;

        return !cache.TryGet(GelatoCache.StreamSyncReset, itemId.ToString(), out long resetAt)
            || setAt > resetAt;
    }

    /// <summary>
    /// Remembers for a minute that the sync behind the key failed, unless a save came in since
    /// it started, as <see cref="SetStreamSync"/>.
    /// </summary>
    public void SetStreamSyncFailed(string guid, int generation) =>
        cache.Set(
            GelatoCache.StreamSyncFailed,
            guid,
            Interlocked.Increment(ref _streamSyncSeq),
            GelatoCache.StreamSyncFailed.Ttl,
            generation
        );

    /// <summary>
    /// Whether the sync behind the key failed a moment ago and the movie/episode was not reset
    /// since (<see cref="ResetStreamSync"/>).
    /// </summary>
    public bool HasStreamSyncFailed(string guid, Guid itemId) =>
        IsSinceReset(GelatoCache.StreamSyncFailed, guid, itemId);

    /// <summary>
    /// Makes the next visit of the movie/episode sync its streams again, for every user: after
    /// Jellyfin's split versions cleared the rows' owner and the links, or a merge changed them.
    /// </summary>
    public void ResetStreamSync(Guid itemId)
    {
        cache.Set(
            GelatoCache.StreamSyncReset,
            itemId.ToString(),
            Interlocked.Increment(ref _streamSyncSeq),
            TimeSpan.FromSeconds(GelatoPlugin.Instance!.Configuration.StreamTTL)
        );
    }

    /// <summary>How long a search result's meta is kept, and with it the poster it names.</summary>
    public static readonly TimeSpan StremioMetaTtl = TimeSpan.FromHours(6);

    public void SaveStremioMeta(Guid guid, StremioMeta meta)
    {
        cache.Set(GelatoCache.Search, $"meta:{guid}", meta, StremioMetaTtl);
    }

    public StremioMeta? GetStremioMeta(Guid guid)
    {
        return cache.TryGet(GelatoCache.Search, $"meta:{guid}", out StremioMeta? value) ? value : null;
    }

    public void RemoveStremioMeta(Guid guid)
    {
        cache.Remove(GelatoCache.Search, $"meta:{guid}");
    }

    /// <summary>
    /// Remembers which library item a search result became. A client that opened the result keeps
    /// its id in the page URL, and asks for the page, images, seasons, episodes and playback with
    /// it long after the result's metadata was dropped from the cache.
    /// </summary>
    public void RememberInsertedId(Guid searchId, Guid itemId)
    {
        cache.Set(GelatoCache.Search, $"inserted:{searchId}", itemId, TimeSpan.FromHours(24));
    }

    /// <summary>
    /// The item a search result became, while it exists: once it is deleted the result is a
    /// search result again, and opening it inserts anew.
    /// </summary>
    public Guid? GetInsertedId(Guid searchId)
    {
        if (!cache.TryGet(GelatoCache.Search, $"inserted:{searchId}", out Guid itemId))
            return null;

        if (libraryManager.GetItemById(itemId) is not null)
            return itemId;

        cache.Remove(GelatoCache.Search, $"inserted:{searchId}");
        return null;
    }

    /// <summary>
    /// Forgets everything, what search results became too: after a purge the items they name are
    /// gone. A configuration save empties only what came from the configuration
    /// (<see cref="GelatoCache.Invalidate"/>).
    /// </summary>
    public void ClearCache()
    {
        cache.Clear(GelatoPlugin.Instance!.Configuration);

        _log.LogDebug("Cache cleared");
    }

    public static void SeedFolder(string path)
    {
        Directory.CreateDirectory(path);
        var seed = Path.Combine(path, SeedFileName);
        if (File.Exists(seed))
        {
            return;
        }

        // Two lookups can seed the same folder at once. CreateNew lets exactly one of them
        // write; the other finds the file there, which is all it wanted. Checking and then
        // writing let both write, and on Windows the loser failed on the winner's open handle.
        try
        {
            using var stream = new FileStream(seed, FileMode.CreateNew, FileAccess.Write);
            using var writer = new StreamWriter(stream);
            writer.Write(SeedFileContent);
        }
        catch (IOException) when (File.Exists(seed)) { }
    }

    /// <summary>
    /// Returns true when <paramref name="filePath"/> is a seed file Gelato wrote: same name and
    /// same content. A "stub.txt" holding anything else belongs to someone else.
    /// </summary>
    public static bool IsSeedFile(string filePath)
    {
        if (
            !string.Equals(
                Path.GetFileName(filePath),
                SeedFileName,
                StringComparison.OrdinalIgnoreCase
            )
        )
        {
            return false;
        }

        try
        {
            var info = new FileInfo(filePath);
            // Never read a large file just because it shares the name.
            if (!info.Exists || info.Length > 1024)
                return false;

            return string.Equals(
                File.ReadAllText(filePath).Trim(),
                SeedFileContent,
                StringComparison.Ordinal
            );
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>
    /// Deletes the seed file from <paramref name="folder"/> if it is the one Gelato wrote and
    /// leaves any other "stub.txt" alone. Returns true when the folder holds no seed file
    /// afterwards.
    /// </summary>
    public static bool RemoveSeedFile(string folder, ILogger log)
    {
        var seed = Path.Combine(folder, SeedFileName);
        if (!File.Exists(seed))
            return true;

        if (!IsSeedFile(seed))
        {
            log.LogWarning(
                "Gelato: {Seed} is not the seed file Gelato wrote, leaving it in place; a Jellyfin 12 upgrade may prune Gelato items.",
                seed
            );
            return false;
        }

        File.Delete(seed);
        log.LogInformation(
            "Gelato: removed seed file {Seed} so a Jellyfin 12 upgrade cannot prune the library.",
            seed
        );
        return true;
    }

    public Folder? TryGetMovieFolder(Guid userId)
    {
        return TryGetFolder(
            GelatoPlugin.Instance!.Configuration.GetEffectiveConfig(userId).MoviePath
        );
    }

    public Folder? TryGetSeriesFolder(Guid userId)
    {
        return TryGetFolder(
            GelatoPlugin.Instance!.Configuration.GetEffectiveConfig(userId).SeriesPath
        );
    }

    /// <summary>
    /// Whether the folder is what a scoped search is scoped to, or lies inside it. A request
    /// without a parentId is scoped to nothing and takes everything.
    /// </summary>
    /// <remarks>
    /// A client searching inside one library sends that library as parentId. The addon's answer
    /// belongs to the library Gelato's folder is in: handing it to a search of another library
    /// fills that library with titles it does not hold, and the items the results stand in for
    /// are that other library's.
    /// </remarks>
    public bool IsWithinScope(Guid scope, BaseItem? folder)
    {
        if (scope.Equals(Guid.Empty))
            return true;

        if (folder is null)
            return false;

        if (folder.Id == scope)
            return true;

        if (libraryManager.GetCollectionFolders(folder).Any(f => f.Id == scope))
            return true;

        return folder.GetParents().Any(p => p.Id == scope);
    }

    public Folder? TryGetMovieFolder(PluginConfiguration cfg)
    {
        return TryGetFolder(cfg.MoviePath);
    }

    public Folder? TryGetSeriesFolder(PluginConfiguration cfg)
    {
        return TryGetFolder(cfg.SeriesPath);
    }

    /// <summary>
    /// The folder a catalog's items go into, or null when the catalog has none or its folder is
    /// not in a library yet; the caller then uses the movie or series folder.
    /// </summary>
    public Folder? TryGetCatalogFolder(CatalogConfig catalog)
    {
        try
        {
            // A folder whose seed file cannot be written (read-only or full disk) is still the
            // catalog's folder: its items are in the database, not in the folder.
            return TryGetFolder(catalog.Path, seedRequired: false);
        }
        catch (Exception ex)
        {
            // A broken path must not take the other folders down with it.
            _log.LogWarning(
                ex,
                "Could not look up the folder {Path} of catalog {Name}",
                catalog.Path,
                catalog.Name
            );
            return null;
        }
    }

    /// <summary>
    /// The folder item of a library location that is Gelato's without the configuration naming it:
    /// a library that was picked once and has Gelato's folder, but no catalog on it right now.
    /// </summary>
    public Folder? TryGetLibraryFolder(string path) => TryGetFolder(path, seedRequired: false);

    /// <summary>
    /// Whether the library the folder is in lists items of this kind: a movies library movies, a
    /// shows library series, a mixed one both.
    /// </summary>
    public bool LibraryTakes(Folder folder, BaseItemKind kind)
    {
        var type = libraryManager
            .GetCollectionFolders(folder)
            .OfType<ICollectionFolder>()
            .FirstOrDefault()
            ?.CollectionType;
        return type switch
        {
            null => true,
            CollectionType.movies => kind == BaseItemKind.Movie,
            CollectionType.tvshows => kind == BaseItemKind.Series,
            _ => false,
        };
    }

    /// <summary>
    /// Whether a title of this kind goes into the folder: its library has to list the kind, and
    /// a folder the configuration names as a movie folder only (the default one or a user's)
    /// takes no series, nor the other way round, also in a mixed library.
    /// </summary>
    public bool FolderTakes(Folder folder, BaseItemKind kind)
    {
        if (!LibraryTakes(folder, kind))
            return false;

        var cfg = GelatoPlugin.Instance!.Configuration;
        var movies = cfg
            .UserConfigs.Select(u => u.MoviePath)
            .Append(cfg.MoviePath)
            .Any(p => SamePath(p, folder.Path));
        var series = cfg
            .UserConfigs.Select(u => u.SeriesPath)
            .Append(cfg.SeriesPath)
            .Any(p => SamePath(p, folder.Path));
        return kind == BaseItemKind.Series ? series || !movies : movies || !series;
    }

    private static bool SamePath(string? a, string? b) =>
        !string.IsNullOrWhiteSpace(a)
        && string.Equals(
            a,
            b,
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal
        );

    /// <summary>
    /// The Gelato folder a search scoped to <paramref name="scope"/> answers for, for one kind: the
    /// user's movie or series folder when the scope holds it, else a catalog's folder in a library
    /// that takes the kind. Null when the scope holds none: the library answers alone then.
    /// </summary>
    public Folder? GetSearchFolder(Guid scope, Guid userId, BaseItemKind kind)
    {
        var own =
            kind == BaseItemKind.Series ? TryGetSeriesFolder(userId) : TryGetMovieFolder(userId);
        if (own is not null && IsWithinScope(scope, own))
            return own;

        if (scope.Equals(Guid.Empty))
            return null;

        return GetCatalogFolders(GelatoPlugin.Instance!.Configuration)
            .FirstOrDefault(f => IsWithinScope(scope, f) && FolderTakes(f, kind));
    }

    /// <summary>
    /// Remembers the folder a search result was found for, so opening it puts the title into the
    /// library the user searched in. A later search that finds the title without that scope takes
    /// it back: the last search a result came from decides.
    /// </summary>
    public void RememberSearchFolder(Guid userId, Guid searchId, Folder? folder)
    {
        var key = $"searchfolder:{userId}:{searchId}";
        if (folder is null)
            cache.Remove(GelatoCache.Search, key);
        else
            cache.Set(GelatoCache.Search, key, folder.Id, TimeSpan.FromMinutes(360));
    }

    /// <summary>The folder a search result was last found for, while it is still there.</summary>
    public Folder? GetSearchFolder(Guid userId, Guid searchId) =>
        cache.TryGet(GelatoCache.Search, $"searchfolder:{userId}:{searchId}", out Guid id)
            ? libraryManager.GetItemById(id) as Folder
            : null;

    /// <summary>
    /// Remembers that a search result was found inside a Gelato library while the user has the
    /// title as a file in another one, so opening it adds a Gelato copy there instead of opening
    /// the file (lostb1t/Gelato#261). Like the folder, the last search a result came from decides.
    /// </summary>
    public void RememberSearchCopy(Guid userId, Guid searchId, bool copy)
    {
        var key = $"searchcopy:{userId}:{searchId}";
        if (!copy)
        {
            cache.Remove(GelatoCache.Search, key);
            return;
        }

        cache.Set(GelatoCache.Search, key, true, TimeSpan.FromMinutes(360));

        // An open of the result before, while it was not a copy, went to the file and is
        // remembered for the redirect, which runs before anything else: the copy would never
        // be made.
        if (
            GetInsertedId(searchId) is { } inserted
            && libraryManager.GetItemById(inserted) is { } item
            && !item.HasStremioId()
        )
            cache.Remove(GelatoCache.Search, $"inserted:{searchId}");
    }

    /// <summary>Whether opening the search result adds a copy of a title held as a file.</summary>
    public bool IsSearchCopy(Guid userId, Guid searchId) =>
        cache.TryGet(GelatoCache.Search, $"searchcopy:{userId}:{searchId}", out bool copy) && copy;

    /// <summary>
    /// Whether the item is in one of the libraries <paramref name="folder"/> is in.
    /// </summary>
    private bool SharesLibrary(Folder folder, BaseItem item)
    {
        var libraries = libraryManager.GetCollectionFolders(folder).Select(f => f.Id).ToHashSet();
        return libraryManager.GetCollectionFolders(item).Any(f => libraries.Contains(f.Id));
    }

    /// <summary>
    /// Whether the folder is one of the movie or series folders of the configuration: the global
    /// ones or a user's. Among these an item goes to the folder of whoever opens it, as it always
    /// has. Any other folder an item is in, a catalog's or one a catalog had, is where it stays.
    /// </summary>
    public bool IsDefaultFolder(BaseItem? folder)
    {
        if (folder is not Folder || string.IsNullOrWhiteSpace(folder.Path))
            return false;

        var cfg = GelatoPlugin.Instance!.Configuration;
        return cfg
            .UserConfigs.SelectMany(u => new[] { u.MoviePath, u.SeriesPath })
            .Append(cfg.MoviePath)
            .Append(cfg.SeriesPath)
            .Any(p => SamePath(p, folder.Path));
    }

    /// <summary>
    /// Whether the folder is a catalog's and not the global movie or series folder. The settings
    /// page hands out one Gelato folder per library, so a catalog and a user can share one: it is
    /// the catalog's first then, and what is in it stays, whoever opens it.
    /// </summary>
    private bool IsCatalogFolder(BaseItem? folder)
    {
        if (folder is not Folder || string.IsNullOrWhiteSpace(folder.Path))
            return false;

        var cfg = GelatoPlugin.Instance!.Configuration;
        return cfg.Catalogs.Any(c => SamePath(c.Path, folder.Path))
            && !SamePath(cfg.MoviePath, folder.Path)
            && !SamePath(cfg.SeriesPath, folder.Path);
    }

    /// <summary>
    /// The placeholder Gelato has for this title in a folder that is not one of the default folders,
    /// whether or not the asking user may open that library. Looked up by id, which is the hash of
    /// the gelato:// path: inserting the title again would not add an item, it would overwrite this
    /// one and take it out of its library.
    /// </summary>
    public BaseItem? FindOutsideDefaultFolders(BaseItem item)
    {
        if (item.Id == Guid.Empty || libraryManager.GetItemById(item.Id) is not { } existing)
            return null;

        var parent = existing.GetParent();
        return existing.GetType() == item.GetType()
            && !existing.IsStreamRow()
            && existing.Path.IsGelatoUri()
            && (!IsDefaultFolder(parent) || IsCatalogFolder(parent))
            ? existing
            : null;
    }

    /// <summary>The folders of the catalogs that have one set and in a library.</summary>
    public IReadOnlyList<Folder> GetCatalogFolders(PluginConfiguration cfg) =>
        cfg.Catalogs.Select(TryGetCatalogFolder).OfType<Folder>().DistinctBy(f => f.Id).ToList();

    /// <summary>
    /// The provider id an import puts on a movie or series: the catalog whose item it is, and with
    /// whose library it moves. Not an id of the title: nothing but that is looked up by it.
    /// </summary>
    public const string CatalogProviderId = "GelatoCatalog";

    /// <summary>
    /// Makes a Gelato movie or series the catalog's own, unless a catalog has it: the first one
    /// to import a title keeps it. A catalog that is not among <paramref name="catalogs"/> any
    /// more, gone from the addon or listed under a new id, keeps nothing.
    /// </summary>
    /// <returns>Whether the item became this catalog's.</returns>
    public async Task<bool> ClaimForCatalogAsync(
        BaseItem item,
        string catalog,
        IReadOnlySet<string> catalogs,
        CancellationToken ct
    )
    {
        var claimed = false;

        // Queued behind a stream sync or a move of the same item, and on the item as it is then.
        await RunExclusiveAsync(
                item.Id,
                _ =>
                {
                    if (
                        libraryManager.GetItemById(item.Id) is not { } current
                        || (
                            current.GetProviderId(CatalogProviderId) is { Length: > 0 } owner
                            && catalogs.Contains(owner)
                        )
                    )
                    {
                        return Task.CompletedTask;
                    }

                    current.SetProviderId(CatalogProviderId, catalog);
                    persistence.SaveItems([current], CancellationToken.None);
                    libraryManager.RegisterItem(current);
                    claimed = true;
                    return Task.CompletedTask;
                },
                ct
            )
            .ConfigureAwait(false);

        return claimed;
    }

    /// <summary>The movies and series that are a catalog's own, in whatever folder they are.</summary>
    public IEnumerable<BaseItem> GetCatalogItems(string catalog) =>
        libraryManager
            .LoadInBatches(
                libraryManager.GetItemIds(
                    new InternalItemsQuery
                    {
                        IncludeItemTypes = [BaseItemKind.Movie, BaseItemKind.Series],
                        HasAnyProviderId = new Dictionary<string, string>
                        {
                            { CatalogProviderId, catalog },
                        },
                        Recursive = true,
                        ExcludeTags = [StreamTag],
                        GroupByPresentationUniqueKey = false,
                        CollapseBoxSetItems = false,
                        // skip filter marker
                        IsDeadPerson = true,
                    }
                )
            )
            .SelectMany(batch => batch);

    /// <summary>
    /// Moves a Gelato movie or series into <paramref name="target"/>, with what has to stay in the
    /// same library as it: a series' seasons, episodes and their stream rows, a movie's stream rows.
    /// </summary>
    /// <remarks>
    /// Only the parent changes. The id is the hash of the gelato:// path, so the item keeps its id
    /// and with it the watch state, favourites and collection membership. Jellyfin works out an
    /// item's library (TopParentId, ancestors) from the parent chain when it is saved, so the
    /// item is saved first and registered, then everything below it is saved again. A stream row
    /// that stayed behind would be listed as a movie of its own: Jellyfin only hides a version
    /// that is in the same library as its primary.
    /// </remarks>
    /// <returns>Whether the item was moved: false when it is in the folder already or is gone.</returns>
    public async Task<bool> MoveToFolderAsync(BaseItem item, Folder target, CancellationToken ct)
    {
        var moved = false;

        // Queued behind a stream sync or deletion of the same item, and working on the item as it
        // is then: the copy the caller found may be older than what a sync has saved since.
        await RunExclusiveAsync(
                item.Id,
                _ =>
                {
                    if (libraryManager.GetItemById(item.Id) is not { } current)
                        return Task.CompletedTask;
                    if (current.ParentId == target.Id)
                        return Task.CompletedTask;

                    // A move that has started is finished: a cancelled import (the task
                    // started again while it ran) between the two saves would leave the
                    // item in the new library and its seasons, episodes or stream rows in
                    // the old one, and the check above would never look at it again.
                    ct.ThrowIfCancellationRequested();

                    // In a folder again, whoever put it there.
                    current.ProviderIds?.Remove(ParkedProviderId);

                    if (current is Video video)
                    {
                        var rows = GetStreamRows(video);
                        video.SetParent(target);
                        persistence.SaveItems([video], CancellationToken.None);
                        libraryManager.RegisterItem(video);
                        foreach (var row in rows)
                        {
                            row.SetParent(target);
                        }
                        persistence.SaveItems(rows, CancellationToken.None);
                        foreach (var row in rows)
                        {
                            libraryManager.RegisterItem(row);
                        }
                    }
                    else
                    {
                        current.SetParent(target);
                        persistence.SaveItems([current], CancellationToken.None);
                        libraryManager.RegisterItem(current);

                        var descendants = repo.GetItemList(
                                new InternalItemsQuery
                                {
                                    AncestorIds = [current.Id],
                                    Recursive = true,
                                    IsDeadPerson = true,
                                    // Stream rows are alternate versions, which queries leave
                                    // out by default.
                                    IncludeOwnedItems = true,
                                }
                            )
                            .ToList();
                        persistence.SaveItems(descendants, CancellationToken.None);
                    }

                    moved = true;
                    return Task.CompletedTask;
                },
                ct
            )
            .ConfigureAwait(false);

        if (moved)
        {
            _log.LogInformation(
                "Moved {Kind} {Name} ({Id}) into {Folder}",
                item.GetBaseItemKind(),
                item.Name,
                item.Id,
                target.Path
            );
        }

        return moved;
    }

    /// <summary>
    /// The provider id on a Gelato movie or series that is in no folder: the folder it was in
    /// was removed and no other one takes it. <see cref="AdoptParkedAsync"/> finds it by this.
    /// </summary>
    public const string ParkedProviderId = "GelatoParked";

    /// <summary>What a library is made of: the library itself and the folders it lists.</summary>
    private static readonly BaseItemKind[] LibraryFolderKinds =
    [
        BaseItemKind.Folder,
        BaseItemKind.CollectionFolder,
        BaseItemKind.AggregateFolder,
        BaseItemKind.UserRootFolder,
    ];

    /// <summary>
    /// Takes Gelato's movies and series out of a deletion that removes the library folder they
    /// are in, and returns the ids that are still to be deleted.
    /// </summary>
    /// <remarks>
    /// The last moment to keep them, for a folder Jellyfin drops on its own: a scan that does not
    /// find it in the library any more. Jellyfin has deleted the items' image folders by then
    /// (<see cref="MoveOutOf"/> has them fetched again); a removal through the API is caught
    /// before that, by <see cref="Filters.LibraryStructureFilter"/>. A deletion that names no
    /// library folder is somebody deleting items, and is left alone.
    /// </remarks>
    public IReadOnlyList<Guid> RescueFromRemovedFolders(IReadOnlyList<Guid> ids)
    {
        var removed = repo.GetItemList(
            new InternalItemsQuery
            {
                ItemIds = [.. ids],
                IncludeItemTypes = LibraryFolderKinds,
                IsDeadPerson = true,
            }
        );
        if (removed.Count == 0)
            return ids;

        var kept = MoveOutOf(removed);
        return kept.Count == 0 ? ids : [.. ids.Where(id => !kept.Contains(id))];
    }

    /// <summary>
    /// The folder item of a library location, without making the folder Gelato's.
    /// </summary>
    public Folder? FindLibraryFolder(string path) =>
        string.IsNullOrWhiteSpace(path)
            ? null
            : repo.GetItemList(new InternalItemsQuery { IsDeadPerson = true, Path = path })
                .OfType<Folder>()
                .FirstOrDefault(f => f.GetBaseItemKind() == BaseItemKind.Folder);

    /// <summary>
    /// Moves Gelato's movies and series out of libraries or library folders that are about to
    /// go, with their seasons, episodes and stream rows.
    /// </summary>
    /// <remarks>
    /// Jellyfin deletes a folder that is no longer in a library, or a library that is gone, with
    /// everything below it: a scan finds the files again when the folder comes back. Gelato's
    /// items have no files, so removing its folder from a library or renaming the library
    /// deleted every one of them for good. They go to the configured movie or series
    /// folder when that one stays, and are parked without a folder otherwise, until
    /// <see cref="AdoptParkedAsync"/> finds a folder for them. The id is the hash of the
    /// gelato:// path, so watch state, favourites and collections stay with the item.
    /// </remarks>
    /// <param name="delete">
    /// Deletes them instead: somebody deleted the library, and means it. Jellyfin would do it
    /// itself, but only gets to the library's folder in the scan after, where nothing tells
    /// a deleted library's folder from one that was lost. The watch state is parked as
    /// Jellyfin parks it, and comes back with the title.
    /// </param>
    /// <returns>The ids of everything that was moved out.</returns>
    public HashSet<Guid> MoveOutOf(IReadOnlyList<BaseItem> folders, bool delete = false)
    {
        var kept = new HashSet<Guid>();
        if (folders.Count == 0)
            return kept;

        // One pass at a time, this one or an adoption: Jellyfin can report a folder leaving
        // twice, and a pass that runs while the adoption moves the items back parks some of
        // them again after it, or works on items the other one is changing.
        _folderPasses.Wait();
        try
        {
            var folderIds = folders.Select(f => f.Id).ToArray();
            var below = repo.GetItemList(
                new InternalItemsQuery
                {
                    AncestorIds = folderIds,
                    OrderBy = LibraryLoads.SeparateQueries,
                    IncludeItemTypes =
                    [
                        BaseItemKind.Movie,
                        BaseItemKind.Series,
                        BaseItemKind.Folder,
                    ],
                    Recursive = true,
                    GroupByPresentationUniqueKey = false,
                    CollapseBoxSetItems = false,
                    IsDeadPerson = true,
                    // Stream rows are alternate versions, which queries leave out by default.
                    IncludeOwnedItems = true,
                }
            );

            var roots = below
                .Where(i =>
                    i is Movie or Series
                    && !i.IsStreamRow()
                    && i.Path.IsGelatoUri()
                )
                .Select(i => libraryManager.GetItemById(i.Id) ?? i)
                .ToList();
            if (roots.Count == 0)
                return kept;

            // A folder below a removed one goes with it and takes nothing. Neither do the
            // folders of a library that goes: those are not below it as the items are.
            var gone = below.Where(i => i is not Video and not Series).Select(i => i.Id).ToHashSet();
            gone.UnionWith(folderIds);
            var gonePaths = folders
                .OfType<CollectionFolder>()
                .SelectMany(c => c.PhysicalLocations)
                .ToList();

            var rootIds = roots.Select(r => r.Id).ToHashSet();
            var stremioIds = roots
                .OfType<Movie>()
                .Select(m => m.GetProviderId("Stremio"))
                .Where(id => !string.IsNullOrWhiteSpace(id))
                .ToHashSet(StringComparer.Ordinal);
            // A movie's stream rows are in its folder, not below the movie: the linked ones, and
            // rows of its title that nothing has linked yet.
            var rows = below
                .OfType<Movie>()
                .Where(v =>
                    v.IsStreamRow()
                    && (
                        v.PrimaryVersionId is { } primary
                            ? rootIds.Contains(primary)
                            : stremioIds.Contains(v.GetProviderId("Stremio") ?? "")
                    )
                )
                .ToList();

            var seriesIds = roots.OfType<Series>().Select(s => s.Id).ToArray();
            if (delete)
            {
                // What hangs off an item first: Jellyfin makes a version the movie when the
                // movie goes before it.
                var descendants =
                    seriesIds.Length == 0
                        ? []
                        : repo.GetItemList(
                            new InternalItemsQuery
                            {
                                AncestorIds = seriesIds,
                                OrderBy = LibraryLoads.SeparateQueries,
                                Recursive = true,
                                IsDeadPerson = true,
                                IncludeOwnedItems = true,
                            }
                        );
                List<BaseItem> doomed =
                [
                    .. rows,
                    .. descendants.OrderBy(d => d is Folder),
                    .. roots,
                ];
                foreach (var batch in doomed.Chunk(250))
                {
                    libraryManager.DeleteItemsUnsafeFast(batch);
                }

                _log.LogWarning(
                    "Library {Folder} is deleted: {Movies} movie(s) and {Series} series of Gelato go with it",
                    string.Join(", ", folders.Select(f => f.Name)),
                    roots.Count - seriesIds.Length,
                    seriesIds.Length
                );
                return [.. doomed.Select(d => d.Id)];
            }

            var cfg = GelatoPlugin.Instance!.Configuration;
            var movieFolder = RescueFolder(
                () => TryGetMovieFolder(cfg),
                BaseItemKind.Movie,
                gone,
                gonePaths
            );
            var seriesFolder = RescueFolder(
                () => TryGetSeriesFolder(cfg),
                BaseItemKind.Series,
                gone,
                gonePaths
            );

            foreach (var root in roots)
            {
                var target = root is Series ? seriesFolder : movieFolder;
                root.SetParent(target);
                if (target is null)
                    root.SetProviderId(ParkedProviderId, "1");
                else
                    root.ProviderIds?.Remove(ParkedProviderId);
            }

            // Jellyfin works out an item's library from the parent chain when it is saved, so
            // the movies and series are saved and registered first, then what hangs off them.
            persistence.SaveItems(roots, CancellationToken.None);
            foreach (var root in roots)
            {
                libraryManager.RegisterItem(root);
            }
            kept.UnionWith(rootIds);

            foreach (var row in rows)
            {
                row.SetParent(movieFolder);
            }
            if (rows.Count > 0)
            {
                persistence.SaveItems(rows, CancellationToken.None);
                foreach (var row in rows)
                {
                    libraryManager.RegisterItem(row);
                }
                kept.UnionWith(rows.Select(r => r.Id));
            }

            if (seriesIds.Length > 0)
            {
                var descendants = repo.GetItemList(
                    new InternalItemsQuery
                    {
                        AncestorIds = seriesIds,
                        OrderBy = LibraryLoads.SeparateQueries,
                        Recursive = true,
                        IsDeadPerson = true,
                        IncludeOwnedItems = true,
                    }
                );
                persistence.SaveItems(descendants, CancellationToken.None);
                kept.UnionWith(descendants.Select(d => d.Id));
            }

            var parked = roots.Count(r => r.ParentId == Guid.Empty);
            _log.LogWarning(
                "{Folder} is leaving the library: kept {Movies} movie(s) and {Series} series of Gelato, {Moved} moved to the configured folder, {Parked} without a folder until Gelato has one in a library again",
                string.Join(", ", folders.Select(f => f.Path ?? f.Name)),
                roots.Count - seriesIds.Length,
                seriesIds.Length,
                roots.Count - parked,
                parked
            );

            // Jellyfin deletes an item's image folder before it deletes the item. Where that
            // has happened, the refresh drops the images that are gone and fetches them again.
            var bare = roots
                .Where(r => r.ImageInfos.Any(i => i.IsLocalFile && !File.Exists(i.Path)))
                .ToList();
            foreach (var root in bare)
            {
                provider.QueueRefresh(
                    root.Id,
                    new MetadataRefreshOptions(directoryService)
                    {
                        MetadataRefreshMode = MetadataRefreshMode.Default,
                        ImageRefreshMode = MetadataRefreshMode.Default,
                    },
                    RefreshPriority.Low
                );
            }
            if (bare.Count > 0)
            {
                _log.LogWarning(
                    "The images of {Count} of them were deleted with the folder and are fetched again",
                    bare.Count
                );
            }
        }
        catch (Exception ex)
        {
            // Never in the way of the removal: what was not saved elsewhere goes as before.
            _log.LogError(ex, "Could not keep Gelato's items out of a library folder's removal");
        }
        finally
        {
            _folderPasses.Release();
        }

        return kept;
    }

    /// <summary>
    /// The configured folder for a kind, when it is not among the removed ones and its library
    /// takes the kind.
    /// </summary>
    private Folder? RescueFolder(
        Func<Folder?> lookup,
        BaseItemKind kind,
        HashSet<Guid> gone,
        IReadOnlyList<string> gonePaths
    )
    {
        try
        {
            // The lookup is memoized: the folder has to be an item still. And a folder that
            // was taken out of its library stays an item until the next scan deletes it.
            return
                lookup() is { } folder
                && !gone.Contains(folder.Id)
                && !gonePaths.Any(p => SamePath(p, folder.Path))
                && libraryManager.GetItemById(folder.Id) is Folder current
                && libraryManager
                    .GetVirtualFolders()
                    .Any(v => v.Locations.Any(l => SamePath(l, current.Path)))
                && FolderTakes(current, kind)
                ? current
                : null;
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "Could not look up the {Kind} folder", kind);
            return null;
        }
    }

    /// <summary>Taken by <see cref="MoveOutOf"/> and <see cref="AdoptParkedAsync"/>.</summary>
    private readonly SemaphoreSlim _folderPasses = new(1, 1);
    private readonly Lock _adoptSoonLock = new();
    private CancellationTokenSource? _adoptSoon;

    /// <summary>
    /// <see cref="AdoptParkedAsync"/> in a moment, once for everything that asks until then:
    /// libraries and folders become items one after the other, and the one that takes the
    /// items can be the last.
    /// </summary>
    public void AdoptParkedSoon()
    {
        CancellationTokenSource soon;
        lock (_adoptSoonLock)
        {
            _adoptSoon?.Cancel();
            _adoptSoon = soon = new CancellationTokenSource();
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(2), soon.Token).ConfigureAwait(false);
                await AdoptParkedAsync(CancellationToken.None).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                _log.LogWarning(ex, "Could not put Gelato's items without a folder into one");
            }
        });
    }

    /// <summary>
    /// Puts the movies and series <see cref="RescueFromRemovedFolders"/> left without a folder
    /// into the configured movie or series folder, once that is in a library.
    /// </summary>
    /// <returns>How many items got a folder.</returns>
    public async Task<int> AdoptParkedAsync(CancellationToken ct)
    {
        // One at a time, and not while a folder leaves: a library scan, a new folder and a saved
        // configuration can all ask.
        await _folderPasses.WaitAsync(ct).ConfigureAwait(false);

        var adopted = 0;
        try
        {
            var parked = libraryManager.GetItemList(
                new InternalItemsQuery
                {
                    IncludeItemTypes = [BaseItemKind.Movie, BaseItemKind.Series],
                    HasAnyProviderId = new Dictionary<string, string> { { ParkedProviderId, "1" } },
                    OrderBy = LibraryLoads.SeparateQueries,
                    Recursive = true,
                    GroupByPresentationUniqueKey = false,
                    CollapseBoxSetItems = false,
                    // skip filter marker
                    IsDeadPerson = true,
                }
            );
            if (parked.Count == 0)
                return 0;

            var cfg = GelatoPlugin.Instance!.Configuration;
            // The lookup is memoized, misses too, and the folder may be seconds old.
            cache.Remove(GelatoCache.Folders, $"rootfolder:{cfg.MoviePath}");
            cache.Remove(GelatoCache.Folders, $"rootfolder:{cfg.SeriesPath}");
            var movieFolder = RescueFolder(
                () => TryGetMovieFolder(cfg),
                BaseItemKind.Movie,
                [],
                []
            );
            var seriesFolder = RescueFolder(
                () => TryGetSeriesFolder(cfg),
                BaseItemKind.Series,
                [],
                []
            );

            foreach (var item in parked)
            {
                var target = item is Series ? seriesFolder : movieFolder;
                if (target is null)
                    continue;

                if (await MoveToFolderAsync(item, target, ct).ConfigureAwait(false))
                    adopted++;
            }

            if (adopted > 0)
            {
                _log.LogInformation(
                    "{Adopted} of {Parked} Gelato item(s) without a folder are in a library again",
                    adopted,
                    parked.Count
                );
            }
        }
        finally
        {
            _folderPasses.Release();
        }

        return adopted;
    }

    // GetConfig asks for the root folders on every request, so the lookup is memoized.
    // The window is deliberately short: libraries can be added, moved or removed at any
    // time, and the answer must not be pinned for the lifetime of the process.
    private static readonly TimeSpan FolderCacheTtl = TimeSpan.FromSeconds(10);

    private Folder? TryGetFolder(string path, bool seedRequired = true)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return null;
        }

        var key = $"rootfolder:{path}";
        if (cache.TryGet(GelatoCache.Folders, key, out Folder? cached))
        {
            return cached;
        }

        try
        {
            SeedFolder(path);
        }
        catch (Exception ex) when (!seedRequired)
        {
            // Said once in a while, not on every lookup: the lookup runs for every request.
            var warned = $"seedfailed:{path}";
            if (!cache.Contains(GelatoCache.Folders, warned))
            {
                cache.Set(GelatoCache.Folders, warned, true, TimeSpan.FromMinutes(10));
                _log.LogWarning(ex, "Could not write the seed file into {Path}", path);
            }
        }

        var folder = repo.GetItemList(new InternalItemsQuery { IsDeadPerson = true, Path = path })
            .OfType<Folder>()
            .FirstOrDefault();

        // Misses are cached too, so a configured-but-not-yet-added library does not cost
        // a directory probe and a query on every request while it is being set up.
        cache.Set(GelatoCache.Folders, key, folder, FolderCacheTtl);
        return folder;
    }

    private BaseItem? Exist(StremioMeta meta, User? user = null, Folder? copyInto = null)
    {
        var item = IntoBaseItem(meta);
        if (item?.ProviderIds is { Count: > 0 })
            return FindExistingItem(item, user, copyInto) ?? FindOutsideDefaultFolders(item);
        _log.LogWarning("Gelato: Missing provider ids, skipping");
        return null;
    }

    /// <summary>
    /// The library item the title already is, which an insert answers with instead of adding it.
    /// </summary>
    /// <param name="copyInto">
    /// The Gelato folder a copy of the title is asked for (a search inside its library found it):
    /// a file the user has in another library does not count then. A Gelato item does, wherever it
    /// is: its id is the title's, so there cannot be a second one.
    /// </param>
    public BaseItem? FindExistingItem(BaseItem item, User? user = null, Folder? copyInto = null)
    {
        var query = new InternalItemsQuery
        {
            IncludeItemTypes = [item.GetBaseItemKind()],
            HasAnyProviderId = item.ProviderIds,
            Recursive = true,
            ExcludeTags = [StreamTag],
            User = user,
            IsDeadPerson = true, // skip filter marker
        };

        // Ids first, which keeps the order: an import looks up several titles at a time, and one
        // with hundreds of versions takes a gigabyte in Jellyfin's joined query.
        return libraryManager
            .LoadByIds(libraryManager.GetItemIds(query))
            .FirstOrDefault(x =>
            {
                return x switch
                {
                    null => false,
                    // Another plugin's channel item has the title's ids, and is no copy of it.
                    _ when x.IsChannelItem() => false,
                    _ when copyInto is not null && !x.HasStremioId() && !SharesLibrary(copyInto, x) =>
                        false,
                    Video v => !v.IsStremioNonPrimary(),
                    _ => true,
                };
            });
    }

    /// <summary>
    /// Inserts metadata into the library. Skip if it already exists.
    /// </summary>
    /// <param name="copy">
    /// The title goes into <paramref name="parent"/> even when the user has it as a file in another
    /// library: a search inside the Gelato library asked for it there.
    /// </param>
    /// <param name="savePeople">
    /// The people are saved before this returns, not only by the metadata refresh: the page of a
    /// title opened from search shows its cast on the first load.
    /// </param>
    /// <param name="pending">
    /// The title was opened, not played: it may stay out of the library's listings for now
    /// (<see cref="PendingSearchTitles.Add"/>).
    /// </param>
    public async Task<(BaseItem? Item, bool Created)> InsertMeta(
        Folder parent,
        StremioMeta meta,
        User? user,
        bool allowRemoteRefresh,
        bool refreshItem,
        bool queueRefreshItem,
        CancellationToken ct,
        bool copy = false,
        bool savePeople = false,
        bool pending = false,
        Timing? timing = null
    )
    {
        var mediaType = meta.Type;
        BaseItem? existing;
        var copyInto = copy ? parent : null;

        if (mediaType is not (StremioMediaType.Movie or StremioMediaType.Series))
        {
            _log.LogWarning("type {Type} is not valid, skipping", mediaType);
            return (null, false);
        }
        _log.LogDebug("inserting  {Name}", meta.Name);
        var baseItemKind = mediaType.ToBaseItem();
        var cfg = GelatoPlugin.Instance!.GetConfig(user?.Id ?? Guid.Empty);

        // load in full metadata if needed.
        if (
            allowRemoteRefresh
            && (
                meta.ImdbId is null
                || (
                    baseItemKind == BaseItemKind.Series
                    && (meta.Videos is null || meta.Videos.Count == 0)
                )
            )
        )
        {
            // do a precheck as loading metadata is expensive
            existing = Exist(meta, user, copyInto);

            if (existing is not null)
            {
                _log.LogDebug(
                    "found existing {Kind}: {Id} for {Name}",
                    existing.GetBaseItemKind(),
                    existing.Id,
                    existing.Name
                );
                return (existing, false);
            }

            var lookupId = meta.ImdbId ?? meta.Id;
            meta = await cfg.Stremio!.GetMetaAsync(meta).ConfigureAwait(false);

            if (meta is null)
            {
                _log.LogWarning(
                    "InsertMeta: no aio meta found for {Id} {Type}, maybe try aiometadata as meta addon.",
                    lookupId,
                    mediaType
                );
                return (null, false);
            }

            mediaType = meta.Type;
        }

        if (!meta.IsValid())
        {
            _log.LogWarning(
                "meta for {Id} is not valid {Name} , skipping",
                meta.Id,
                meta.GetName()
            );
            return (null, false);
        }

        if (mediaType is not (StremioMediaType.Movie or StremioMediaType.Series))
        {
            _log.LogWarning("type {Type} is not valid after refresh, skipping", mediaType);
            return (null, false);
        }

        existing = Exist(meta, user, copyInto);

        if (existing is not null)
        {
            _log.LogDebug(
                "found existing {Kind}: {Id} for {Name}",
                existing.GetBaseItemKind(),
                existing.Id,
                existing.Name
            );
            return (existing, false);
        }

        await EnrichMetaAsync(meta, ct).ConfigureAwait(false);

        if (IntoBaseItem(meta) is not { } baseItem)
        {
            _log.LogWarning("failed to convert meta into base item for {Name}", meta.Name);
            return (null, false);
        }

        if (mediaType == StremioMediaType.Movie)
        {
            baseItem = await SaveItemAsync(baseItem, parent, ct).ConfigureAwait(false);
            if (baseItem is null)
            {
                _log.LogWarning("InsertMeta: failed to create baseItem");
                return (null, false);
            }

            await baseItem
                .UpdateToRepositoryAsync(ItemUpdateType.MetadataEdit, CancellationToken.None)
                .ConfigureAwait(false);
        }
        else
        {
            baseItem = await SyncSeriesTreesAsync(cfg, meta, ct, root: parent, timing: timing)
                .ConfigureAwait(false);
        }

        if (baseItem is null)
        {
            _log.LogWarning("InsertMeta: failed to create {Type} for {Name}", mediaType, meta.Name);
            return (null, false);
        }

        // Before the refresh starts: it saves the same people again, from the same meta. Only
        // where the library the title went into lets Gelato's metadata provider run for this
        // type: elsewhere the refresh would replace them with another provider's.
        if (savePeople && IsGelatoMetadataEnabled(parent, baseItem))
            await SavePeopleAsync(baseItem, meta, ct).ConfigureAwait(false);

        // After the watch state is back, which keeps a title from being marked, and before the
        // refresh starts: the mark is a save, and waited for the refresh's own ones.
        if (pending)
            pendingTitles.Add(baseItem);

        if (refreshItem)
        {
            var options = new MetadataRefreshOptions(new DirectoryService(fileSystem))
            {
                MetadataRefreshMode = MetadataRefreshMode.FullRefresh,
                ImageRefreshMode = MetadataRefreshMode.FullRefresh,
                ReplaceAllImages = false,
                ReplaceAllMetadata = false,
                ForceSave = true,
            };

            if (queueRefreshItem)
            {
                provider.QueueRefresh(baseItem.Id, options, RefreshPriority.High);
            }
            else
            {
                StartInsertRefresh(baseItem, options, ct);
            }
        }
        _log.LogDebug("inserted new {Kind}: {Name}", baseItem.GetBaseItemKind(), baseItem.Name);
        return (baseItem, true);
    }

    /// <summary>
    /// Whether the library of <paramref name="folder"/> runs Gelato's metadata provider for the type
    /// of <paramref name="item"/>, by the rule Jellyfin's refresh decides it with: a library whose
    /// settings were never saved runs it, unless the server's settings turn it off. An insert passes
    /// the folder it put the item in: with several libraries of a type, each has its own.
    /// </summary>
    public bool IsGelatoMetadataEnabled(Folder folder, BaseItem item)
    {
        var typeOptions = libraryManager
            .GetLibraryOptions(folder)
            ?.GetTypeOptions(item.GetType().Name);
        return baseItemManager.IsMetadataFetcherEnabled(item, typeOptions, "Gelato");
    }

    private async Task SavePeopleAsync(BaseItem item, StremioMeta meta, CancellationToken ct)
    {
        var people = MetaPeople.From(meta);
        if (people.Count == 0)
            return;

        var sw = Stopwatch.StartNew();
        await libraryManager.UpdatePeopleAsync(item, people, ct).ConfigureAwait(false);
        _log.LogDebug(
            "saved {Count} people of {Name} in {Ms} ms",
            people.Count,
            item.Name,
            sw.ElapsedMilliseconds
        );
    }

    /// <summary>
    /// The metadata refreshes of titles just put into the library, by item. The answer goes out
    /// before the refresh ends, and the refresh saves the item (a series its tree) again: a
    /// deletion that landed in between was undone, the movie written back without its stream rows
    /// or folder, a series half-built.
    /// </summary>
    private readonly ConcurrentDictionary<
        Guid,
        (Task Task, CancellationTokenSource Cts)
    > _insertRefreshes = new();

    private void StartInsertRefresh(
        BaseItem item,
        MetadataRefreshOptions options,
        CancellationToken ct
    ) =>
        TrackInsertRefresh(
            item,
            async token =>
            {
                await provider.RefreshFullItem(item, options, token).ConfigureAwait(false);
                // The title's page syncs its streams meanwhile, and the refresh can have saved the
                // mark back that the sync took off.
                pendingTitles.ReleaseWithStreams(item.Id);
            },
            ct
        );

    /// <summary>
    /// Runs the refresh of a title just put into the library where a deletion of the title stops
    /// it (<see cref="StopInsertRefreshAsync"/>).
    /// </summary>
    private void TrackInsertRefresh(
        BaseItem item,
        Func<CancellationToken, Task> refresh,
        CancellationToken ct
    )
    {
        var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var task = Task.Run(() => refresh(cts.Token), CancellationToken.None);
        var entry = (task, cts);
        _insertRefreshes[item.Id] = entry;
        _ = task.ContinueWith(
            t =>
            {
                _insertRefreshes.TryRemove(KeyValuePair.Create(item.Id, entry));
                cts.Dispose();
                if (t.Exception is { } ex && !cts.IsCancellationRequested)
                    _log.LogWarning(ex.GetBaseException(), "refresh of {Name} failed", item.Name);
            },
            TaskScheduler.Default
        );
    }

    /// <summary>
    /// Ends the refresh the insert of <paramref name="itemId"/> started, if it still runs, and
    /// waits for it: the item is then deleted after its last save, not before.
    /// </summary>
    public async Task StopInsertRefreshAsync(Guid itemId)
    {
        if (!_insertRefreshes.TryGetValue(itemId, out var refresh))
            return;

        try
        {
            refresh.Cts.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // Ended in the meantime.
        }

        try
        {
            await refresh.Task.ConfigureAwait(false);
        }
        catch (Exception)
        {
            // Cancelled, or failed and logged by StartInsertRefresh.
        }
    }

    /// <summary>
    /// A played write on a series reaches its episodes, and it only has the ones that exist while it
    /// runs: a series materialized by that very write is still growing, because the metadata refresh
    /// is what brings the episodes the first pass did not have. Waiting for that refresh inside the
    /// request took up to a minute on a long series, so the answer goes out first and the state is
    /// applied again here, once the tree is complete. This runs the refresh the insert would have
    /// queued, so the item is refreshed once either way.
    /// </summary>
    /// <remarks>
    /// A deletion stops it as it stops the insert's own refresh: run on after the deletion, it put
    /// the series' seasons back into the library's cache, and opening the title again from search
    /// answered 500.
    /// </remarks>
    public void RefreshAndReapplyPlayedState(BaseItem item, User user, bool played)
    {
        var options = new MetadataRefreshOptions(new DirectoryService(fileSystem))
        {
            MetadataRefreshMode = MetadataRefreshMode.FullRefresh,
            ImageRefreshMode = MetadataRefreshMode.FullRefresh,
            ReplaceAllImages = false,
            ReplaceAllMetadata = false,
            ForceSave = true,
        };
        TrackInsertRefresh(
            item,
            async ct =>
            {
                await provider.RefreshFullItem(item, options, ct).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();

                var refreshed = libraryManager.GetItemById(item.Id) ?? item;
                if (played)
                {
                    refreshed.MarkPlayed(user, DateTime.UtcNow, true);
                }
                else
                {
                    refreshed.MarkUnplayed(user);
                }

                _log.LogDebug(
                    "played={Played} applied again to {Name} now that its tree is complete",
                    played,
                    refreshed.Name
                );
            },
            CancellationToken.None
        );
    }

    private IEnumerable<BaseItem> FindByProviderIds(
        Dictionary<string, string> providerIds,
        BaseItemKind kind,
        Folder parent
    )
    {
        var q = new InternalItemsQuery
        {
            IncludeItemTypes = [kind],
            Recursive = true,
            ParentId = parent.Id,
            HasAnyProviderId = providerIds
                .Where(kvp =>
                    kvp.Key is nameof(MetadataProvider.Tmdb) or nameof(MetadataProvider.Tvdb)
                    || kvp.Key == nameof(MetadataProvider.TvRage)
                    || kvp.Key == "Stremio"
                    || kvp.Key == nameof(MetadataProvider.Imdb)
                )
                .ToDictionary(),
            GroupByPresentationUniqueKey = false,
            GroupBySeriesPresentationUniqueKey = false,
            CollapseBoxSetItems = false,
            // skip filter marker
            IsDeadPerson = true,
        };

        foreach (var item in libraryManager.GetItemList(q))
        {
            yield return item;
        }
    }

    private BaseItem? GetByProviderIds(
        Dictionary<string, string> providerIds,
        BaseItemKind kind,
        Folder parent
    )
    {
        return FindByProviderIds(providerIds, kind, parent).FirstOrDefault();
    }

    /// <summary>
    /// The Gelato series the tree sync works on: the one in <paramref name="root"/>, else the one a
    /// catalog has or had in a folder of its own.
    /// </summary>
    /// <remarks>
    /// The tree sync runs for the series folder, also for a series a catalog moved out of it.
    /// Creating that series would not add one: the id is the hash of its path, so it would overwrite
    /// the row, put the series back into the series folder and leave its seasons and episodes in the
    /// library they were in. A catalog that is gone from the configuration still has its items in
    /// its folder, so the series is looked up by id and not only in the folders of today's catalogs.
    /// </remarks>
    private BaseItem? FindGelatoSeries(Series series, Folder root)
    {
        return GetByProviderIds(series.ProviderIds, BaseItemKind.Series, root)
            ?? FindOutsideDefaultFolders(series)
            ?? GetCatalogFolders(GelatoPlugin.Instance!.Configuration)
                .Where(f => f.Id != root.Id)
                .Select(f => GetByProviderIds(series.ProviderIds, BaseItemKind.Series, f))
                .FirstOrDefault(s => s is not null && s.HasStremioId() && !s.IsFileProtocol);
    }

    /// <summary>
    /// One writer per movie/episode for its stream rows: a sync and a deletion of the same item
    /// must not interleave. A sync that finishes after the item was deleted would save the rows
    /// again and, when it links them, the item itself.
    /// </summary>
    private readonly KeyLock _itemWrites = new();

    /// <summary>
    /// Runs <paramref name="action"/> as the only writer of the given movie/episode's stream rows,
    /// queued behind a running sync or deletion of the same item.
    /// </summary>
    public Task RunExclusiveAsync(
        Guid itemId,
        Func<CancellationToken, Task> action,
        CancellationToken ct
    ) => _itemWrites.RunQueuedAsync(itemId, action, ct);

    /// <summary>
    /// Asks for what the first stream sync of a movie waits for, the addon's streams and
    /// RemuxDB's versions, while the movie is still a search result that is being put into the
    /// library. <see cref="SyncStreams"/> then takes both answers instead of asking.
    /// </summary>
    /// <remarks>
    /// Opening a movie from search asked the addon for the meta (2.0 to 2.5 s for a title's
    /// first request) and, once the item was saved, for the streams (0.6 to 1.5 s), one after
    /// the other. Only for a result that carries the id the sync will ask with: a movie is
    /// synced under its IMDb id, and a result that has none (a <c>tmdb:</c> id alone) gets it
    /// from the meta. A sync that asks with another id after all finds nothing to take and asks
    /// for itself; the answer started here is dropped after 30 seconds.
    /// </remarks>
    public void StartStreamSyncAhead(StremioMeta result, Guid userId)
    {
        if (result.Type != StremioMediaType.Movie)
            return;

        // The id IntoBaseItem files as the movie's IMDb id, which StremioUri.FromBaseItem
        // prefers.
        var id = !string.IsNullOrWhiteSpace(result.ImdbId) ? result.ImdbId : result.Id;
        if (
            string.IsNullOrWhiteSpace(id)
            || !id.StartsWith("tt", StringComparison.OrdinalIgnoreCase)
            || GelatoPlugin.Instance!.GetConfig(userId).Stremio is not { } stremio
        )
            return;

        var uri = new StremioUri(StremioMediaType.Movie, id);
        stremio.StartStreamsAhead(uri);
        remuxDb.LookupAhead(uri.ExternalId);
    }

    /// <summary>
    /// Load streams and inserts them into the database keeping original
    /// sorting. We make sure to keep a one stable version based on primaryversionid
    /// </summary>
    /// <returns></returns>
    public async Task<int> SyncStreams(
        BaseItem item,
        Guid userId,
        CancellationToken ct,
        bool waitedFor = false
    )
    {
        var count = 0;
        await RunExclusiveAsync(
                item.Id,
                async token =>
                {
                    var timing = timings.Start(TimedOperation.Streams, waitedFor);
                    try
                    {
                        count = await SyncStreamsCore(item, userId, waitedFor, timing, token)
                            .ConfigureAwait(false);
                    }
                    catch (Exception ex)
                    {
                        // The addon's answer is what fails.
                        if (timing[TimedPhase.Addon] == 0)
                            timing.Mark(TimedPhase.Addon);
                        timing.Failed(ex, token);
                        throw;
                    }
                },
                ct
            )
            .ConfigureAwait(false);

        // It has streams: a title opened from search that waited for some is in the library now.
        if (
            count > 0
            && GelatoPlugin.Instance!.Configuration.AddSearchTitles == AddSearchTitlesMode.WithStreams
        )
            pendingTitles.Release(item);

        return count;
    }

    /// <summary>
    /// How many versions of a movie or episode a user's streams make, the addon's first ones.
    /// Jellyfin loads and saves a title with all its versions, so each one makes its page, and
    /// every listing it is in, slower. <see cref="LimitVersions"/> keeps a few more.
    /// </summary>
    internal const int MaxVersions = 100;

    /// <summary>The titles <see cref="LimitVersions"/> has logged since the server started.</summary>
    private readonly ConcurrentDictionary<Guid, byte> _limited = new();

    /// <summary>
    /// Cuts the streams after the first <see cref="MaxVersions"/>, but for the ones playback goes
    /// on with: those a user is part way through, and the first of the binge group the episode
    /// follows when none before the cut is of it. A link listed twice is one row, so it counts once.
    /// </summary>
    private void LimitVersions(
        Video video,
        Guid userId,
        List<StremioStream> streams,
        IReadOnlyDictionary<Guid, Video> rows
    )
    {
        var seen = new HashSet<Guid>();
        var cut = streams.FindIndex(s => seen.Add(s.GetGuid()) && seen.Count > MaxVersions);
        if (cut < 0)
            return;

        if (_limited.TryAdd(video.Id, 0))
        {
            _log.LogInformation(
                "{Name}: the addon lists {Count} streams, the first {Limit} become versions",
                video.Name,
                streams.Count,
                MaxVersions
            );
        }

        var first = streams.Take(cut).Select(s => s.GetGuid()).ToHashSet();
        var rest = streams
            .Skip(cut)
            .Select(s => (Stream: s, Guid: s.GetGuid()))
            .Where(s => !first.Contains(s.Guid))
            .DistinctBy(s => s.Guid)
            .ToList();

        var resumed = idLookup.WithResumePoint(
            rest.Select(s => rows.GetValueOrDefault(s.Guid)?.Id).OfType<Guid>().ToList()
        );
        var followed =
            cache.TryGet(
                GelatoCache.BingeGroups,
                VersionOrder.BingeKey(userId, video.Id),
                out string? group
            )
            && group is not null
            && !streams.Take(cut).Any(s => s.BehaviorHints?.BingeGroup == group)
                ? rest.Find(s => s.Stream.BehaviorHints?.BingeGroup == group).Stream
                : null;

        streams.RemoveRange(cut, streams.Count - cut);
        streams.AddRange(
            rest.Where(s =>
                    ReferenceEquals(s.Stream, followed)
                    || (rows.TryGetValue(s.Guid, out var row) && resumed.Contains(row.Id))
                )
                .Select(s => s.Stream)
        );
    }

    private async Task<int> SyncStreamsCore(
        BaseItem item,
        Guid userId,
        bool waitedFor,
        Timing timing,
        CancellationToken ct
    )
    {
        _log.LogDebug($"SyncStreams for {item.Id}");
        if (item is not Video video)
        {
            _log.LogWarning(
                "SyncStreams: item is not a Video type, itemType={ItemType}",
                item.GetType().Name
            );
            return 0;
        }

        if (video.IsStremioNonPrimary())
        {
            _log.LogWarning("SyncStreams: item is a stream, skipping");
            return 0;
        }

        // A version merged into another item: the streams belong to that item.
        if (video.PrimaryVersionId is not null)
        {
            _log.LogDebug("SyncStreams: {Id} is a version of another item, skipping", video.Id);
            return 0;
        }

        var isEpisode = video is Episode;
        // The rows go next to the movie or episode, whoever syncs them: Jellyfin hides a version
        // only when it is in the same library as its primary. In the syncing user's own movie
        // folder, as they used to go, the rows of a movie from another folder were listed and
        // counted as movies of their own.
        var parent =
            video.GetParent() as Folder ?? (isEpisode ? null : TryGetMovieFolder(userId));
        if (parent is null)
        {
            _log.LogWarning("SyncStreams: no parent, skipping");
            return 0;
        }

        // A library folder that is removed moves its movies without waiting for their syncs, and the
        // addon can take seconds: the folder the movie is in by now, null when it waits for one.
        var knownParentId = video.ParentId;
        Folder? CurrentParent()
        {
            var current = libraryManager.GetItemById(video.Id) ?? video;
            return current.ParentId == knownParentId ? parent : current.GetParent() as Folder;
        }

        var uri = StremioUri.FromBaseItem(video);
        if (uri is null)
        {
            _log.LogError($"Unable to build Stremio URI for {video.Name}");
            return 0;
        }

        var streamProviderIds = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (providerId, value) in video.ProviderIds)
        {
            // The catalog has the movie, not its rows.
            if (providerId != CatalogProviderId)
                streamProviderIds[providerId] = value;
        }
        streamProviderIds["Stremio"] = uri.ExternalId;

        var cfg = GelatoPlugin.Instance!.GetConfig(userId);
        var stremio = cfg.Stremio;
        // Next to the addon's request: RemuxDB answers in well under a second, and gives up after
        // a few.
        var remuxDbLookup = remuxDb.LookupAsync(uri.ExternalId, waitedFor, ct);
        var streams = await stremio.GetStreamsAsync(uri).ConfigureAwait(false);
        timing.Mark(TimedPhase.Addon);

        // Filter valid streams
        var torrents = 0;
        var acceptable = streams
            .Select(s =>
            {
                if (s.IsInfo())
                {
                    _log.LogDebug("Info entry, no stream, skipping {StreamName}", s.Name);
                    return null;
                }

                s.UseStreamingServer(GelatoPlugin.Instance!.Configuration.StreamingServerUrl);

                // First: a torrent without a link is no invalid stream.
                if (s.IsTorrent() && !s.OnStreamingServer)
                {
                    torrents++;
                    _log.LogDebug($"P2P stream, skipping {s.Name}");
                    return null;
                }

                if (!s.IsValid())
                {
                    _log.LogWarning("Invalid stream, skipping {StreamName}", s.Name);
                    return null;
                }

                return s;
            })
            .Where(s => s is not null)
            .ToList();

        // A link the server must not fetch gets no row, so nothing probes, downloads or plays it.
        // Checked once per host, all hosts at once: a title's streams mostly share one or two.
        var hostChecks = acceptable
            .Select(s => StreamLinks.AsHttpUri(s!.Url))
            .OfType<Uri>()
            .DistinctBy(u => u.IdnHost, StringComparer.OrdinalIgnoreCase)
            .Select(async u => (u.IdnHost, Reason: await StreamHosts.BlockedAsync(u, ct).ConfigureAwait(false)));
        var blockedHosts = (await Task.WhenAll(hostChecks).ConfigureAwait(false)).ToDictionary(
            h => h.IdnHost,
            h => h.Reason,
            StringComparer.OrdinalIgnoreCase
        );
        acceptable.RemoveAll(s =>
        {
            if (
                StreamLinks.AsHttpUri(s!.Url) is not { } link
                || blockedHosts.GetValueOrDefault(link.IdnHost) is not { } reason
            )
            {
                return false;
            }

            _log.LogWarning(
                "Stream {StreamName} of {Item} skipped: {Url} is {Reason}",
                s.Name,
                video.Name,
                Redact.Url(s.Url),
                reason
            );
            return true;
        });

        timing.Mark(TimedPhase.Hosts);

        // Get existing streams. A movie's rows only by Stremio id: movies of a collection share
        // the TmdbCollection id, and the other movies' rows would be treated as stale below.
        // Episodes keep matching on all ids, which also finds rows synced under an older
        // Stremio id.
        // The ids first: Jellyfin's own provider id filter reads every episode of the library, which
        // took 0.6 s on one with 100,000 of them, on each sync.
        var existingIds = isEpisode
            ? idLookup.WithAnyProviderId(streamProviderIds)
            : idLookup.WithProviderId("Stremio", uri.ExternalId);
        var query = new InternalItemsQuery
        {
            ItemIds = existingIds,
            IncludeItemTypes = [isEpisode ? BaseItemKind.Episode : BaseItemKind.Movie],
            Recursive = true,
            IsDeadPerson = true,
            // Rows are alternate versions, which Jellyfin leaves out of queries by default.
            IncludeOwnedItems = true,
            //  IsVirtualItem = true,
        };

        // A row is a version of one movie/episode. The same title can exist more than once, e.g. a
        // local movie next to Gelato's, or per-user folders: each keeps rows of its own. Rows synced
        // before they were linked, or whose movie is gone, are taken over.
        // No ids is no filter to Jellyfin, which would answer with the whole library.
        var existingStreamItems = (existingIds.Length == 0 ? [] : repo.GetItemList(query))
            .OfType<Video>()
            .Where(v =>
                v.IsStremioNonPrimary()
                && (
                    v.PrimaryVersionId is not { } owner
                    || owner == video.Id
                    || libraryManager.GetItemById(owner) is null
                )
            )
            .ToList();

        // Rows synced before they were versions (an older Gelato, or a split): their watch state
        // moves to the movie/episode once they are adopted below.
        var legacyRows = existingStreamItems
            .Where(v => v.PrimaryVersionId is null)
            .Select(v => v.Id)
            .ToHashSet();

        // Match stream rows by persisted Gelato guid, not by volatile playback URL/path.
        var existingByGuid = new Dictionary<Guid, Video>();
        var duplicates = new List<Video>();
        foreach (var existingItem in existingStreamItems)
        {
            var existingGuid = existingItem.GelatoData<Guid?>("guid");
            if (existingGuid is null || existingGuid == Guid.Empty)
            {
                // Strict guid matching: ignore rows without a persisted guid.
                continue;
            }

            if (!existingByGuid.TryAdd(existingGuid.Value, existingItem))
            {
                // Guard against bad historical data; don't fail sync on collisions.
                duplicates.Add(existingItem);
                _log.LogWarning(
                    "Duplicate stream guid found during sync: {Guid}. Keeping first item id={FirstId}, deleting item id={SecondId}",
                    existingGuid.Value,
                    existingByGuid[existingGuid.Value].Id,
                    existingItem.Id
                );
            }
        }

        LimitVersions(video, userId, acceptable!, existingByGuid);

        timing.Mark(TimedPhase.Rows);
        var upsertedStreams = new List<Video>();
        var now = DateTime.UtcNow;
        IReadOnlyList<RemuxDbVersion> remuxDbVersions;
        try
        {
            remuxDbVersions = await remuxDbLookup.ConfigureAwait(false);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            _log.LogWarning(ex, "RemuxDB lookup failed for {Id}", uri.ExternalId);
            remuxDbVersions = [];
        }
        timing.Mark(TimedPhase.RemuxDb);
        var libraryOptions = libraryManager.GetLibraryOptions(video);
        var mediaInfo = new List<PendingMediaInfo>();
        var rowParent = CurrentParent();

        for (var i = 0; i < acceptable.Count; i++)
        {
            var s = acceptable[i];
            var index = i + 1;
            var path = s.Url;

            var streamGuid = s.GetGuid();
            var isNewStreamItem = !existingByGuid.TryGetValue(streamGuid, out var streamItem);

            if (isNewStreamItem)
            {
                streamItem =
                    isEpisode && video is Episode e
                        ? new Episode
                        {
                            //Id = libraryManager.GetNewItemId(path, typeof(Episode)),
                            SeriesId = e.SeriesId,
                            SeriesName = e.SeriesName,
                            SeasonId = e.SeasonId,
                            SeasonName = e.SeasonName,
                            IndexNumber = e.IndexNumber,
                            ParentIndexNumber = e.ParentIndexNumber,
                            PremiereDate = e.PremiereDate,
                        }
                        : new Movie
                        {
                            //Id = libraryManager.GetNewItemId(path, typeof(Movie))
                        };
                streamItem.Path = path;
                // Per movie/episode: another item of the same title gets its own row for the stream.
                streamItem.Id = libraryManager.GetNewItemId(
                    $"{path}#{video.Id:N}",
                    streamItem.GetType()
                );
            }

            streamItem.Tags = [StreamTag];

            var locked = streamItem.LockedFields?.ToList() ?? [];
            if (!locked.Contains(MetadataField.Tags))
                locked.Add(MetadataField.Tags);
            // The container's title tag would replace the name on probe when a library has
            // embedded titles enabled.
            if (!locked.Contains(MetadataField.Name))
                locked.Add(MetadataField.Name);
            streamItem.LockedFields = locked.ToArray();

            streamItem.ProviderIds = streamProviderIds;
            if (remuxDb.ApplyCached(streamItem, isNewStreamItem, s.IsCached(), video) is { } forgotten)
                mediaInfo.Add(forgotten);
            // A row with media info keeps the runtime of its file.
            if (streamItem.GelatoData<string>("mediaInfo") is null)
                streamItem.RunTimeTicks = video.RunTimeTicks;
            streamItem.LinkedAlternateVersions = [];
            streamItem.SetPrimaryVersionId(video.Id);
            CopyVersionMetadata(video, streamItem);
            streamItem.Path = path;
            streamItem.IsVirtualItem = false;
            streamItem.SetParent(rowParent);

            var users = streamItem.GelatoData<List<Guid>>("userIds") ?? [];
            if (!users.Contains(userId))
            {
                users.Add(userId);
                streamItem.SetGelatoData("userIds", users);
            }

            streamItem.SetGelatoData("name", s.Name);
            streamItem.SetGelatoData("description", s.Description);
            if (!string.IsNullOrEmpty(s.BehaviorHints?.BingeGroup))
            {
                streamItem.SetGelatoData("bingeGroup", s.BehaviorHints.BingeGroup);
            }
            if (!string.IsNullOrEmpty(s.BehaviorHints?.Filename))
            {
                streamItem.SetGelatoData("filename", s.BehaviorHints.Filename);
            }
            if (s.BehaviorHints?.VideoSize is > 0)
            {
                streamItem.SetGelatoData("videoSize", s.BehaviorHints.VideoSize);
            }
            if (!string.IsNullOrEmpty(s.BehaviorHints?.VideoHash))
            {
                streamItem.SetGelatoData("videoHash", s.BehaviorHints.VideoHash);
            }
            streamItem.SetGelatoData("index", index);
            streamItem.SetGelatoData("guid", streamGuid);
            try
            {
                if (
                    remuxDb.Apply(
                        streamItem,
                        isNewStreamItem,
                        s.GetIdentity(),
                        remuxDbVersions,
                        video,
                        libraryOptions
                    )
                    is { } info
                )
                {
                    mediaInfo.Add(info);
                }
            }
            catch (Exception ex)
            {
                _log.LogWarning(ex, "RemuxDB media info failed for stream {Guid}", streamGuid);
            }
            // Keep map current so stale detection below uses the final upserted set.
            existingByGuid[streamGuid] = streamItem;

            // Stamped like the items SaveItemsAsync writes: a row is never refreshed by Jellyfin.
            // A library scan gives every child without a refresh date its first metadata refresh,
            // which saves the row again (bringing back one a purge deleted meanwhile) and moves
            // parked user data with the movie's keys onto it.
            streamItem.DateLastRefreshed = now;
            streamItem.DateLastSaved = now;

            upsertedStreams.Add(streamItem);
        }

        persistence.SaveItems(upsertedStreams, ct);
        try
        {
            remuxDb.Save(mediaInfo, ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            _log.LogWarning(ex, "Saving RemuxDB media info failed for {Id}", uri.ExternalId);
        }

        var newIds = new HashSet<Guid>(upsertedStreams.Select(x => x.Id));
        var stale = existingByGuid
            .Values.Where(m =>
                !newIds.Contains(m.Id)
                && (m.GelatoData<List<Guid>>("userIds")?.Contains(userId) ?? false)
            )
            .ToList();

        foreach (var _item in stale)
        {
            var users = _item.GelatoData<List<Guid>>("userIds") ?? [];
            users.Remove(userId);
            _item.SetGelatoData("userIds", users);
        }

        var toDelete = stale
            .Where(item => item.GelatoData<List<Guid>>("userIds") is { Count: 0 })
            .Concat(duplicates)
            .ToList();
        var toSave = stale.Except(toDelete).ToList();

        // Every kept row becomes a version of this movie/episode below, so it needs the owner set:
        // the version's page, images, watch state and collections are all resolved through it.
        // Rows this sync did not touch (other users' rows synced before they were linked, or ones
        // whose movie is gone) would otherwise be linked without one.
        var kept = existingByGuid.Values.Except(toDelete).ToList();
        foreach (var row in kept)
        {
            if (upsertedStreams.Contains(row))
                continue;

            var changed = false;
            if (row.PrimaryVersionId != video.Id)
            {
                row.SetPrimaryVersionId(video.Id);
                changed = true;
            }

            // Rows synced before they were stamped (see above) get the refresh date too.
            if (row.DateLastRefreshed == DateTime.MinValue)
            {
                row.DateLastRefreshed = now;
                changed = true;
            }

            if (changed && !toSave.Contains(row))
                toSave.Add(row);
        }

        persistence.SaveItems(toSave, ct);

        // Moved between the look at its folder and the save: rows in the old one would be deleted
        // with it.
        var movedTo = CurrentParent();
        if (movedTo?.Id != rowParent?.Id)
        {
            foreach (var row in kept)
            {
                row.SetParent(movedTo);
            }

            persistence.SaveItems(kept, ct);
        }

        // Rows are loaded here straight from the database, and saved around LibraryManager: without
        // this, version pages and the source list keep getting the rows as they were cached before.
        foreach (var row in upsertedStreams.Concat(toSave))
        {
            libraryManager.RegisterItem(row);
        }

        // Every row some user still has is a version of the movie/episode. Unlinking the rest
        // before they are deleted keeps Jellyfin from saving the movie once per deleted row.
        LinkVersions(video, kept, ct);
        AdoptWatchState(video, kept.Where(r => legacyRows.Contains(r.Id)).ToList());
        RememberReplacedRows(toDelete, upsertedStreams);
        DeleteStreamRows(video, toDelete, ct);
        // An answer without any stream is an addon that has a bad moment more often than a title
        // that lost them all.
        if (acceptable.Count > 0)
            previews.Keep(video.Id, kept);

        upsertedStreams.Add(video);

        timing.Mark(TimedPhase.Save);

        // Where the time went, for a report of slow syncs: the addon's answer, resolving the
        // streams' hosts, finding the rows there are, waiting for RemuxDB, writing the rows.
        _log.LogInformation(
            "SyncStreams finished GelatoId={GelatoId} userId={UserId} duration={Duration}ms streams={Count} remuxdb={RemuxDb} (addon {Addon}ms, hosts {Hosts}ms, rows {Rows}ms, remuxdb {RemuxDbWait}ms, save {Save}ms)",
            uri.ExternalId,
            userId,
            timing.ElapsedMilliseconds,
            acceptable.Count,
            mediaInfo.Count,
            timing[TimedPhase.Addon],
            timing[TimedPhase.Hosts],
            timing[TimedPhase.Rows],
            timing[TimedPhase.RemuxDb],
            timing[TimedPhase.Save]
        );
        timing.Done(new StreamCounts(video.Id, acceptable.Count, torrents));

        return acceptable.Count;
    }

    /// <summary>
    /// Copies what a version's own page shows from its movie/episode. Jellyfin 12 clients load a
    /// version as the page item when it is picked, and Jellyfin does the same for local alternate
    /// versions in <see cref="Video.UpdateToRepositoryAsync"/>. Images, people and tags come from the
    /// movie at request time instead (<see cref="Decorators.DtoServiceDecorator"/>,
    /// <see cref="Filters.ImageResourceFilter"/>).
    /// </summary>
    private static void CopyVersionMetadata(Video primary, Video row)
    {
        row.Name = primary.Name;
        row.OriginalTitle = primary.OriginalTitle;
        row.Overview = primary.Overview;
        row.Tagline = primary.Tagline;
        row.Genres = primary.Genres;
        row.Studios = primary.Studios;
        row.ProductionLocations = primary.ProductionLocations;
        // No images of their own: Gelato downloads images per item on first view, so a copy would
        // be fetched again for every row and go stale when the movie's change.
        row.ImageInfos = [];
        row.ProductionYear = primary.ProductionYear;
        row.PremiereDate = primary.PremiereDate;
        row.EndDate = primary.EndDate;
        row.CommunityRating = primary.CommunityRating;
        row.CriticRating = primary.CriticRating;
        row.OfficialRating = primary.OfficialRating;
        row.CustomRating = primary.CustomRating;
        row.HomePageUrl = primary.HomePageUrl;
        row.RemoteTrailers = primary.RemoteTrailers;

        if (primary is Episode episode && row is Episode rowEpisode)
        {
            rowEpisode.SeriesName = episode.SeriesName;
            rowEpisode.SeasonName = episode.SeasonName;
            rowEpisode.IndexNumber = episode.IndexNumber;
            rowEpisode.ParentIndexNumber = episode.ParentIndexNumber;
        }
    }

    /// <summary>
    /// A sync deletes the rows of the links the addon no longer lists, while clients keep their ids
    /// from the list they fetched. Each is remembered with the row that plays instead
    /// (<see cref="ReplacementFor"/>): the new link to the same file, else the first stream of the
    /// same binge group (service, resolution, release group), else the addon's first.
    /// </summary>
    private void RememberReplacedRows(
        IReadOnlyCollection<Video> removed,
        IReadOnlyList<Video> synced
    )
    {
        foreach (var old in removed)
        {
            // Of several links to the file, the one under the same stream name: another one may be
            // another debrid service's.
            var group = old.GelatoData<string>("bingeGroup");
            var next =
                synced
                    .Where(row => IsSameFile(old, row))
                    .OrderByDescending(row =>
                        row.GelatoData<string>("name") == old.GelatoData<string>("name")
                    )
                    .FirstOrDefault()
                ?? synced.FirstOrDefault(row =>
                    group is not null && row.GelatoData<string>("bingeGroup") == group
                )
                ?? synced.FirstOrDefault();
            if (next is not null)
                cache.Set(GelatoCache.ReplacedRows, old.Id.ToString("N"), next.Id);
        }
    }

    /// <summary>
    /// Whether two rows are links to one file: the same file of a torrent, or the same file name
    /// and size where the torrent does not tell.
    /// </summary>
    private static bool IsSameFile(Video a, Video b)
    {
        var hashA = a.GelatoData<string>("infoHash");
        var hashB = b.GelatoData<string>("infoHash");
        if (hashA is not null && hashB is not null)
        {
            if (hashA != hashB)
                return false;
            if (a.GelatoData<int?>("fileIdx") is { } idx && b.GelatoData<int?>("fileIdx") is { } other)
                return idx == other;
        }

        return a.GelatoData<string>("filename") is { } name
            && name == b.GelatoData<string>("filename")
            && a.GelatoData<long?>("videoSize") is { } size
            && size == b.GelatoData<long?>("videoSize");
    }

    /// <summary>
    /// The row to use for a stream row a sync removed (<see cref="RememberReplacedRows"/>), over
    /// as many syncs as there were. Null for any id that still has an item, and for a user who does not
    /// have the new row: its link may be another user's addon's.
    /// </summary>
    public Guid? ReplacementFor(Guid id, Guid userId)
    {
        if (
            !cache.TryGet(GelatoCache.ReplacedRows, id.ToString("N"), out Guid next)
            || libraryManager.GetItemById(id) is not null
        )
            return null;

        // Bounded: a link the addon goes back to gets its first id again, and then another.
        for (var i = 0; i < 100; i++)
        {
            if (libraryManager.GetItemById(next) is { } row)
            {
                return
                    userId == Guid.Empty
                    || (row.GelatoData<List<Guid>>("userIds")?.Contains(userId) ?? false)
                    ? next
                    : null;
            }
            if (!cache.TryGet(GelatoCache.ReplacedRows, next.ToString("N"), out next))
                break;
        }

        return null;
    }

    /// <summary>
    /// Makes the given stream rows the linked alternate versions of their movie/episode, in the
    /// order the addon returned them.
    /// </summary>
    private void LinkVersions(Video video, IReadOnlyCollection<Video> rows, CancellationToken ct)
    {
        // The links go onto the instance Jellyfin serves from its cache. A sync can run on a copy a
        // list query loaded, and the cached instance would keep its old links.
        var primary = libraryManager.GetItemById(video.Id) as Video ?? video;

        var rowIds = rows.Select(r => r.Id).ToHashSet();
        var linked = rows.Where(r => r.GelatoData<List<Guid>>("userIds") is { Count: > 0 })
            .OrderBy(r => r.GelatoData<int?>("index") ?? int.MaxValue)
            .Select(r => new LinkedChild
            {
                ItemId = r.Id,
                Type = MediaBrowser.Controller.Entities.LinkedChildType.LinkedAlternateVersion,
            });

        // Keep versions merged in by hand next to the streams. Read from the database, which the
        // links of every instance end up in.
        var stored = libraryManager.GetLinkedAlternateVersions(primary).ToList();
        var others = stored
            .Where(v => !rowIds.Contains(v.Id) && !v.IsStreamRow())
            .Select(v => new LinkedChild
            {
                ItemId = v.Id,
                Type = MediaBrowser.Controller.Entities.LinkedChildType.LinkedAlternateVersion,
            });

        LinkedChild[] links = [.. others, .. linked];
        var ids = links.Select(l => l.ItemId).ToList();
        if (
            ids.SequenceEqual(primary.LinkedAlternateVersions.Select(l => l.ItemId))
            && stored.Select(v => (Guid?)v.Id).ToHashSet().SetEquals(ids)
        )
        {
            return;
        }

        primary.LinkedAlternateVersions = links;
        if (!ReferenceEquals(primary, video))
        {
            video.LinkedAlternateVersions = links;
        }

        // Straight to the database: UpdateToRepositoryAsync would also run the metadata savers,
        // which write .nfo files next to a local movie's media.
        persistence.SaveItems([primary], ct);
    }

    /// <summary>
    /// Restores the version links of a movie/episode whose rows carry it as owner but are not
    /// linked: a metadata refresh that loaded the item before a sync and saved it afterwards (the
    /// one queued by a series insert, for the episode opened right away) writes the item's stale,
    /// empty link list. Returns whether any link was restored.
    /// </summary>
    public bool RelinkOwnedRows(Video primary)
    {
        if (primary.GetProviderId("Stremio") is not { Length: > 0 } stremioId)
            return false;

        // Only the title itself: it has no rows (yet), as every episode of a series being inserted.
        var ids = idLookup.WithProviderId("Stremio", stremioId);
        if (ids.All(id => id == primary.Id))
            return false;

        var owned = repo.GetItemList(
                new InternalItemsQuery
                {
                    ItemIds = ids,
                    IncludeItemTypes = [primary.GetBaseItemKind()],
                    HasAnyProviderId = new Dictionary<string, string> { { "Stremio", stremioId } },
                    Tags = [StreamTag],
                    Recursive = true,
                    IsDeadPerson = true,
                    IncludeOwnedItems = true,
                }
            )
            .OfType<Video>()
            .Where(v => v.IsStreamRow() && v.PrimaryVersionId == primary.Id)
            .ToList();
        if (owned.Count == 0)
            return false;

        _log.LogDebug("Restoring {Count} version link(s) of {Id}", owned.Count, primary.Id);
        LinkVersions(primary, owned, CancellationToken.None);
        return true;
    }

    /// <summary>
    /// The stream rows of a movie/episode: the ones linked to it, and rows of its title that no item
    /// has linked yet.
    /// </summary>
    public List<Video> GetStreamRows(Video primary)
    {
        var rows = libraryManager
            .GetLinkedAlternateVersions(primary)
            .Where(v => v.IsStreamRow())
            .ToList();

        if (
            primary.GetProviderId("Stremio") is { Length: > 0 } stremioId
            && idLookup.WithProviderId("Stremio", stremioId) is { Length: > 0 } ids
        )
        {
            var unlinked = repo.GetItemList(
                    new InternalItemsQuery
                    {
                        ItemIds = ids,
                        IncludeItemTypes = [primary.GetBaseItemKind()],
                        HasAnyProviderId = new Dictionary<string, string>
                        {
                            { "Stremio", stremioId },
                        },
                        Tags = [StreamTag],
                        Recursive = true,
                        IsDeadPerson = true,
                        IncludeOwnedItems = true,
                    }
                )
                .OfType<Video>()
                .Where(v => v.IsStreamRow() && v.PrimaryVersionId is null);
            rows.AddRange(unlinked.Where(v => rows.All(r => r.Id != v.Id)));
        }

        return rows;
    }

    /// <summary>
    /// Deletes stream rows. Their watch state is already on the movie/episode
    /// (StreamUserDataSync).
    /// </summary>
    public void DeleteStreamRows(
        Video primary,
        IReadOnlyCollection<Video> rows,
        CancellationToken ct
    )
    {
        if (rows.Count == 0)
            return;

        // Playlist and collection entries that name a row move to the movie/episode, as Jellyfin
        // does for a deleted version while its owner is set. Before unlinking, which clears it.
        RerouteLinks(rows, primary.Id);

        // Unlinked first: Jellyfin does not save the movie again for every row, and
        // StreamUserDataSync does not copy the cleared watch state to the movie.
        foreach (var row in rows)
        {
            row.SetPrimaryVersionId(null);
        }

        // Deleted items park their user data under their keys, which rows share with the movie.
        ForgetWatchState(rows, ct);

        var deleted = 0;
        foreach (var row in rows)
        {
            try
            {
                DeleteStreamRow(row, new DeleteOptions { DeleteFileLocation = false }, false);
                deleted++;
            }
            catch (Exception ex)
            {
                _log.LogWarning(ex, "Failed to delete stream {Id}", row.Id);
            }
        }

        _log.LogDebug(
            "Deleted {Count} of {Total} stream(s) of {Id}",
            deleted,
            rows.Count,
            primary.Id
        );
    }

    /// <summary>
    /// Deletes a stream row through Jellyfin, which logs every removed item's path at
    /// Information. A row's path is the stream URL, and a debrid addon's URL carries the API key,
    /// so Jellyfin is handed the redacted one. It only decides whether a file is deleted, which a
    /// URL never is. The path goes back if the delete fails: the cached item is this object.
    /// </summary>
    public void DeleteStreamRow(Video row, DeleteOptions options, bool notifyParentItem)
    {
        var path = row.Path;
        row.Path = Redact.Url(path);
        try
        {
            libraryManager.DeleteItem(row, options, notifyParentItem);
        }
        catch
        {
            row.Path = path;
            throw;
        }
    }

    /// <summary>
    /// Makes legacy rows (no owner) versions of <paramref name="primary"/>: owner, refresh stamp,
    /// links next to the rows already linked, and the rows' watch state on the movie/episode.
    /// Run as the item's only writer (<see cref="RunExclusiveAsync"/>).
    /// </summary>
    public Task AdoptLegacyRows(
        Video primary,
        IReadOnlyCollection<Video> rows,
        CancellationToken ct
    )
    {
        var now = DateTime.UtcNow;
        foreach (var row in rows)
        {
            row.SetPrimaryVersionId(primary.Id);
            if (row.DateLastRefreshed == DateTime.MinValue)
            {
                row.DateLastRefreshed = now;
                row.DateLastSaved = now;
            }
        }

        persistence.SaveItems(rows.ToList<BaseItem>(), ct);
        foreach (var row in rows)
        {
            libraryManager.RegisterItem(row);
        }

        var rowIds = rows.Select(r => r.Id).ToHashSet();
        var all = libraryManager
            .GetLinkedAlternateVersions(primary)
            .Where(v => v.IsStreamRow() && !rowIds.Contains(v.Id))
            .Concat(rows)
            .ToList();
        LinkVersions(primary, all, ct);
        AdoptWatchState(primary, rows);
        _log.LogDebug("Adopted {Count} legacy stream row(s) of {Id}", rows.Count, primary.Id);
        return Task.CompletedTask;
    }

    private static bool HasMeaningfulWatchState(UserItemData data) =>
        data.Played || data.PlayCount > 0 || data.PlaybackPositionTicks > 0;

    /// <summary>
    /// Playback through a stream row can leave watch state on the row alone, both when
    /// rows become movie versions and when a local episode replaces a virtual one.
    /// Adopt the row's state if the destination has none; otherwise retain the
    /// existing last-played-date ordering, per user.
    /// </summary>
    /// <remarks>
    /// With <paramref name="playedOnly"/> only a finished watch counts, and the destination keeps
    /// its resume position: for a row whose position means another point of the destination.
    /// </remarks>
    private void AdoptWatchState(
        Video primary,
        IReadOnlyCollection<Video> rows,
        bool playedOnly = false
    )
    {
        if (rows.Count == 0)
            return;

        foreach (var user in userManager.GetUsers())
        {
            try
            {
                var best = rows.Select(r => userDataManager.GetUserData(user, r))
                    .Where(d =>
                        d is not null && (playedOnly ? d.Played : HasMeaningfulWatchState(d))
                    )
                    .OrderByDescending(d => d!.LastPlayedDate ?? DateTime.MinValue)
                    .FirstOrDefault();
                if (
                    best is null
                    || userDataManager.GetUserData(user, primary) is not { } data
                    || (HasMeaningfulWatchState(data)
                        && (data.LastPlayedDate ?? DateTime.MinValue)
                            >= (best.LastPlayedDate ?? DateTime.MinValue))
                )
                {
                    continue;
                }

                if (!playedOnly)
                    data.PlaybackPositionTicks = best.PlaybackPositionTicks;
                data.Played = best.Played || data.Played;
                data.PlayCount = Math.Max(data.PlayCount, best.PlayCount);
                data.LastPlayedDate = best.LastPlayedDate + Services.StreamUserDataSync.CopyOffset;
                userDataManager.SaveUserData(
                    user,
                    primary,
                    data,
                    UserDataSaveReason.UpdateUserData,
                    CancellationToken.None
                );
                _log.LogDebug(
                    "Adopted the watch state of a replaced item for {Name} on {Id}",
                    user.Username,
                    primary.Id
                );
            }
            catch (Exception ex)
            {
                _log.LogWarning(ex, "Could not adopt the watch state of {Id}'s rows", primary.Id);
            }
        }
    }

    /// <summary>
    /// Moves playlist and collection entries that name one of <paramref name="rows"/> to the
    /// movie/episode they are versions of (a version page adds the row it shows).
    /// </summary>
    public void RerouteLinks(IEnumerable<Video> rows, Guid primaryId)
    {
        foreach (var row in rows)
        {
            try
            {
                libraryManager
                    .RerouteLinkedChildReferencesAsync(row.Id, primaryId)
                    .GetAwaiter()
                    .GetResult();
            }
            catch (Exception ex)
            {
                _log.LogWarning(
                    ex,
                    "Could not move links of stream {Id} to {PrimaryId}",
                    row.Id,
                    primaryId
                );
            }
        }
    }

    /// <summary>
    /// We only check permissions cause jellyfin excludes remote items by default
    /// </summary>
    /// <param name="item"></param>
    /// <param name="user"></param>
    /// <returns></returns>
    public bool CanDelete(BaseItem item, User user) =>
        item.IsAuthorizedToDelete(user, GetCollectionFolders());

    /// <summary>
    /// The library folders deletion rights are given on: read once for a list, then passed to
    /// <see cref="BaseItem.IsAuthorizedToDelete"/> for each of its items.
    /// </summary>
    public List<Folder> GetCollectionFolders() =>
        libraryManager.GetUserRootFolder().Children.OfType<Folder>().ToList();

    /// <summary>
    /// The path of a season Gelato adds to a series.
    /// </summary>
    /// <remarks>
    /// No folder exists on disk for it. Below a Gelato series the series path is a gelato:// URL
    /// and the season inherits it, but a local series sits on a real folder, so a season path
    /// built from it (the series folder with <c>:2</c> appended) is a file path as far as Jellyfin
    /// is concerned: a library scan deletes every file-backed child it does not find on disk, and
    /// takes the season's episodes and their watch state with it. A gelato:// path makes the
    /// season remote, which the scan leaves alone, the way it leaves the episodes below it alone.
    /// </remarks>
    private static string VirtualSeasonPath(Series series, int seasonIndex) =>
        IsLocalSeries(series)
            ? $"gelato://season/{series.Id:N}:{seasonIndex}"
            : $"{series.Path}:{seasonIndex}";

    /// <summary>
    /// The path of an episode Gelato adds to a local series, null for a Gelato series, whose
    /// episodes keep the path <see cref="IntoBaseItem"/> gives them.
    /// </summary>
    /// <remarks>
    /// An item's id is the hash of its path, and that path only names the show and the slot. A
    /// local series extended beside the addon's series of the same show built its tree out of the
    /// same ids: saving them wrote over the rows of the other series' episodes, which left that
    /// series without them, and removing the local tree deleted them. A path that names the
    /// series gives the local tree rows of its own.
    /// </remarks>
    private static string? VirtualEpisodePath(Series series, StremioMeta episodeMeta) =>
        IsLocalSeries(series) ? $"gelato://episode/{series.Id:N}/{episodeMeta.Id}" : null;

    private static bool IsLocalSeries(Series series) =>
        series.IsFileProtocol || string.IsNullOrEmpty(series.Path);

    /// <summary>
    /// Whether a local series is to get the seasons and episodes it has no file for:
    /// <see cref="PluginConfiguration.ExtendLocalSeriesTrees"/> is on, and the series is in none of
    /// the libraries that setting leaves alone.
    /// </summary>
    /// <remarks>
    /// One folder of a library is enough to know it by, so it stays left alone when it gets another
    /// folder or loses one. A folder can be in two libraries, and the series is one item in both:
    /// one that leaves it alone is enough, or that library would list the added episodes after all.
    /// </remarks>
    public bool ExtendsLocalTree(PluginConfiguration cfg, Series series)
    {
        if (!cfg.ExtendLocalSeriesTrees)
            return false;

        if (cfg.ExtendLocalSeriesTreesExcept.Count == 0)
            return true;

        return !libraryManager
            .GetCollectionFolders(series)
            .OfType<ICollectionFolder>()
            .SelectMany(l => l.PhysicalLocations)
            .Any(l => cfg.ExtendLocalSeriesTreesExcept.Any(p => SamePath(p, l)));
    }

    /// <summary>
    /// Whether the series still carries the tree it was extended with: the mark the sync task
    /// leaves, and at least one of the seasons Gelato added.
    /// </summary>
    /// <remarks>
    /// The mark alone used to decide this, which made the skip permanent. Anything that removed
    /// the added seasons — a library scan on the paths of an older Gelato, a user deleting a
    /// season — left the mark behind, and from then on opening the series did not rebuild the
    /// tree. Only the added seasons count: a series Gelato merely filled episodes into is synced
    /// by its page as well. Only the page goes by this: the task syncs every series, marked or not.
    /// </remarks>
    public bool HasExtendedTree(Series series) =>
        (series.Tags?.Contains(TreeSyncedTag, StringComparer.OrdinalIgnoreCase) ?? false)
        && libraryManager
            .GetItemList(
                new InternalItemsQuery
                {
                    ParentId = series.Id,
                    IncludeItemTypes = [BaseItemKind.Season],
                }
            )
            .Any(s => s.HasStremioId());

    /// <summary>
    /// Whether Jellyfin is scanning the series, or a folder above it, right now.
    /// </summary>
    /// <remarks>
    /// A scan saves what it finds before it refreshes it: a new series is listed while its
    /// episodes are not created yet, and a new episode has no season and episode number until its
    /// own refresh, seconds later. A tree extended in between takes every slot of the series for
    /// empty and fills the ones the files are about to hold.
    /// </remarks>
    public bool IsBeingScanned(Series series) =>
        provider.GetRefreshProgress(series.Id) is not null || IsFolderBeingScanned(series);

    private bool IsFolderBeingScanned(Series series) =>
        series.GetParents().Any(p => provider.GetRefreshProgress(p.Id) is not null);

    /// <summary>
    /// Whether a scan of a folder above the series has just found it: none of its episodes has a
    /// number yet, neither one of its files nor one Gelato added.
    /// </summary>
    public bool IsNewInScan(Series series) =>
        IsFolderBeingScanned(series)
        && libraryManager
            .GetItemList(
                new InternalItemsQuery
                {
                    AncestorIds = [series.Id],
                    IncludeItemTypes = [BaseItemKind.Episode],
                    Recursive = true,
                    IsDeadPerson = true,
                    MinIndexNumber = 0,
                    Limit = 1,
                }
            )
            .Count == 0;

    /// <summary>
    /// The episode numbers an episode holds in its season: its own, and for a file of several
    /// episodes (S01E01-E02) every one up to the last. The end is read from a file name or an NFO:
    /// one too far off to be true is ignored, or it would take the whole season's slots.
    /// </summary>
    internal static IEnumerable<int> EpisodeNumbers(Episode episode)
    {
        var first = episode.IndexNumber!.Value;
        var more = (long)(episode.IndexNumberEnd ?? first) - first;
        return Enumerable.Range(first, more is > 0 and < MaxEpisodesPerFile ? (int)more + 1 : 1);
    }

    private const int MaxEpisodesPerFile = 100;

    /// <summary>
    /// Takes back the episodes Gelato added to a local series for a slot one of the series' own
    /// episodes holds, so the episode is listed once: as the file.
    /// </summary>
    /// <remarks>
    /// Gelato fills the slots a local series has no file for, and a file can arrive afterwards:
    /// the user adds the episode, or the tree was extended while the scan had not numbered the
    /// file yet. Nothing removed Gelato's episode then, and the season listed both from then on.
    /// What was watched on Gelato's episode moves to the file, unless the file's state is newer,
    /// and so do playlist and collection entries. A file of several episodes starts with its first:
    /// the resume position of a later one would land inside that, so only a finished watch moves.
    /// </remarks>
    public void RemoveShadowedEpisodes(Series series, CancellationToken ct)
    {
        var slots = libraryManager
            .GetItemList(
                new InternalItemsQuery
                {
                    AncestorIds = [series.Id],
                    IncludeItemTypes = [BaseItemKind.Episode],
                    Recursive = true,
                    IsDeadPerson = true,
                }
            )
            .OfType<Episode>()
            .Where(e => !e.IsStremioNonPrimary() && e.IndexNumber.HasValue && e.ParentIndexNumber.HasValue)
            .SelectMany(e =>
                EpisodeNumbers(e).Select(n => (Season: e.ParentIndexNumber, Number: n, Episode: e))
            )
            .GroupBy(s => (s.Season, s.Number), s => s.Episode)
            // The first episode of a file before its later ones: its position is not taken any
            // more once a later one's newer watch is on the file.
            .OrderBy(g => g.Key);

        foreach (var slot in slots)
        {
            var shadowed = slot.Where(e => e.HasStremioId() && !e.IsFileProtocol).ToList();
            if (shadowed.Count == 0)
                continue;

            // The episode's own file before one of several episodes that covers it as well.
            var files = slot.Where(e => e.IsFileProtocol && !e.HasStremioId()).ToList();
            if (
                (files.Find(e => e.IndexNumber == slot.Key.Number) ?? files.FirstOrDefault())
                is not { } file
            )
                continue;

            // The library manager's copy where it has one: these came fresh from the database,
            // and watch state saved on another copy is not seen through the cached one.
            var local = libraryManager.GetItemById(file.Id) as Episode ?? file;

            foreach (var added in shadowed)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    DeleteStreamRows(added, GetStreamRows(added), ct);
                    AdoptWatchState(
                        local,
                        [added],
                        playedOnly: added.IndexNumber != local.IndexNumber
                    );
                    RerouteLinks([added], local.Id);
                    libraryManager.DeleteItem(
                        added,
                        new DeleteOptions { DeleteFileLocation = false }
                    );
                    _log.LogDebug(
                        "Removed S{Season:D2}E{Episode:D2} from {SeriesName}: the series has a file for it",
                        added.ParentIndexNumber,
                        added.IndexNumber,
                        series.Name
                    );
                }
                catch (Exception ex)
                {
                    _log.LogError(
                        ex,
                        "Failed to remove episode {Name} ({Id}) a file of {SeriesName} replaces",
                        added.Name,
                        added.Id,
                        series.Name
                    );
                }
            }
        }
    }

    /// <summary>
    /// The item the tree sync would overwrite by creating one at <paramref name="path"/>, if there
    /// is one: every Gelato item takes its id from the hash of its path
    /// (<see cref="ILibraryManager.GetNewItemId"/>), so two items at the same path are one row.
    /// </summary>
    private T? ExistingItemAt<T>(string path)
        where T : BaseItem =>
        libraryManager.GetItemById(libraryManager.GetNewItemId(path, typeof(T))) as T;

    public async Task<BaseItem?> SyncSeriesTreesAsync(
        PluginConfiguration cfg,
        StremioMeta seriesMeta,
        CancellationToken ct,
        Series? existingSeries = null,
        Folder? root = null,
        Timing? timing = null
    )
    {
        // A catalog with a folder of its own creates its series there.
        var seriesRootFolder = root ?? cfg.SeriesFolder;

        Series series;

        if (existingSeries?.IsChannelItem() == true)
            return existingSeries;

        if (existingSeries is not null)
        {
            // Local (non-gelato) series — use as-is, no creation needed
            series = existingSeries;
            RemoveShadowedEpisodes(series, ct);
        }
        else
        {
            // Gelato series — create or find under the virtual folder
            if (seriesRootFolder is null || string.IsNullOrWhiteSpace(seriesRootFolder.Path))
            {
                _log.LogWarning("seriesRootFolder null or empty for {SeriesId}", seriesMeta.Id);
                return null;
            }

            if (IntoBaseItem(seriesMeta) is not Series tmpSeries)
                return null;

            if (tmpSeries.ProviderIds.Count == 0)
            {
                _log.LogWarning(
                    "No providers found for {SeriesId} {SeriesName}, skipping creation",
                    seriesMeta.Id,
                    seriesMeta.Name
                );
                return null;
            }

            if (FindGelatoSeries(tmpSeries, seriesRootFolder) is not Series found)
            {
                tmpSeries.Id = tmpSeries.Id == Guid.Empty ? Guid.NewGuid() : tmpSeries.Id;

                var options = new MetadataRefreshOptions(directoryService)
                {
                    MetadataRefreshMode = MetadataRefreshMode.FullRefresh,
                    ImageRefreshMode = MetadataRefreshMode.FullRefresh,
                    ReplaceAllImages = false,
                    ReplaceAllMetadata = true,
                    ForceSave = true,
                };

                tmpSeries.ParentId = seriesRootFolder.Id;
                timing?.Mark(TimedPhase.Import);
                await tmpSeries.RefreshMetadata(options, ct).ConfigureAwait(false);
                timing?.Mark(TimedPhase.Details);
                seriesRootFolder.AddChild(tmpSeries);
                await tmpSeries.UpdateToRepositoryAsync(ItemUpdateType.MetadataImport, ct);
                await ReattachWatchStateAsync([tmpSeries], ct).ConfigureAwait(false);
                series = tmpSeries;
            }
            else
            {
                series = found;
            }
        }

        var stopwatch = Stopwatch.StartNew();

        // Group episodes by season
        var seasonGroups = (seriesMeta.Videos ?? Enumerable.Empty<StremioMeta>())
            .Where(e => e.Season.HasValue && (e.Episode.HasValue || e.Number.HasValue))
            .OrderBy(e => e.Season)
            .ThenBy(e => e.Episode ?? e.Number)
            .GroupBy(e => e.Season!.Value)
            .ToList();

        if (seasonGroups.Count == 0)
        {
            _log.LogWarning("No valid episodes found for {SeriesId}", seriesMeta.Id);
            return null;
        }

        var existingSeasonsDict = libraryManager
            .GetItemList(
                new InternalItemsQuery
                {
                    ParentId = series.Id,
                    IncludeItemTypes = [BaseItemKind.Season],
                    Recursive = true,
                    IsDeadPerson = true,
                }
            )
            .OfType<Season>()
            .Where(s => s.IndexNumber.HasValue)
            .GroupBy(s => s.IndexNumber!.Value)
            .Select(g =>
            {
                if (g.Count() > 1)
                {
                    _log.LogWarning(
                        "Duplicate seasons found for series {SeriesName} ({SeriesId})! Season {SeasonNum} exists {Count} times. IDs: {Ids}",
                        series.Name,
                        series.Id,
                        g.Key,
                        g.Count(),
                        string.Join(", ", g.Select(s => s.Id))
                    );
                }
                return g;
            })
            .ToDictionary(g => g.Key, g => g.First());

        // Fetch all existing episodes for this series in one query, grouped by season
        var existingEpisodesBySeason = libraryManager
            .GetItemList(
                new InternalItemsQuery
                {
                    AncestorIds = [series.Id],
                    IncludeItemTypes = [BaseItemKind.Episode],
                    Recursive = true,
                    IsDeadPerson = true,
                }
            )
            .OfType<Episode>()
            .Where(x => !x.IsStremioNonPrimary() && x.IndexNumber.HasValue && x.ParentIndexNumber.HasValue)
            .GroupBy(e => e.ParentIndexNumber!.Value)
            .ToDictionary(
                g => g.Key,
                g =>
                    g.SelectMany(e => EpisodeNumbers(e).Select(n => (Number: n, Episode: e)))
                        .GroupBy(s => s.Number, s => s.Episode)
                        // A local episode and a Gelato one can share a number; update the Gelato one.
                        .ToDictionary(
                            n => n.Key,
                            n =>
                                n.FirstOrDefault(e => e.HasStremioId() && e.IndexNumber == n.Key)
                                ?? n.First()
                        )
            );

        var seasonsInserted = 0;
        var episodesInserted = 0;

        var newSeasons = new List<Season>();
        var repairedSeasons = new List<Season>();
        var allNewEpisodes = new List<Episode>();
        var updatedEpisodes = new List<Episode>();
        // Episodes of this series that sat under a local series of the same show, and the
        // episodes of the other series a new one of a local tree stands beside.
        var takenBack = new List<(Episode Episode, Guid From)>();
        var twins = new List<(Episode Episode, Episode Twin)>();

        var seriesStremioId = series.GetProviderId("Stremio");
        var seriesPresentationKey = series.GetPresentationUniqueKey();

        foreach (var seasonGroup in seasonGroups)
        {
            ct.ThrowIfCancellationRequested();

            var seasonIndex = seasonGroup.Key;
            var seasonPath = VirtualSeasonPath(series, seasonIndex);

            if (
                !existingSeasonsDict.TryGetValue(seasonIndex, out var season)
                && ExistingItemAt<Season>(seasonPath) is { } collidingSeason
                && collidingSeason.SeriesId == series.Id
            )
            {
                // A season whose number someone cleared or changed is not in the dictionary, but
                // its row still lives at the path a new season for that number would get, and the
                // id is the path's hash: saving the new season would land on that row and replace
                // everything on it, the metadata lock included (lostb1t/Gelato#73). Keep the row
                // and only put the number back, which a locked season does not get either. Only
                // for a row of this series: the path does not say which copy of a show it is.
                season = collidingSeason;
                if (season.IsLocked)
                {
                    _log.LogDebug(
                        "Season {SeasonIndex:D2} of {SeriesName} is locked, leaving it as it is",
                        seasonIndex,
                        series.Name
                    );
                }
                else if (season.IndexNumber != seasonIndex)
                {
                    season.IndexNumber = seasonIndex;
                    repairedSeasons.Add(season);
                }
            }

            if (season is null)
            {
                _log.LogTrace(
                    "Creating series {SeriesName} season {SeasonIndex:D2}",
                    series.Name,
                    seasonIndex
                );
                var epMeta = seasonGroup.First();
                epMeta.Type = StremioMediaType.Episode;
                if (IntoBaseItem(epMeta) is not Episode episode)
                {
                    _log.LogWarning(
                        "Could not load base item as episode for: {EpisodeName}, skipping",
                        epMeta.GetName()
                    );
                    continue;
                }

                season = new Season
                {
                    Id = libraryManager.GetNewItemId(seasonPath, typeof(Season)),
                    Name = $"Season {seasonIndex:D2}",
                    IndexNumber = seasonIndex,
                    SeriesId = series.Id,
                    SeriesName = series.Name,
                    Path = seasonPath,
                    DateLastRefreshed = DateTime.UtcNow,
                    SeriesPresentationUniqueKey = seriesPresentationKey,
                    DateModified = DateTime.UtcNow,
                    DateLastSaved = DateTime.UtcNow,
                    PremiereDate = episode.PremiereDate,
                    EndDate =
                        episode.PremiereDate ?? new DateTime(9999, 1, 1, 0, 0, 0, DateTimeKind.Utc),
                    ParentId = series.Id,
                };

                var primary = seriesMeta.App_Extras?.GetSeasonPoster(
                    seasonIndex,
                    seriesMeta.Videos
                );
                if (!string.IsNullOrWhiteSpace(primary))
                {
                    ProviderManagerDecorator.SetRemoteImage(
                        appPaths,
                        season,
                        ImageType.Primary,
                        null,
                        primary
                    );
                }

                season.SetProviderId("Stremio", $"{seriesStremioId}:{seasonIndex}");
                season.PresentationUniqueKey = season.CreatePresentationUniqueKey();
                newSeasons.Add(season);
                seasonsInserted++;
            }
            else if (season.HasStremioId() && season.IsFileProtocol)
            {
                // Added by an older Gelato below a local series, so still carrying a path that
                // looks like a folder on disk. Repair it before the next scan takes the season
                // and its episodes with it; the id stays as it is, so nothing below moves.
                season.Path = seasonPath;
                repairedSeasons.Add(season);
            }

            // Look up existing episodes for this season from the pre-fetched dict
            var existingEpisodes = existingEpisodesBySeason.TryGetValue(seasonIndex, out var eps)
                ? eps
                : [];
            foreach (var epMeta in seasonGroup)
            {
                ct.ThrowIfCancellationRequested();

                var index = epMeta.Episode ?? epMeta.Number;

                // This should never happen due to earlier filtering, but kept for safety
                if (!index.HasValue)
                {
                    _log.LogWarning(
                        "Episode number missing for: {EpisodeName}, skipping",
                        epMeta.GetName()
                    );
                    continue;
                }

                if (existingEpisodes.TryGetValue(index.Value, out var existingEpisode))
                {
                    // Local episodes (no Stremio id) keep the metadata of their own library, and
                    // a file of several episodes that of its first one.
                    if (
                        existingEpisode.HasStremioId()
                        && existingEpisode.IndexNumber == index
                        && ApplyEpisodeMeta(existingEpisode, epMeta)
                    )
                    {
                        _log.LogTrace("Updated episode {EpisodeName}", existingEpisode.Name);
                        updatedEpisodes.Add(existingEpisode);
                    }
                    continue;
                }

                _log.LogTrace(
                    "Processing episode {EpisodeName} with index {Index} for {SeriesName} season {SeasonIndex}",
                    epMeta.GetName(),
                    index,
                    series.Name,
                    seasonIndex
                );

                epMeta.Type = StremioMediaType.Episode;
                var ownPath = VirtualEpisodePath(series, epMeta);
                if (IntoBaseItem(epMeta, ownPath) is not Episode episode)
                {
                    _log.LogWarning(
                        "Could not load base item as episode for: {EpisodeName}, skipping",
                        epMeta.GetName()
                    );
                    continue;
                }

                // Same as the season above: an episode of this series whose Season/Episode
                // someone cleared or changed is not in the lookup, but its row still lives at the
                // path the new episode gets and the id is that path's hash, so saving the new one
                // would replace it, lock and all (lostb1t/Gelato#73). Update that row from the
                // meta instead, which leaves a locked episode untouched.
                if (
                    ExistingItemAt<Episode>(episode.Path) is { } collidingEpisode
                    && collidingEpisode.SeriesId == series.Id
                )
                {
                    if (collidingEpisode.IsLocked)
                    {
                        _log.LogDebug(
                            "S{SeasonIndex:D2}E{Index:D2} of {SeriesName} is locked, leaving it as it is",
                            seasonIndex,
                            index,
                            series.Name
                        );
                    }
                    else if (ApplyEpisodeMeta(collidingEpisode, epMeta))
                    {
                        _log.LogTrace(
                            "Updated episode {EpisodeName} at {Path}",
                            collidingEpisode.Name,
                            collidingEpisode.Path
                        );
                        updatedEpisodes.Add(collidingEpisode);
                    }
                    continue;
                }

                // The row at this path hangs under another series: a local tree extended before
                // its episodes had paths of their own was built out of this series' rows. Saving
                // the episode puts the row back here, and it keeps its id and with it what was
                // watched. The series it comes from is extended again, with episodes of its own.
                if (ownPath is null && ExistingItemAt<Episode>(episode.Path) is { } taken)
                    takenBack.Add((episode, taken.SeriesId));

                // What was watched in the other copy of the show is watched here as well, from
                // the start: until now both listed the same episode.
                if (
                    ownPath is not null
                    && ExistingItemAt<Episode>($"gelato://stub/{epMeta.Id}") is { } twin
                )
                    twins.Add((episode, twin));

                episode.IndexNumber = index;
                episode.ParentIndexNumber = seasonIndex;
                episode.SeasonId = season.Id;
                episode.SeriesId = series.Id;
                episode.SeriesName = series.Name;
                episode.SeasonName = season.Name;
                episode.ParentId = season.Id;
                episode.SeriesPresentationUniqueKey = season.SeriesPresentationUniqueKey;
                episode.PresentationUniqueKey = episode.GetPresentationUniqueKey();

                allNewEpisodes.Add(episode);
                episodesInserted++;
                _log.LogTrace("Created episode {EpisodeName}", epMeta.GetName());
            }
        }

        if (newSeasons.Count > 0)
        {
            persistence.SaveItems(newSeasons, ct);
            await ReattachWatchStateAsync(newSeasons, ct).ConfigureAwait(false);
        }

        if (repairedSeasons.Count > 0)
        {
            persistence.SaveItems(repairedSeasons, ct);
            foreach (var season in repairedSeasons)
            {
                libraryManager.RegisterItem(season);
            }
        }

        if (allNewEpisodes.Count > 0)
        {
            persistence.SaveItems(allNewEpisodes, ct);
            await ReattachWatchStateAsync(allNewEpisodes, ct).ConfigureAwait(false);
            if (!series.HasStremioId())
                SettleReattachedState(allNewEpisodes);
        }

        foreach (var (episode, twin) in twins)
        {
            AdoptWatchState(episode, [twin]);
        }

        if (takenBack.Count > 0)
        {
            // The library manager still has the copies that hang under the other series.
            foreach (var (episode, _) in takenBack)
            {
                libraryManager.RegisterItem(episode);
            }

            foreach (var from in takenBack.GroupBy(t => t.From))
            {
                var other = libraryManager.GetItemById(from.Key) as Series;
                _log.LogInformation(
                    "{SeriesName}: took {Count} episode(s) back from {OtherName} ({OtherId}), which was extended with them",
                    series.Name,
                    from.Count(),
                    other?.Name,
                    from.Key
                );

                // Without the mark the series page fills its slots again, as the sync task does.
                if (other is not null && IsLocalSeries(other))
                    ClearTreeSyncedTag(other, ct);
            }
        }

        if (updatedEpisodes.Count > 0)
        {
            // The episodes came fresh from the database, and the library manager caches only new
            // items, so register them: a cached copy would keep serving the placeholder, and
            // saving that copy later would write it back.
            foreach (var group in updatedEpisodes.GroupBy(e => e.ParentId))
            {
                await libraryManager
                    .UpdateItemsAsync(
                        group.ToList(),
                        group.First().GetParent() ?? series,
                        ItemUpdateType.MetadataImport,
                        ct
                    )
                    .ConfigureAwait(false);
            }

            foreach (var episode in updatedEpisodes)
            {
                libraryManager.RegisterItem(episode);
            }
        }

        stopwatch.Stop();

        _log.LogDebug(
            "Sync completed for {SeriesName}: {SeasonsInserted} season(s) and {EpisodesInserted} episode(s) inserted, {EpisodesUpdated} episode(s) updated in {Dur}",
            series.Name,
            seasonsInserted,
            episodesInserted,
            updatedEpisodes.Count,
            stopwatch.Elapsed.TotalSeconds
        );

        return series;
    }

    /// <summary>
    /// Brings an existing Gelato episode up to date with the addon's meta.
    /// </summary>
    /// <remarks>
    /// The tree sync used to skip every episode it had created before, so an episode added
    /// ahead of its release kept the addon's placeholder for good: "Episode 1", no overview, no
    /// runtime, the series backdrop as thumbnail. Only values the meta has are taken, and fields
    /// someone locked are left alone. The runtime is only filled in, since a probe may have
    /// measured a better one, and dates are compared by <see cref="IsNewReleaseTime"/>.
    /// </remarks>
    /// <returns>Whether anything changed, i.e. whether the episode needs to be saved.</returns>
    private bool ApplyEpisodeMeta(Episode episode, StremioMeta meta)
    {
        if (episode.IsLocked)
            return false;

        var locked = episode.LockedFields ?? [];
        var changed = false;

        // Season and episode number: only relevant for an episode the caller found by its path
        // rather than by its number, i.e. one whose numbers were cleared or changed by hand. They
        // have no field of their own to lock, so the lock above is all there is to go by.
        if (meta.Season is { } season && season != episode.ParentIndexNumber)
        {
            episode.ParentIndexNumber = season;
            changed = true;
        }

        if ((meta.Episode ?? meta.Number) is { } number && number != episode.IndexNumber)
        {
            episode.IndexNumber = number;
            changed = true;
        }

        var name = meta.GetName();
        if (
            !string.IsNullOrWhiteSpace(name)
            && name != episode.Name
            && !locked.Contains(MetadataField.Name)
        )
        {
            episode.Name = name;
            changed = true;
        }

        var overview = string.IsNullOrWhiteSpace(meta.Description)
            ? meta.Overview
            : meta.Description;
        if (
            !string.IsNullOrWhiteSpace(overview)
            && overview != episode.Overview
            && !locked.Contains(MetadataField.Overview)
        )
        {
            episode.Overview = overview;
            changed = true;
        }

        if (
            episode.RunTimeTicks is null or 0
            && Utils.ParseToTicks(meta.Runtime) is { } runtime
            && !locked.Contains(MetadataField.Runtime)
        )
        {
            episode.RunTimeTicks = runtime;
            changed = true;
        }

        if (
            meta.GetPremiereDate() is { } premiere
            && IsNewReleaseTime(episode.PremiereDate?.ToUniversalTime(), premiere.ToUniversalTime())
        )
        {
            episode.PremiereDate = premiere;
            episode.EndDate = premiere;
            episode.ProductionYear = premiere.Year;
            changed = true;
        }

        if (
            !string.IsNullOrWhiteSpace(meta.Thumbnail)
            && meta.Thumbnail != episode.GetProviderId("StremioThumb")
        )
        {
            try
            {
                ProviderManagerDecorator.SetRemoteImage(
                    appPaths,
                    episode,
                    ImageType.Primary,
                    null,
                    string.IsNullOrWhiteSpace(meta.Poster) ? meta.Thumbnail : meta.Poster
                );
                // Only recorded once the image is written, so a failed write is retried next run.
                episode.SetProviderId("StremioThumb", meta.Thumbnail);
                changed = true;
            }
            catch (IOException ex)
            {
                // Another sync of the same series is writing the same image; keep the rest.
                _log.LogDebug(ex, "Could not update the image of {EpisodeName}", episode.Name);
            }
        }

        if (
            meta.TvdbEpisodeId() is { } tvdbId
            && tvdbId != episode.GetProviderId(MetadataProvider.Tvdb)
        )
        {
            episode.SetProviderId(MetadataProvider.Tvdb, tvdbId);
            changed = true;
        }

        if (changed)
        {
            episode.DateModified = DateTime.UtcNow;
            episode.DateLastSaved = DateTime.UtcNow;
        }

        return changed;
    }

    /// <summary>
    /// Whether the addon's release time replaces the one an episode has: on another day always,
    /// within the same day only while one of the two is still ahead. The unreleased filter goes by
    /// the time, so a corrected one has to arrive; once both have passed it changes nothing, and
    /// a time of day alone does not rewrite every episode on every run.
    /// </summary>
    private static bool IsNewReleaseTime(DateTime? current, DateTime released)
    {
        if (current?.Date != released.Date)
            return true;

        var now = DateTime.UtcNow;
        return current != released && (current > now || released > now);
    }

    /// <summary>
    /// Pass 1: fixes EndDate on all gelato media items (movies get TMDB digital release date,
    /// series/seasons/episodes get PremiereDate as EndDate).
    /// </summary>
    public async Task SyncReleaseDates(
        Guid userId,
        CancellationToken cancellationToken,
        IProgress<double>? progress = null
    )
    {
        var cfg = GelatoPlugin.Instance!.GetConfig(userId);
        var stremio = cfg.Stremio;
        if (stremio is null)
            return;

        var sentinel = new DateTime(9999, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var now = DateTime.UtcNow;
        const int maxDegreeOfParallelism = 4;

        cancellationToken.ThrowIfCancellationRequested();

        // Picked in the database: a released title is never loaded, and those are nearly the whole
        // library. A locked item keeps the dates it has, like everywhere else the plugin writes
        // metadata (lostb1t/Gelato#73). A null EndDate only means the item is never taken for
        // unreleased, so leaving it is safe.
        var unreleased = idLookup.Unreleased(now);
        var itemIds =
            unreleased.Length == 0
                ? []
                : libraryManager.GetItemIds(
                    new InternalItemsQuery
                    {
                        ItemIds = unreleased,
                        IncludeItemTypes =
                        [
                            BaseItemKind.Movie,
                            BaseItemKind.Series,
                            BaseItemKind.Season,
                            BaseItemKind.Episode,
                        ],
                        // Gelato's own items only: a native item has no EndDate, and writing one gives
                        // a running series an end date and stamps the 9999 sentinel on items whose
                        // premiere date the library does not know. Jellyfin's refresh only fills an
                        // empty EndDate, so those values would stay until a full metadata replace.
                        HasAnyProviderId = new Dictionary<string, string>
                        {
                            ["Stremio"] = string.Empty,
                        },
                    }
                );
        var total = itemIds.Count;
        _log.LogDebug("SyncReleaseDates: loading {Count} unreleased item(s)", total);
        var processed = 0;
        var totalSaved = 0;

        foreach (var batch in libraryManager.LoadInBatches(itemIds))
        {
            cancellationToken.ThrowIfCancellationRequested();
            await SyncBatch(batch).ConfigureAwait(false);
            progress?.Report(100.0 * processed / total);
        }

        async Task SyncBatch(IReadOnlyList<BaseItem> chunk)
        {
            processed += chunk.Count;
            var chunkResults = new System.Collections.Concurrent.ConcurrentBag<BaseItem>();

            await Parallel
                .ForEachAsync(
                    chunk,
                    new ParallelOptions
                    {
                        MaxDegreeOfParallelism = maxDegreeOfParallelism,
                        CancellationToken = cancellationToken,
                    },
                    async (item, ct) =>
                    {
                        try
                        {
                            switch (item)
                            {
                                case Movie movie:
                                    {
                                        var meta = await stremio
                                            .GetMetaAsync(movie)
                                            .ConfigureAwait(false);
                                        if (meta is null)
                                            break;
                                        await EnrichMetaAsync(meta, ct).ConfigureAwait(false);
                                        var endDate =
                                            meta.GetMovieReleaseDate(movie.PremiereDate) ?? sentinel;
                                        if (movie.EndDate == endDate)
                                            break;
                                        movie.EndDate = endDate;
                                        chunkResults.Add(movie);
                                        _log.LogDebug(
                                            "SyncReleaseDates: movie {Name} EndDate → {Date}",
                                            movie.Name,
                                            movie.EndDate?.ToString(
                                                "yyyy-MM-dd",
                                                CultureInfo.InvariantCulture
                                            )
                                        );
                                        break;
                                    }

                                case BaseItem other when other is Series or Season or Episode:
                                    {
                                        var endDate = other.PremiereDate ?? sentinel;
                                        if (other.EndDate == endDate)
                                            break;
                                        other.EndDate = endDate;
                                        chunkResults.Add(other);
                                        break;
                                    }
                            }
                        }
                        catch (Exception ex)
                        {
                            _log.LogError(
                                ex,
                                "SyncReleaseDates: failed for {Name} ({Id})",
                                item.Name,
                                item.Id
                            );
                        }
                    }
                )
                .ConfigureAwait(false);

            if (!chunkResults.IsEmpty)
            {
                var toSave = chunkResults.ToList();
                persistence.SaveItems(toSave, cancellationToken);
                totalSaved += toSave.Count;
            }
        }

        // Unreleased items are checked again on every run, so most of them keep their date.
        _log.LogInformation(
            "SyncReleaseDates completed. Checked {Total} unreleased item(s), EndDate changed for {Count}.",
            processed,
            totalSaved
        );
    }

    /// <summary>
    /// Syncs series trees: fetches new episodes for all continuing series (gelato + local),
    /// and extends local series trees for the first time if ExtendLocalSeriesTrees is enabled.
    /// </summary>
    public async Task SyncSeriesTrees(
        Guid userId,
        CancellationToken cancellationToken,
        IProgress<double>? progress = null
    )
    {
        var cfg = GelatoPlugin.Instance!.GetConfig(userId);
        var stremio = cfg.Stremio;
        if (stremio is null)
            return;

        var gelatoProviders = new Dictionary<string, string>
        {
            { "Stremio", string.Empty },
            { "stremio", string.Empty },
        };

        // Before anything below extends or cleans a local tree: the clean-up deletes what it
        // finds there.
        await ReturnTakenEpisodesAsync(cfg, stremio, gelatoProviders, cancellationToken)
            .ConfigureAwait(false);

        var continuingGelatoSeries = libraryManager
            .GetItemList(
                new InternalItemsQuery
                {
                    IncludeItemTypes = [BaseItemKind.Series],
                    SeriesStatuses = [SeriesStatus.Continuing],
                    HasAnyProviderId = gelatoProviders,
                }
            )
            .OfType<Series>()
            .ToList();

        var continuingLocalSeries = cfg.ExtendLocalSeriesTrees
            ? libraryManager
                .GetItemList(
                    new InternalItemsQuery
                    {
                        IncludeItemTypes = [BaseItemKind.Series],
                        SeriesStatuses = [SeriesStatus.Continuing],
                    }
                )
                .OfType<Series>()
                .Where(s =>
                    !s.HasStremioId()
                    && !s.IsChannelItem()
                    && GelatoStremioProvider.HasMetaId(s.ProviderIds)
                    && ExtendsLocalTree(cfg, s)
                )
                .ToList()
            : [];

        var continuingSeries = continuingGelatoSeries.Concat(continuingLocalSeries).ToList();

        var total = continuingSeries.Count;
        var i = 0;
        var failed = 0;
        var noMeta = 0;

        await Parallel.ForEachAsync(
            continuingSeries,
            new ParallelOptions
            {
                MaxDegreeOfParallelism = 4,
                CancellationToken = cancellationToken,
            },
            async (series, ct) =>
            {
                try
                {
                    var meta = await stremio.GetMetaAsync(series).ConfigureAwait(false);
                    if (meta is null)
                        Interlocked.Increment(ref noMeta);
                    else
                    {
                        var isLocal = !series.HasStremioId();
                        await SyncSeriesTreesAsync(
                                cfg,
                                meta,
                                ct,
                                existingSeries: isLocal ? series : null
                            )
                            .ConfigureAwait(false);
                    }
                }
                catch (Exception ex)
                {
                    Interlocked.Increment(ref failed);
                    _log.LogError(
                        ex,
                        "SyncSeriesTrees: tree sync failed for {Name} ({Id})",
                        series.Name,
                        series.Id
                    );
                }
                finally
                {
                    if (total > 0)
                        progress?.Report(100.0 * Interlocked.Increment(ref i) / total);
                }
            }
        );

        _log.LogInformation(
            "SyncSeriesTrees: continuing series synced: {SeriesCount}, no meta: {NoMeta}, failed: {Failed}.",
            continuingSeries.Count - noMeta - failed,
            noMeta,
            failed
        );

        if (cfg.ExtendLocalSeriesTrees)
        {
            await SyncLocalSeriesTreesAsync(cfg, stremio, cancellationToken, progress, i, total)
                .ConfigureAwait(false);
        }

        CleanVirtualTreeItems(cfg, cancellationToken);
    }

    /// <summary>
    /// Gives a Gelato series the episodes back that a local series of the same show was extended
    /// with.
    /// </summary>
    /// <remarks>
    /// Until the episodes of a local tree had paths of their own (see
    /// <see cref="VirtualEpisodePath"/>), extending a local series beside the addon's series of the
    /// same show moved that series' episodes under the local one. Syncing the Gelato series takes
    /// them back, and the task only syncs a continuing series, so this does it for the others.
    /// The local series loses its mark with them and is extended again by what follows.
    /// </remarks>
    private async Task ReturnTakenEpisodesAsync(
        PluginConfiguration cfg,
        GelatoStremioProvider stremio,
        Dictionary<string, string> gelatoProviders,
        CancellationToken ct
    )
    {
        // Most libraries have no extended local series, and then nothing is loaded.
        var localSeries = libraryManager
            .LoadByIds(idLookup.LocalSeriesWithStremioItems())
            .OfType<Series>()
            .Where(s => !s.HasStremioId() && IsLocalSeries(s))
            .ToList();
        if (localSeries.Count == 0)
            return;

        var gelatoSeries = libraryManager
            .GetItemList(
                new InternalItemsQuery
                {
                    IncludeItemTypes = [BaseItemKind.Series],
                    HasAnyProviderId = gelatoProviders,
                }
            )
            .OfType<Series>()
            .Where(s => s.HasStremioId() && !IsLocalSeries(s))
            .ToList();
        if (gelatoSeries.Count == 0)
            return;

        string[] showIds = ["Imdb", "Tmdb", "Tvdb"];
        foreach (var local in localSeries)
        {
            ct.ThrowIfCancellationRequested();

            var twin = gelatoSeries.FirstOrDefault(g =>
                showIds.Any(p =>
                    local.GetProviderId(p) is { Length: > 0 } id
                    && string.Equals(g.GetProviderId(p), id, StringComparison.OrdinalIgnoreCase)
                )
            );
            if (twin is null)
                continue;

            var taken = libraryManager
                .GetItemList(
                    new InternalItemsQuery
                    {
                        AncestorIds = [local.Id],
                        IncludeItemTypes = [BaseItemKind.Episode],
                        HasAnyProviderId = gelatoProviders,
                        Recursive = true,
                        IsDeadPerson = true,
                    }
                )
                .Any(e =>
                    !e.IsStremioNonPrimary()
                    && (
                        e.Path?.StartsWith("gelato://stub/", StringComparison.OrdinalIgnoreCase)
                        ?? false
                    )
                );
            if (!taken)
                continue;

            try
            {
                var meta = await stremio.GetMetaAsync(twin).ConfigureAwait(false);
                if (meta is not null)
                {
                    await SyncSeriesTreesAsync(cfg, meta, ct, existingSeries: twin)
                        .ConfigureAwait(false);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _log.LogError(
                    ex,
                    "SyncSeriesTrees: could not give {Name} ({Id}) its episodes back from {LocalId}",
                    twin.Name,
                    twin.Id,
                    local.Id
                );
            }
        }
    }

    private async Task SyncLocalSeriesTreesAsync(
        PluginConfiguration cfg,
        GelatoStremioProvider stremio,
        CancellationToken ct,
        IProgress<double>? progress,
        int progressOffset,
        int progressTotal
    )
    {
        var localSeries = libraryManager
            .GetItemList(new InternalItemsQuery { IncludeItemTypes = [BaseItemKind.Series] })
            .OfType<Series>()
            .Where(s =>
                !s.HasStremioId()
                && !s.IsChannelItem()
                && s.Status != SeriesStatus.Continuing // continuing handled in pass 2
                && GelatoStremioProvider.HasMetaId(s.ProviderIds)
                && ExtendsLocalTree(cfg, s)
            )
            .ToList();

        // A series that has its tree is synced like any other: an ended show still gets back an
        // episode whose file was removed, and what its meta has gained since. Its shadowed
        // episodes go first, which needs no meta.
        foreach (var series in localSeries.Where(HasExtendedTree))
        {
            ct.ThrowIfCancellationRequested();
            RemoveShadowedEpisodes(series, ct);
        }

        _log.LogInformation(
            "SyncSeriesTrees: {Count} local (non-gelato, non-continuing) series to check.",
            localSeries.Count
        );
        var extended = 0;
        var failed = 0;
        var scanned = 0;

        var total = progressTotal + localSeries.Count;
        var i = progressOffset;

        foreach (var series in localSeries)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                // Left to the next run, as the series page does. The scan saves its own copy of
                // the series after its metadata refresh, which writes over the mark set here: the
                // series kept its tree but was synced again on every run and page open.
                if (IsBeingScanned(series))
                {
                    scanned++;
                    continue;
                }

                var meta = await stremio.GetMetaAsync(series).ConfigureAwait(false);
                if (meta is not null)
                {
                    await SyncSeriesTreesAsync(cfg, meta, ct, existingSeries: series)
                        .ConfigureAwait(false);
                    extended++;

                    // Mark as synced, so the series page leaves the tree alone. A series synced
                    // before carries the mark already; adding it twice would show the tag twice
                    // on the item. The series came from the database, so the
                    // library manager's copy is the one from before the mark: register it, or
                    // the series page keeps extending the tree it already has, and the clean-up
                    // would later write the unmarked copy back.
                    if (
                        !(
                            series.Tags?.Contains(TreeSyncedTag, StringComparer.OrdinalIgnoreCase)
                            ?? false
                        )
                    )
                    {
                        series.Tags = [.. (series.Tags ?? []), TreeSyncedTag];
                        persistence.SaveItems([series], ct);
                        libraryManager.RegisterItem(series);
                    }
                }
            }
            catch (Exception ex)
            {
                failed++;
                _log.LogError(
                    ex,
                    "SyncSeriesTrees: virtual tree sync failed for {Name} ({Id})",
                    series.Name,
                    series.Id
                );
            }
            finally
            {
                if (total > 0)
                    progress?.Report(100.0 * ++i / total);
            }
        }

        if (localSeries.Count > 0)
            _log.LogInformation(
                "SyncSeriesTrees: local series synced: {Extended}, no meta: {NoMeta}, failed: {Failed}, being scanned: {Scanned}.",
                extended,
                localSeries.Count - extended - failed - scanned,
                failed,
                scanned
            );
    }

    public void CleanVirtualTreeItem(Series series, CancellationToken ct)
    {
        // The series page runs this on every visit. Loading all of a big series' episodes to find
        // none to remove took 5 to 8 seconds on a library of 240k episodes; two indexed lookups
        // answer it. Nothing Gelato added below the series and no sync mark: nothing to clean.
        if (
            !idLookup.AnyStremioItemUnder(series.Id)
            && series.Tags?.Contains(TreeSyncedTag, StringComparer.OrdinalIgnoreCase) != true
        )
            return;

        var allEpisodes = libraryManager
            .GetItemList(
                new InternalItemsQuery
                {
                    IncludeItemTypes = [BaseItemKind.Episode],
                    AncestorIds = [series.Id],
                    OrderBy = LibraryLoads.SeparateQueries,
                }
            )
            .OfType<Episode>()
            .ToList();

        // Only what Gelato itself put there. A file-backed episode belongs to the library that
        // scanned it, whatever provider ids it picked up along the way: Gelato's metadata
        // providers used to leave their Stremio id on local episodes, and removing those took the
        // show's own episodes out of the library — with the seasons they emptied — while the files
        // stayed on disk, so only a rescan of the library brought them back (lostb1t/Gelato#153).
        var virtualEpisodes = allEpisodes
            .Where(ep => ep.HasStremioId() && !ep.IsFileProtocol)
            .ToList();

        // With no episode to remove the rest still runs: a season Gelato added can be left empty,
        // when its episodes went back to the Gelato series they were taken from, and the mark has
        // to go, since it is what makes the series page skip the series.
        var virtualEpIds = virtualEpisodes.Select(e => e.Id).ToHashSet();
        var seasonsWithRemainingEpisodes = allEpisodes
            .Where(ep => !virtualEpIds.Contains(ep.Id))
            .Select(ep => ep.SeasonId)
            .ToHashSet();

        if (virtualEpisodes.Count > 0)
        {
            _log.LogDebug(
                "CleanVirtualTreeItem: removing {EpCount} virtual episodes from {SeriesName}.",
                virtualEpisodes.Count,
                series.Name
            );
        }

        foreach (var ep in virtualEpisodes)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                libraryManager.DeleteItem(ep, new DeleteOptions { DeleteFileLocation = false });
            }
            catch (Exception ex)
            {
                _log.LogError(
                    ex,
                    "CleanVirtualTreeItem: failed to delete episode {Name} ({Id})",
                    ep.Name,
                    ep.Id
                );
            }
        }

        var allSeasons = libraryManager
            .GetItemList(
                new InternalItemsQuery
                {
                    IncludeItemTypes = [BaseItemKind.Season],
                    ParentId = series.Id,
                }
            )
            .OfType<Season>()
            .ToList();

        foreach (var season in allSeasons)
        {
            ct.ThrowIfCancellationRequested();
            if (seasonsWithRemainingEpisodes.Contains(season.Id))
                continue;

            // A season of the local series itself stays, even with nothing left below it: the
            // library owns it, and the next scan would only have to find it again.
            if (!season.HasStremioId())
                continue;

            try
            {
                libraryManager.DeleteItem(season, new DeleteOptions { DeleteFileLocation = false });
                _log.LogDebug(
                    "CleanVirtualTreeItem: deleted empty season {Name} ({Id})",
                    season.Name,
                    season.Id
                );
            }
            catch (Exception ex)
            {
                _log.LogError(
                    ex,
                    "CleanVirtualTreeItem: failed to delete season {Name} ({Id})",
                    season.Name,
                    season.Id
                );
            }
        }

        ClearTreeSyncedTag(series, ct);
    }

    /// <summary>Takes the sync task's mark off a series, if it carries one.</summary>
    private void ClearTreeSyncedTag(Series series, CancellationToken ct)
    {
        if (
            series.Tags is not { } tags
            || !tags.Contains(TreeSyncedTag, StringComparer.OrdinalIgnoreCase)
        )
            return;

        // The user can delete the series while its tree is being taken off. Saving it then writes
        // the deleted row back, with no path, library or episodes. The database, not the cache:
        // Jellyfin deletes the row before it drops the cached item.
        if (libraryManager.RetrieveItem(series.Id) is null)
        {
            _log.LogDebug(
                "ClearTreeSyncedTag: {SeriesName} ({Id}) was deleted meanwhile, not saving it.",
                series.Name,
                series.Id
            );
            return;
        }

        series.Tags =
        [
            .. tags.Where(t => !t.Equals(TreeSyncedTag, StringComparison.OrdinalIgnoreCase)),
        ];
        persistence.SaveItems([series], ct);
        libraryManager.RegisterItem(series);
    }

    /// <summary>
    /// Takes the added seasons and episodes off the local series that are not to have them: all of
    /// them with the setting off, those in the libraries it leaves alone with it on.
    /// </summary>
    private void CleanVirtualTreeItems(PluginConfiguration cfg, CancellationToken ct)
    {
        if (cfg.ExtendLocalSeriesTrees && cfg.ExtendLocalSeriesTreesExcept.Count == 0)
            return;

        // CleanVirtualTreeItem has nothing to do for any other series.
        var localSeries = libraryManager
            .LoadByIds(
                [
                    .. idLookup
                        .LocalSeriesWithStremioItems()
                        .Union(idLookup.WithTag(TreeSyncedTag)),
                ]
            )
            .OfType<Series>()
            .Where(s =>
                string.IsNullOrEmpty(s.GetProviderId("Stremio")) && !ExtendsLocalTree(cfg, s)
            )
            .ToList();

        foreach (var series in localSeries)
        {
            ct.ThrowIfCancellationRequested();
            CleanVirtualTreeItem(series, ct);
        }
    }

    /// <summary>
    /// Clears the watch state of items that are about to be purged.
    /// </summary>
    /// <remarks>
    /// Only the purge uses this. Ordinary deletion leaves watch state alone, the way Jellyfin does
    /// for every item: the rows are parked rather than deleted, and come back if the item does. A
    /// purge is the one place where that is the wrong answer, because "remove all gelato items" is
    /// asking for a clean slate and the next catalog import would otherwise hand every play position
    /// straight back.
    ///
    /// The rows are zeroed rather than deleted, which needs no database access: SaveUserData writes
    /// one row per user data key, so what gets parked on deletion carries nothing.
    ///
    /// Cancellation is checked before each item. Items already cleared when the purge is cancelled
    /// stay cleared and undeleted; running the purge again finishes the job.
    /// </remarks>
    public void ForgetWatchState(IEnumerable<BaseItem> items, CancellationToken ct)
    {
        var users = userManager.GetUsers().ToList();
        if (users.Count == 0)
        {
            return;
        }

        var cleared = 0;
        var itemCount = 0;

        foreach (var item in items)
        {
            ct.ThrowIfCancellationRequested();
            itemCount++;

            foreach (var user in users)
            {
                try
                {
                    if (userDataManager.GetUserData(user, item) is not { } data || IsBlank(data))
                    {
                        continue;
                    }

                    data.Played = false;
                    data.PlayCount = 0;
                    data.PlaybackPositionTicks = 0;
                    data.IsFavorite = false;
                    data.LastPlayedDate = null;
                    data.Likes = null;
                    data.Rating = null;
                    data.AudioStreamIndex = null;
                    data.SubtitleStreamIndex = null;

                    userDataManager.SaveUserData(
                        user,
                        item,
                        data,
                        UserDataSaveReason.UpdateUserData,
                        ct
                    );
                    cleared++;
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    // Never let this block the deletion the user asked for.
                    _log.LogWarning(
                        ex,
                        "Could not clear watch state for {Name} ({Id})",
                        item.Name,
                        item.Id
                    );
                }
            }
        }

        if (cleared > 0)
        {
            // One row per item and user, so this is not an item count.
            _log.LogInformation(
                "Cleared {Rows} watch state row(s) for {Items} item(s) across {Users} user(s) being deleted",
                cleared,
                itemCount,
                users.Count
            );
        }
    }

    private static bool IsBlank(UserItemData data) =>
        !data.Played
        && data.PlayCount == 0
        && data.PlaybackPositionTicks == 0
        && !data.IsFavorite
        && data.LastPlayedDate is null
        && data.Likes is null
        && data.Rating is null;

    /// <summary>
    /// Reattaches watch state that Jellyfin parked on the detached-user-data placeholder the last
    /// time these items were removed.
    /// </summary>
    /// <remarks>
    /// Deleting an item does not delete its user data: Jellyfin moves the rows onto a placeholder
    /// item and stamps a retention date. It reattaches them again from
    /// <c>MetadataService.SaveItemAsync</c>, but only on an item's very first refresh
    /// (<c>DateLastRefreshed == DateTime.MinValue</c>). Gelato writes items straight through
    /// <see cref="IItemPersistenceService"/> with <c>DateLastRefreshed</c> already stamped, so that
    /// hook never fires for us — which is why a bulk removal (the Jellyfin 12 upgrade migration,
    /// <c>PurgeGelatoTask</c>) used to leave every resume position, played flag and favourite
    /// orphaned even after the catalogs were re-imported.
    ///
    /// Rows are matched on user data keys — the imdb/tmdb/tvdb ids, falling back to the item id —
    /// and Gelato item ids are a deterministic hash of path and type, so a re-imported item
    /// reproduces the exact keys it had before it was removed.
    /// </remarks>
    private async Task ReattachWatchStateAsync(IEnumerable<BaseItem> items, CancellationToken ct)
    {
        var reattached = 0;

        foreach (var item in items)
        {
            ct.ThrowIfCancellationRequested();

            // Stream rows copy the provider ids of the item they hang off, so they resolve to the
            // same user data keys. Reattaching onto one would move the watch state to a row the
            // user never sees.
            if (item.IsStremioNonPrimary())
                continue;

            var before = item.UserData?.Count ?? 0;

            try
            {
                await persistence.ReattachUserDataAsync(item, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                // Jellyfin does not resolve key collisions here, so if the item already holds a row
                // for one of these keys the update violates the primary key. That row is newer than
                // anything on the placeholder, so leaving it untouched is the right outcome.
                _log.LogWarning(
                    ex,
                    "Could not reattach watch state for {Name} ({Id})",
                    item.Name,
                    item.Id
                );
                continue;
            }

            if ((item.UserData?.Count ?? 0) > before)
                reattached++;
        }

        if (reattached > 0)
            _log.LogDebug("Reattached watch state for {Count} item(s)", reattached);
    }

    /// <summary>
    /// Saves the watch state an episode just added to a local series got back, without a resume
    /// position that lies past its end.
    /// </summary>
    /// <remarks>
    /// Jellyfin keeps the watch state of a removed file of several episodes (S01E01-E02) under the
    /// number of the first, so Gelato's episode for that one gets it back. Stopped in a later
    /// episode, the position is one this episode does not have. The rest of the state stays.
    /// It is saved in any case: Jellyfin's listings show the state it cached for the episode's id
    /// before the file came, until the next save. That also evens out the rows under the
    /// episode's other keys, which <see cref="MultiEpisodeFileWatchState"/> does not know.
    /// </remarks>
    private void SettleReattachedState(IEnumerable<Episode> episodes)
    {
        foreach (var added in episodes.Where(e => e.UserData?.Count > 0))
        {
            // The library manager's copy, or it would go on showing what it read before a save.
            var episode = libraryManager.GetItemById(added.Id) as Episode ?? added;
            episode.UserData = added.UserData;

            foreach (var userId in added.UserData.Select(d => d.UserId).Distinct().ToList())
            {
                try
                {
                    if (
                        userManager.GetUserById(userId) is not { } user
                        || userDataManager.GetUserData(user, episode) is not { } data
                    )
                        continue;

                    var pastTheEnd =
                        episode.RunTimeTicks is > 0
                        && data.PlaybackPositionTicks >= episode.RunTimeTicks;
                    if (pastTheEnd)
                        data.PlaybackPositionTicks = 0;
                    userDataManager.SaveUserData(
                        user,
                        episode,
                        data,
                        UserDataSaveReason.UpdateUserData,
                        CancellationToken.None
                    );
                    if (pastTheEnd)
                    {
                        _log.LogDebug(
                            "Dropped a resume position past the end of {Name} ({Id})",
                            episode.Name,
                            episode.Id
                        );
                    }
                }
                catch (Exception ex)
                {
                    _log.LogWarning(
                        ex,
                        "Could not settle the watch state of {Name} ({Id})",
                        episode.Name,
                        episode.Id
                    );
                }
            }
        }
    }

    private async Task<BaseItem?> SaveItemAsync(BaseItem item, Folder parent, CancellationToken ct)
    {
        return (await SaveItemsAsync([item], parent, ct).ConfigureAwait(false)).FirstOrDefault();
    }

    private async Task<List<BaseItem>> SaveItemsAsync(
        IEnumerable<BaseItem> items,
        Folder parent,
        CancellationToken ct
    )
    {
        var baseItems = items.ToList();
        foreach (var item in baseItems)
        {
            var now = DateTime.UtcNow;
            item.DateModified = now;
            item.DateLastRefreshed = now;
            item.DateLastSaved = now;

            item.Id = libraryManager.GetNewItemId(item.Path, item.GetType());
            item.PresentationUniqueKey = item.CreatePresentationUniqueKey();

            parent.AddChild(item);
        }

        persistence.SaveItems(baseItems, CancellationToken.None);
        await ReattachWatchStateAsync(baseItems, ct).ConfigureAwait(false);
        return baseItems;
    }

    public BaseItem? IntoBaseItem(StremioMeta meta, string? path = null)
    {
        BaseItem item;

        var id = meta.Id;

        switch (meta.Type)
        {
            case StremioMediaType.Series:
                item = new Series { };
                break;

            case StremioMediaType.Movie:
                item = new Movie { };
                break;

            case StremioMediaType.Episode:
                item = new Episode { };
                break;
            default:
                _log.LogWarning("unsupported type {type}", meta.Type);
                return null;
        }

        item.Name = meta.GetName();

        item.PremiereDate = meta.GetPremiereDate();

        // Always set EndDate so it's never NULL — NULL breaks MaxEndDate filtering (SQL NULL semantics).
        // Movies: use digital release date (TMDB type-4); sentinel 9999 means not released yet.
        // Without a digital date the PremiereDate becomes the EndDate once TMDB lists a watch
        // provider or the premiere is old enough (StremioMeta.GetMovieReleaseDate), so media
        // without a digital release date is not hidden by the unreleased filter for good.
        // Series/Season/Episode: use premiere/firstAired date; sentinel 9999 means not yet known.
        {
            var sentinel = new DateTime(9999, 1, 1, 0, 0, 0, DateTimeKind.Utc);
            item.EndDate =
                meta.Type == StremioMediaType.Movie
                    ? meta.GetMovieReleaseDate(item.PremiereDate) ?? sentinel
                    : meta.GetPremiereDate() ?? sentinel;
        }

        item.ProductionYear = meta.GetYear();
        item.Path = path ?? $"gelato://stub/{id}";

        // Provider IDs — skip for episodes since the parent series IMDB id is used there
        if (meta.Type is not StremioMediaType.Episode && !string.IsNullOrWhiteSpace(id))
        {
            var providerMappings = new (string Prefix, string Provider, bool StripPrefix)[]
            {
                ("tmdb:", nameof(MetadataProvider.Tmdb), true),
                ("tt", nameof(MetadataProvider.Imdb), false),
                ("anidb:", "AniDB", true),
                ("kitsu:", "Kitsu", true),
                ("mal:", "Mal", true),
                ("anilist:", "Anilist", true),
                ("tvdb:", nameof(MetadataProvider.Tvdb), true),
                ("tvmaze:", nameof(MetadataProvider.TvMaze), true),
            };

            foreach (var (prefix, prov, stripPrefix) in providerMappings)
            {
                if (!id.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                    continue;

                var providerId = stripPrefix ? id[prefix.Length..] : id;
                item.SetProviderId(prov, providerId);
                break;
            }
        }

        if (!string.IsNullOrWhiteSpace(meta.ImdbId))
            item.SetProviderId(MetadataProvider.Imdb, meta.ImdbId);

        if (meta.KnownTmdbId is not null)
            item.SetProviderId(MetadataProvider.Tmdb, meta.KnownTmdbId);

        // A series' TVDB id sets its presentation key (EnrichMetaAsync).
        if (
            meta.Type is StremioMediaType.Series
            && !string.IsNullOrWhiteSpace(meta.TvdbIdExtra)
            && !item.HasProviderId(MetadataProvider.Tvdb)
        )
        {
            item.SetProviderId(MetadataProvider.Tvdb, meta.TvdbIdExtra);
        }

        // Fall back to the catalog id when ImdbId is absent OR blank. Addons
        // commonly emit "imdb_id": "" rather than omitting the field, and `??`
        // does not treat an empty string as missing - so a meta carrying a
        // perfectly good id (e.g. "tmdb:456173") reached StremioUri with "".
        var externalId = !string.IsNullOrWhiteSpace(meta.ImdbId) ? meta.ImdbId : id;

        // Every caller of IntoBaseItem already skips a null return, so honour
        // that contract instead of throwing: an exception here aborts the whole
        // request and takes every other result with it.
        if (string.IsNullOrWhiteSpace(externalId))
        {
            _log.LogWarning(
                "Skipping meta with no usable external id: {Name} ({Type})",
                meta.GetName(),
                meta.Type
            );
            return null;
        }

        var stremioUri = new StremioUri(meta.Type, externalId);
        item.SetProviderId("Stremio", stremioUri.ExternalId);

        item.Overview = meta.Description ?? meta.Overview;

        if (meta.ImdbRating.HasValue)
            item.CommunityRating = meta.ImdbRating;

        if (!string.IsNullOrWhiteSpace(meta.Country))
            item.ProductionLocations =
            [
                CultureInfo.InvariantCulture.TextInfo.ToTitleCase(meta.Country.ToLowerInvariant()),
            ];

        if (!string.IsNullOrWhiteSpace(meta.App_Extras?.Certification))
            item.OfficialRating = meta.App_Extras.Certification;

        if (meta.Type is StremioMediaType.Movie or StremioMediaType.Series)
        {
            if (!string.IsNullOrWhiteSpace(meta.Runtime))
                item.RunTimeTicks = Utils.ParseToTicks(meta.Runtime);

            var genres = (meta.Genres ?? meta.Genre) ?? [];
            item.Genres = genres.Where(g => !string.IsNullOrWhiteSpace(g)).ToArray();
        }

        if (item is Episode ep)
        {
            ep.IndexNumber = meta.Episode ?? meta.Number;
            ep.ParentIndexNumber = meta.Season;
            if (!string.IsNullOrWhiteSpace(meta.Runtime))
                ep.RunTimeTicks = Utils.ParseToTicks(meta.Runtime);
            if (!string.IsNullOrWhiteSpace(meta.Thumbnail))
                ep.SetProviderId("StremioThumb", meta.Thumbnail);
            var tvdbId = meta.TvdbEpisodeId();
            if (tvdbId is not null)
                ep.SetProviderId(MetadataProvider.Tvdb, tvdbId);
        }

        if (item is Series series)
        {
            series.Status = meta.GetStatus() switch
            {
                StremioStatus.Continuing => SeriesStatus.Continuing,
                StremioStatus.Ended => SeriesStatus.Ended,
                StremioStatus.Upcoming => SeriesStatus.Unreleased,
                _ => null,
            };
        }

        item.IsVirtualItem = false;
        item.DateModified = DateTime.UtcNow;
        item.DateLastSaved = DateTime.UtcNow;
        item.DateCreated = DateTime.UtcNow;
        item.Id = libraryManager.GetNewItemId(item.Path, item.GetType());
        item.PresentationUniqueKey = item.CreatePresentationUniqueKey();

        var primaryImage = meta.Poster ?? meta.Thumbnail;
        if (!string.IsNullOrWhiteSpace(primaryImage))
            ProviderManagerDecorator.SetRemoteImage(
                appPaths,
                item,
                ImageType.Primary,
                null,
                primaryImage
            );

        return item;
    }

    /// <summary>
    /// Enriches <paramref name="meta"/> from TMDB: a movie with digital release dates when
    /// <c>App_Extras.ReleaseDates</c> is not yet populated, a series with its TVDB id when the
    /// meta has none.
    /// </summary>
    /// <remarks>
    /// A series' presentation key, which its seasons and episodes are listed by, is its TVDB id
    /// when it has one. Inserted without it, the refresh after the insert sets it and the key
    /// changes, and until the children are saved with the new key the series lists none or some
    /// of them.
    /// </remarks>
    public async Task EnrichMetaAsync(StremioMeta meta, CancellationToken ct)
    {
        var stremio = GelatoPlugin.Instance?.Configuration.Stremio;
        if (stremio is null)
            return;

        if (meta.Type == StremioMediaType.Series)
        {
            var ids = meta.GetProviderIds();
            if (
                !ids.ContainsKey(nameof(MetadataProvider.Tvdb))
                && ids.TryGetValue(nameof(MetadataProvider.Tmdb), out var tmdbId)
            )
            {
                meta.TvdbIdExtra = await stremio
                    .GetCachedTvdbIdFromTmdbAsync(tmdbId, ct)
                    .ConfigureAwait(false);
            }

            return;
        }

        if (meta.Type != StremioMediaType.Movie)
            return;

        if (meta.App_Extras?.ReleaseDates is not null)
            return;

        await stremio.EnrichDigitalReleaseDateAsync(meta, ct).ConfigureAwait(false);
    }
}
