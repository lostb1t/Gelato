using System.Globalization;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Persistence;

namespace Gelato.Services;

/// <summary>
/// The titles put into the library because someone opened them from search, kept to the users
/// who opened them (<see cref="Config.PluginConfiguration.PrivateSearchTitles"/>): the listings,
/// home screen rows and counts of every other user leave them out, also once they have been
/// played. Search still finds them for everyone, and a user who opens one from search shares it
/// from then on.
/// </summary>
/// <remarks>
/// Marked with tags on the item, like <see cref="PendingSearchTitles"/>: <see cref="Tag"/> on
/// every private title, and one <see cref="OwnerTag"/> per user it belongs to. Gelato has one item
/// per title, so the title cannot be copied into each user's library; tags let the same item be
/// listed for some users only. A catalog import (<see cref="Release"/>) makes it public again.
/// </remarks>
public sealed class PrivateSearchTitles(
    IItemPersistenceService persistence,
    Lazy<ILibraryManager> libraryManager,
    ItemIdLookup lookup
)
{
    public const string Tag = "gelato-private";
    public const string OwnerPrefix = "gelato-owner-";

    public static string OwnerTag(Guid userId) =>
        OwnerPrefix + userId.ToString("N", CultureInfo.InvariantCulture);

    /// <summary>The ids of all titles carrying the private mark.</summary>
    public Guid[] Ids() => lookup.WithTag(Tag);

    /// <summary>Whether <paramref name="tag"/> is one of Gelato's own private marks.</summary>
    public static bool IsMark(string tag) =>
        tag.Equals(Tag, StringComparison.OrdinalIgnoreCase)
        || tag.StartsWith(OwnerPrefix, StringComparison.OrdinalIgnoreCase);

    public static bool IsPrivate(BaseItem item) =>
        item.Tags?.Contains(Tag, StringComparer.OrdinalIgnoreCase) ?? false;

    public static bool IsEnabled() =>
        GelatoPlugin.Instance?.Configuration.PrivateSearchTitles == true;

    /// <summary>
    /// Marks a title just put into the library from search as the user's own. Only a title
    /// created by this insert: one that was there already belongs to whoever had it.
    /// </summary>
    public void Claim(BaseItem item, Guid userId)
    {
        if (!IsEnabled() || userId == Guid.Empty)
            return;

        var owner = OwnerTag(userId);
        var tags = item.Tags ?? [];
        if (tags.Contains(Tag, StringComparer.OrdinalIgnoreCase)
            && tags.Contains(owner, StringComparer.OrdinalIgnoreCase))
            return;

        item.Tags =
        [
            .. tags.Where(t => !t.Equals(Tag, StringComparison.OrdinalIgnoreCase)
                && !t.Equals(owner, StringComparison.OrdinalIgnoreCase)),
            Tag,
            owner,
        ];
        Save(item);
    }

    /// <summary>
    /// Shares a private title with a user who opened it from search: the item is the title's
    /// only one, so the user gets the same item, now listed for them too. A public title stays
    /// public.
    /// </summary>
    public void Share(BaseItem item, Guid userId)
    {
        if (!IsEnabled() || userId == Guid.Empty)
            return;

        var title = TitleOf(item);
        if (title is null || !IsPrivate(title))
            return;

        var owner = OwnerTag(userId);
        if (title.Tags.Contains(owner, StringComparer.OrdinalIgnoreCase))
            return;

        title.Tags = [.. title.Tags, owner];
        Save(title);
    }

    /// <summary>
    /// Releases private titles whose owners are all gone (the user was deleted): with no owner
    /// left, the title would be hidden from everyone, including admins. Search already reveals
    /// that a title exists, and the deleted user's watch state is gone with their account, so
    /// making the title public again leaks nothing the search did not.
    /// </summary>
    public void ReleaseOrphans(IEnumerable<BaseItem> privateTitles, IEnumerable<Guid> existingUserIds)
    {
        var liveOwnerTags = existingUserIds.Select(OwnerTag).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var title in privateTitles)
        {
            if (!IsPrivate(title)) continue;
            var hasOwner = (title.Tags ?? []).Any(liveOwnerTags.Contains);
            if (!hasOwner) Release(title);
        }
    }

    /// <summary>Makes a title public: a catalog lists it for everyone.</summary>
    public void Release(BaseItem? item)
    {
        if (TitleOf(item) is not { } title || !IsPrivate(title))
            return;

        title.Tags = [.. title.Tags.Where(t => !IsMark(t))];
        Save(title);
    }

    // The movie or series a stream row, season or episode belongs to.
    private BaseItem? TitleOf(BaseItem? item) =>
        item switch
        {
            null => null,
            Video { PrimaryVersionId: { } primary } when primary != Guid.Empty =>
                TitleOf(libraryManager.Value.GetItemById(primary)),
            Episode { SeriesId: var s } when s != Guid.Empty => libraryManager.Value.GetItemById(s),
            Season { SeriesId: var s } when s != Guid.Empty => libraryManager.Value.GetItemById(s),
            _ => item,
        };

    private void Save(BaseItem item)
    {
        persistence.SaveItems([item], CancellationToken.None);
        libraryManager.Value.RegisterItem(item);
    }
}
