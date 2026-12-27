using Jellyfin.Data.Enums;
using Jellyfin.Database.Implementations.Enums;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;

namespace Gelato.Services;

/// <summary>
/// Loads many items without the memory a plain <see cref="ILibraryManager.GetItemList(InternalItemsQuery)"/>
/// takes for them.
/// </summary>
/// <remarks>
/// Jellyfin loads items with one joined query: a movie comes back as versions x provider ids x
/// images rows, each with the item's data, which names every version again. Four movies with 800
/// versions filled 8 GB (lostb1t/Gelato#396).
/// </remarks>
public static class LibraryLoads
{
    private const int BatchSize = 250;

    /// <summary>
    /// An order that makes Jellyfin load each joined table with a query of its own, so the cost
    /// of an item is the sum of its versions, ids and images and not their product.
    /// </summary>
    /// <remarks>
    /// Jellyfin does this only for a random order (BaseItemRepository.GetItemList). The items are
    /// complete, so they can be saved, unlike ones loaded with fewer
    /// <see cref="InternalItemsQuery.DtoOptions"/>. Not for a query whose order matters.
    /// </remarks>
    public static IReadOnlyList<(ItemSortBy OrderBy, SortOrder SortOrder)> SeparateQueries { get; } =
        [(ItemSortBy.Random, SortOrder.Ascending)];

    /// <summary>The items with those ids that still exist, complete, in the order of the ids.</summary>
    public static IReadOnlyList<BaseItem> LoadByIds(
        this ILibraryManager libraryManager,
        IReadOnlyCollection<Guid> ids
    )
    {
        // No ids would mean no filter: the whole library.
        if (ids.Count == 0)
            return [];

        var query = ByIds([.. ids]);
        // Skips Gelato's listing filter.
        query.IsDeadPerson = true;
        var items = libraryManager.GetItemList(query).ToDictionary(i => i.Id);
        return [.. ids.Where(items.ContainsKey).Select(id => items[id])];
    }

    /// <summary>A query for exactly those items, versions included, each complete.</summary>
    public static InternalItemsQuery ByIds(Guid[] ids) =>
        new()
        {
            ItemIds = ids,
            OrderBy = SeparateQueries,
            GroupByPresentationUniqueKey = false,
            GroupBySeriesPresentationUniqueKey = false,
            CollapseBoxSetItems = false,
            // Jellyfin leaves versions out by default.
            IncludeOwnedItems = true,
        };

    /// <summary>
    /// The items with those ids, a batch at a time. Each batch is loaded when the caller gets to
    /// it, so the caller should not keep the one before.
    /// </summary>
    public static IEnumerable<IReadOnlyList<BaseItem>> LoadInBatches(
        this ILibraryManager libraryManager,
        IEnumerable<Guid> ids
    ) => ids.Distinct().Chunk(BatchSize).Select(batch => libraryManager.LoadByIds(batch));
}
