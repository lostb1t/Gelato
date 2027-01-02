using Gelato.Services;
using Jellyfin.Database.Implementations.Entities;
using MediaBrowser.Controller.Collections;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Providers;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace Gelato.Decorators;

public sealed class CollectionManagerDecorator(
    ICollectionManager inner,
    Lazy<GelatoManager> manager,
    ILibraryManager libraryManager,
    IProviderManager providerManager,
    IDirectoryService directoryService,
    PendingSearchTitles pendingTitles,
    PrivateSearchTitles privateTitles,
    GelatoItemRepository itemRepository,
    IHttpContextAccessor http,
    ILogger<CollectionManagerDecorator> log
) : ICollectionManager
{
    /// <summary>
    /// The provider id that marks a collection a user made. Jellyfin keeps nothing that tells it
    /// from one its CollectionPostScanTask made, and a provider id stays through a refresh.
    /// </summary>
    public const string UserMadeProviderId = "GelatoUserMade";

    public event EventHandler<CollectionCreatedEventArgs>? CollectionCreated
    {
        add => inner.CollectionCreated += value;
        remove => inner.CollectionCreated -= value;
    }

    public event EventHandler<CollectionModifiedEventArgs>? ItemsAddedToCollection;

    public event EventHandler<CollectionModifiedEventArgs>? ItemsRemovedFromCollection
    {
        add => inner.ItemsRemovedFromCollection += value;
        remove => inner.ItemsRemovedFromCollection -= value;
    }

    /// <summary>
    /// A new collection made from a version's page holds the movie/episode, like an existing one
    /// it is added to.
    /// </summary>
    public async Task<BoxSet> CreateCollectionAsync(CollectionCreationOptions options)
    {
        options.ItemIdList = options
            .ItemIdList.Select(id =>
                Guid.TryParse(id, out var guid) && libraryManager.GetItemById(guid) is { } item
                    ? item.PrimaryVersionOrSelf(libraryManager).Id.ToString("N")
                    : id
            )
            .Distinct()
            .ToList();
        if (IsUserRequest())
            options.ProviderIds[UserMadeProviderId] = "1";

        var result = await inner.CreateCollectionAsync(options).ConfigureAwait(false);
        ReleasePending(options.ItemIdList);
        return result;
    }

    // A title opened from search and put into a collection is kept: it shows in the library again.
    // Only when a user does it: Jellyfin's CollectionPostScanTask adds every movie of a TMDB
    // collection to its collection on each library scan, which listed titles nobody played.
    private void ReleasePending(IEnumerable<string> ids)
    {
        if (!IsUserRequest())
            return;

        foreach (var id in ids)
        {
            if (Guid.TryParse(id, out var guid))
            {
                var item = libraryManager.GetItemById(guid);
                pendingTitles.Release(item);
                privateTitles.Release(item);
            }
        }
    }

    private bool IsUserRequest() =>
        http.ReadRequest(
            ctx => ctx.GetActionName() is "CreateCollection" or "AddToCollection",
            false
        );

    public async Task AddToCollectionAsync(Guid collectionId, IEnumerable<Guid> itemIds)
    {
        itemIds = itemIds.ToList();
        if (libraryManager.GetItemById(collectionId) is not BoxSet collection)
            throw new ArgumentException(
                "No collection exists with the supplied collectionId " + collectionId
            );

        List<BaseItem>? itemList = null;
        var linkedChildrenList = collection.GetLinkedChildren();
        var currentLinkedChildrenIds = linkedChildrenList.Select(i => i.Id).ToList();

        foreach (var requestedId in itemIds)
        {
            // A version's page adds the movie/episode it is a version of.
            var item = (
                libraryManager.GetItemById(requestedId)
                ?? throw new ArgumentException("No item exists with the supplied Id " + requestedId)
            ).PrimaryVersionOrSelf(libraryManager);
            var id = item.Id;

            if (!currentLinkedChildrenIds.Contains(id) && !item.IsStremioNonPrimary())
            {
                (itemList ??= []).Add(item);
                linkedChildrenList.Add(item);
            }
        }

        if (itemList is null)
        {
            ReleasePending(itemIds.Select(i => i.ToString("N")));
            return;
        }

        var originalLen = collection.LinkedChildren.Length;
        LinkedChild[] newChildren = new LinkedChild[originalLen + itemList.Count];
        collection.LinkedChildren.CopyTo(newChildren, 0);

        for (var i = 0; i < itemList.Count; i++)
        {
            var item = itemList[i];
            newChildren[originalLen + i] = LinkedChild.Create(item);

            log.LogDebug(
                "Adding item {Id} (Gelato={IsGelato}) to collection {Name}",
                item.Id,
                item.HasStremioId(),
                collection.Name
            );
        }

        collection.LinkedChildren = newChildren;
        collection.UpdateRatingToItems(linkedChildrenList);

        await collection
            .UpdateToRepositoryAsync(ItemUpdateType.MetadataEdit, CancellationToken.None)
            .ConfigureAwait(false);

        ReleasePending(itemIds.Select(i => i.ToString("N")));
        providerManager.QueueRefresh(
            collection.Id,
            new MetadataRefreshOptions(directoryService) { ForceSave = true },
            RefreshPriority.High
        );

        ItemsAddedToCollection?.Invoke(this, new CollectionModifiedEventArgs(collection, itemList));
    }

    public Task RemoveFromCollectionAsync(Guid collectionId, IEnumerable<Guid> itemIds) =>
        inner.RemoveFromCollectionAsync(collectionId, itemIds);

    /// <summary>
    /// A collection kept out of listings (<see cref="GelatoItemRepository.GetThinCollectionIds"/>)
    /// does not take the place of its movies when a library groups movies into collections: they
    /// are listed on their own.
    /// </summary>
    public IEnumerable<BaseItem> CollapseItemsWithinBoxSets(IEnumerable<BaseItem> items, User user)
    {
        var thin = itemRepository.GetThinCollectionIds();
        if (thin.Count == 0)
            return inner.CollapseItemsWithinBoxSets(items, user);

        var list = items as IReadOnlyCollection<BaseItem> ?? items.ToList();
        var collapsed = inner.CollapseItemsWithinBoxSets(list, user).ToList();
        var hidden = collapsed.OfType<BoxSet>().Where(b => thin.Contains(b.Id)).ToList();
        if (hidden.Count == 0)
            return collapsed;

        var shown = collapsed.Where(i => !thin.Contains(i.Id)).ToList();
        var listed = shown.Select(i => i.Id).ToHashSet();
        var sets = shown.OfType<BoxSet>().ToList();
        foreach (var item in list)
        {
            if (
                !listed.Contains(item.Id)
                && hidden.Any(b => b.ContainsLinkedChildByItemId(item.Id))
                && !sets.Any(b => b.ContainsLinkedChildByItemId(item.Id))
            )
            {
                shown.Add(item);
                listed.Add(item.Id);
            }
        }

        return shown;
    }

    public Task<Folder?> GetCollectionsFolder(bool createIfNeeded) =>
        inner.GetCollectionsFolder(createIfNeeded);

    /// <summary>
    /// Collections contain the movie/episode, never its stream rows. Jellyfin 12 clients show a
    /// picked version as the page item, so look its collections up on the movie.
    /// A collection kept out of listings is not shown there either.
    /// </summary>
    public IEnumerable<BoxSet> GetCollectionsContainingItem(User user, Guid itemId)
    {
        var thin = itemRepository.GetThinCollectionIds();
        return inner
            .GetCollectionsContainingItem(
                user,
                libraryManager.GetItemById(itemId) is { } item
                    ? item.PrimaryVersionOrSelf(libraryManager).Id
                    : itemId
            )
            .Where(b => !thin.Contains(b.Id));
    }
}
