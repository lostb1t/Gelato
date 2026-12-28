using System.Text.Json;
using Gelato.Decorators;
using Jellyfin.Database.Implementations;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Extensions;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Playlists;
using Microsoft.EntityFrameworkCore;

namespace Gelato.Services;

/// <summary>
/// Item ids found through an index, for queries Jellyfin would otherwise answer with a scan.
/// </summary>
/// <remarks>
/// Jellyfin turns a tag filter into a correlated EXISTS on every row the rest of the query leaves,
/// and a provider id into <c>ProviderId || ':' || ProviderValue</c>, which no index serves. The
/// stream rows below a series were found by walking every non-folder item, people included:
/// 65 ms a lookup on a library of 35k items, and a search with an owned series ran four. Asking
/// for the ids first and loading those by primary key takes about a millisecond, and most lookups
/// find no ids at all.
/// </remarks>
public sealed class ItemIdLookup(IDbContextFactory<JellyfinDbContext> dbFactory)
{
    private static readonly string StreamTagCleanValue = GelatoManager.StreamTag.GetCleanValue();

    private const int ManyLinks = 25;

    private static readonly string SeriesType = typeof(Series).FullName!;

    private static readonly string[] MediaTypes =
    [
        typeof(Movie).FullName!,
        SeriesType,
        typeof(Season).FullName!,
        typeof(Episode).FullName!,
    ];

    private static readonly string[] VideoTypes =
    [
        typeof(Movie).FullName!,
        typeof(Episode).FullName!,
    ];

    private static readonly string[] StremioProviders = ["Stremio", "stremio"];

    /// <summary>The ids of the stream rows below any of <paramref name="ancestorIds"/>.</summary>
    public Guid[] StreamRowsUnder(IReadOnlyList<Guid> ancestorIds)
    {
        using var db = dbFactory.CreateDbContext();
        return db
            .AncestorIds.AsNoTracking()
            .Where(a => ancestorIds.Contains(a.ParentItemId))
            .Join(db.ItemValuesMap, a => a.ItemId, m => m.ItemId, (a, m) => m)
            .Where(m =>
                m.ItemValue.Type == ItemValueType.Tags
                && m.ItemValue.CleanValue == StreamTagCleanValue
            )
            .Select(m => m.ItemId)
            .Distinct()
            .ToArray();
    }

    /// <summary>
    /// The ids of the stream rows an older Gelato left half done: not yet a version of their
    /// movie/episode (no owner), or owned but without a refresh stamp.
    /// </summary>
    /// <remarks>
    /// Ids only, so the caller loads them in batches: a library of 95k episodes used to be
    /// materialised whole, stream rows or not, on every start.
    /// </remarks>
    public Guid[] LegacyStreamRows()
    {
        using var db = dbFactory.CreateDbContext();
        return db
            .ItemValuesMap.AsNoTracking()
            .Where(m =>
                m.ItemValue.Type == ItemValueType.Tags
                && m.ItemValue.CleanValue == StreamTagCleanValue
                && (
                    m.Item.PrimaryVersionId == null
                    || m.Item.DateLastRefreshed == null
                    || m.Item.DateLastRefreshed == DateTime.MinValue
                )
            )
            .Select(m => m.ItemId)
            .Distinct()
            .ToArray();
    }

    /// <summary>
    /// The ids of the movies, series, seasons and episodes with a Stremio id that are not released
    /// at <paramref name="now"/> or have no release date, without the locked ones.
    /// </summary>
    public Guid[] Unreleased(DateTime now)
    {
        using var db = dbFactory.CreateDbContext();
        return db
            .BaseItems.AsNoTracking()
            .Where(i =>
                MediaTypes.Contains(i.Type)
                && !i.IsLocked
                && (i.EndDate == null || i.EndDate > now)
                && i.Provider!.Any(p =>
                    StremioProviders.Contains(p.ProviderId) && p.ProviderValue != ""
                )
            )
            .Select(i => i.Id)
            .ToArray();
    }

    /// <summary>
    /// The movies and episodes <see cref="ItemClassifiers.IsStremioNonPrimary"/> holds for: stream
    /// rows, other versions and virtual items with a Stremio id, each with the movie/episode it is
    /// a version of.
    /// </summary>
    public IReadOnlyList<(Guid Id, Guid? PrimaryId)> StremioNonPrimaries()
    {
        using var db = dbFactory.CreateDbContext();
        return db
            .BaseItems.AsNoTracking()
            .Where(i =>
                VideoTypes.Contains(i.Type)
                && i.Provider!.Any(p =>
                    StremioProviders.Contains(p.ProviderId) && p.ProviderValue != ""
                )
                && (
                    i.PrimaryVersionId != null
                    || i.IsVirtualItem
                    || db.ItemValuesMap.Any(m =>
                        m.ItemId == i.Id
                        && m.ItemValue.Type == ItemValueType.Tags
                        && m.ItemValue.CleanValue == StreamTagCleanValue
                    )
                )
            )
            .Select(i => new { i.Id, i.PrimaryVersionId })
            .AsEnumerable()
            .Select(i => (i.Id, i.PrimaryVersionId))
            .ToList();
    }

    /// <summary>The ids of the items any collection or playlist names.</summary>
    public HashSet<Guid> InCollectionsAndPlaylists()
    {
        using var db = dbFactory.CreateDbContext();
        return db
            .LinkedChildren.AsNoTracking()
            .Where(l => l.Parent!.Type == BoxSetType || l.Parent!.Type == PlaylistType)
            .Select(l => l.ChildId)
            .Distinct()
            .ToHashSet();
    }

    /// <summary>
    /// The ids of the series without a Stremio id that have something with one below them: local
    /// series Gelato extended.
    /// </summary>
    public Guid[] LocalSeriesWithStremioItems()
    {
        using var db = dbFactory.CreateDbContext();
        return db
            .BaseItems.AsNoTracking()
            .Where(s =>
                s.Type == SeriesType
                && !s.Provider!.Any(p =>
                    StremioProviders.Contains(p.ProviderId) && p.ProviderValue != ""
                )
                && db.AncestorIds.Any(a =>
                    a.ParentItemId == s.Id
                    && db.BaseItemProviders.Any(p =>
                        p.ItemId == a.ItemId
                        && StremioProviders.Contains(p.ProviderId)
                        && p.ProviderValue != ""
                    )
                )
            )
            .Select(s => s.Id)
            .ToArray();
    }

    /// <summary>
    /// Whether the item has so many versions or members that loading it with one joined query is
    /// expensive (<see cref="LibraryLoads"/>).
    /// </summary>
    public bool HasManyLinks(Guid itemId)
    {
        using var db = dbFactory.CreateDbContext();
        return db.LinkedChildren.AsNoTracking().Count(l => l.ParentId == itemId) > ManyLinks;
    }

    /// <summary>The titles with so many versions that a joined query for them is expensive.</summary>
    public IReadOnlySet<Guid> WithManyVersions()
    {
        using var db = dbFactory.CreateDbContext();
        return db
            .LinkedChildren.AsNoTracking()
            .Where(l =>
                l.ChildType == LinkedChildType.LinkedAlternateVersion
                || l.ChildType == LinkedChildType.LocalAlternateVersion
            )
            .GroupBy(l => l.ParentId)
            .Where(g => g.Count() > ManyLinks)
            .Select(g => g.Key)
            .ToHashSet();
    }

    /// <summary>Whether anything below <paramref name="ancestorId"/> carries a Stremio id.</summary>
    public bool AnyStremioItemUnder(Guid ancestorId)
    {
        using var db = dbFactory.CreateDbContext();
        return db
            .AncestorIds.AsNoTracking()
            .Where(a => a.ParentItemId == ancestorId)
            .Join(db.BaseItemProviders, a => a.ItemId, p => p.ItemId, (a, p) => p)
            .Any(p => p.ProviderId == "Stremio" && p.ProviderValue != "");
    }

    /// <summary>The ids of the items tagged <paramref name="tag"/>.</summary>
    public Guid[] WithTag(string tag)
    {
        var clean = tag.GetCleanValue();
        using var db = dbFactory.CreateDbContext();
        return db
            .ItemValuesMap.AsNoTracking()
            .Where(m => m.ItemValue.Type == ItemValueType.Tags && m.ItemValue.CleanValue == clean)
            .Select(m => m.ItemId)
            .Distinct()
            .ToArray();
    }

    /// <summary>
    /// The ids of the items whose <paramref name="provider"/> id is <paramref name="value"/>.
    /// </summary>
    public Guid[] WithProviderId(string provider, string value)
    {
        using var db = dbFactory.CreateDbContext();
        return db
            .BaseItemProviders.AsNoTracking()
            .Where(p => p.ProviderId == provider && p.ProviderValue == value)
            .Select(p => p.ItemId)
            .ToArray();
    }

    /// <summary>The ids of the items that carry any of <paramref name="providerIds"/>.</summary>
    public Guid[] WithAnyProviderId(IReadOnlyDictionary<string, string> providerIds) =>
        providerIds
            .Where(p => !string.IsNullOrEmpty(p.Value))
            .SelectMany(p => WithProviderId(p.Key, p.Value))
            .Distinct()
            .ToArray();

    /// <summary>
    /// Which of <paramref name="itemIds"/> have alternate versions: their stream rows, and whether
    /// any version is something else (one merged in by hand, a second file).
    /// </summary>
    /// <remarks>
    /// One query for a whole page. Jellyfin counts a title's versions by loading every one of them
    /// and asking each for its own local versions: 2 N + 3 commands for a title with N stream rows,
    /// about a thousand for a listing of a library in which 60 titles had been opened.
    /// </remarks>
    public IReadOnlyDictionary<Guid, VersionOwner> VersionOwners(IReadOnlyList<Guid> itemIds)
    {
        if (itemIds.Count == 0)
        {
            return new Dictionary<Guid, VersionOwner>();
        }

        using var db = dbFactory.CreateDbContext();
        var links = db
            .LinkedChildren.AsNoTracking()
            .Where(l =>
                itemIds.Contains(l.ParentId)
                && (
                    l.ChildType == LinkedChildType.LinkedAlternateVersion
                    || l.ChildType == LinkedChildType.LocalAlternateVersion
                )
            )
            .Select(l => new
            {
                l.ParentId,
                l.ChildId,
                IsStream = l.ChildType == LinkedChildType.LinkedAlternateVersion
                    && db.ItemValuesMap.Any(m =>
                        m.ItemId == l.ChildId
                        && m.ItemValue.Type == ItemValueType.Tags
                        && m.ItemValue.CleanValue == StreamTagCleanValue
                    ),
            })
            .ToArray();

        var owners = new Dictionary<Guid, VersionOwner>();
        foreach (var link in links)
        {
            if (!owners.TryGetValue(link.ParentId, out var owner))
            {
                owners[link.ParentId] = owner = new VersionOwner();
            }

            if (link.IsStream)
            {
                owner.StreamRows.Add(link.ChildId);
            }
            else
            {
                owner.HasOtherVersions = true;
            }
        }

        return owners;
    }

    /// <summary>Which of <paramref name="itemIds"/> hold user data of <paramref name="userId"/>.</summary>
    public IReadOnlySet<Guid> WithUserData(Guid userId, IReadOnlyList<Guid> itemIds)
    {
        if (itemIds.Count == 0)
        {
            return new HashSet<Guid>();
        }

        using var db = dbFactory.CreateDbContext();
        return db
            .UserData.AsNoTracking()
            .Where(u => u.UserId == userId && itemIds.Contains(u.ItemId))
            .Select(u => u.ItemId)
            .Distinct()
            .ToHashSet();
    }

    /// <summary>Which of <paramref name="itemIds"/> any user is part way through.</summary>
    public IReadOnlySet<Guid> WithResumePoint(IReadOnlyList<Guid> itemIds)
    {
        if (itemIds.Count == 0)
        {
            return new HashSet<Guid>();
        }

        using var db = dbFactory.CreateDbContext();
        return db
            .UserData.AsNoTracking()
            .Where(u => u.PlaybackPositionTicks > 0 && itemIds.Contains(u.ItemId))
            .Select(u => u.ItemId)
            .Distinct()
            .ToHashSet();
    }

    /// <summary>
    /// The collections Jellyfin made for a TMDB collection (the library option "Automatically add
    /// to collection"), each with the movies it holds, stream rows left out.
    /// </summary>
    /// <remarks>
    /// Such a collection is named after its movies' TMDB collection: one whose name a movie in it
    /// carries as <c>TmdbCollectionName</c>. A user can give theirs that name too: it carries
    /// <see cref="CollectionManagerDecorator.UserMadeProviderId"/>. One made before Gelato set that
    /// is told by its lock, which Jellyfin Web sets on a new collection unless asked to look for
    /// metadata, and which Jellyfin's own never have. A catalog's is locked as well.
    /// </remarks>
    public IReadOnlyList<(Guid Id, Guid[] Movies)> AutomaticCollections()
    {
        using var db = dbFactory.CreateDbContext();
        var links = db
            .LinkedChildren.AsNoTracking()
            .Where(l =>
                l.ChildType == LinkedChildType.Manual
                && l.Parent!.Type == BoxSetType
                && !l.Parent.IsLocked
                && !l.Parent.Provider!.Any(p =>
                    p.ProviderId == CollectionManagerDecorator.UserMadeProviderId
                )
            )
            .Select(l => new
            {
                l.ParentId,
                l.Parent!.Name,
                l.ChildId,
                l.Child!.Data,
                IsStream = db.ItemValuesMap.Any(m =>
                    m.ItemId == l.ChildId
                    && m.ItemValue.Type == ItemValueType.Tags
                    && m.ItemValue.CleanValue == StreamTagCleanValue
                ),
            })
            .ToArray();

        return links
            .GroupBy(l => l.ParentId)
            .Where(g => g.Any(l => l.Name is { } name && TmdbCollectionName(l.Data) == name))
            .Select(g => (g.Key, g.Where(l => !l.IsStream).Select(l => l.ChildId).ToArray()))
            .ToList();
    }

    private static readonly string BoxSetType = typeof(BoxSet).FullName!;

    private static readonly string PlaylistType = typeof(Playlist).FullName!;

    private static string? TmdbCollectionName(string? data)
    {
        if (data is null || !data.Contains("TmdbCollectionName", StringComparison.Ordinal))
        {
            return null;
        }

        try
        {
            using var doc = JsonDocument.Parse(data);
            return doc.RootElement.TryGetProperty("TmdbCollectionName", out var name)
                && name.ValueKind == JsonValueKind.String
                ? name.GetString()
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>The versions of a movie/episode, as <see cref="VersionOwners"/> found them.</summary>
    public sealed class VersionOwner
    {
        public List<Guid> StreamRows { get; } = [];

        public bool HasOtherVersions { get; set; }
    }
}
