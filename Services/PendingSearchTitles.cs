using Gelato.Config;
using Gelato.Decorators;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Persistence;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.Hosting;

namespace Gelato.Services;

/// <summary>
/// The titles stored because someone opened them from search, and that nobody has played, marked a
/// favourite or added to a collection or playlist since, nor, where that is enough, a stream was
/// found for (<see cref="PluginConfiguration.AddSearchTitles"/>). Listings leave them out
/// (<see cref="GelatoItemRepository.GetPendingIds"/>), and
/// <see cref="ScheduledTasks.RemoveUnplayedSearchTitlesTask"/> deletes them after a while.
/// </summary>
/// <remarks>
/// Marked with <see cref="Tag"/> on the item, like <see cref="GelatoManager.TreeSyncedTag"/>, so
/// the mark lives in the database with the item. The persistence decorator keeps it even when
/// a "replace all metadata" refresh otherwise replaces the item's tags.
/// </remarks>
public sealed class PendingSearchTitles(
    IItemPersistenceService persistence,
    Lazy<ILibraryManager> libraryManager,
    IUserManager userManager,
    IUserDataManager userDataManager,
    ItemIdLookup lookup,
    ItemWriteCounter writes
)
{
    public const string Tag = "gelato-search-pending";

    /// <summary>The ids of the marked titles, read by index.</summary>
    public Guid[] Ids() => lookup.WithTag(Tag);

    private sealed record Marked(long Version, HashSet<Guid> Ids);

    private volatile Marked? _marked;

    /// <summary>
    /// Whether the database has the mark on the title, kept until the next item write. Playback
    /// reports and watched flags ask for every title they are about, and hardly any has the mark.
    /// Not the item in memory: a metadata refresh that runs can have taken its tags.
    /// </summary>
    private bool IsMarked(Guid id)
    {
        var version = writes.Version;
        var kept = _marked;
        if (kept is null || kept.Version != version)
        {
            kept = new Marked(version, [.. Ids()]);
            if (writes.IsCounting)
                _marked = kept;
        }

        return kept.Ids.Contains(id);
    }

    public static bool IsPending(BaseItem item) =>
        item.Tags?.Contains(Tag, StringComparer.OrdinalIgnoreCase) ?? false;

    /// <summary>
    /// Marks a title just opened from search when <see cref="PluginConfiguration.AddSearchTitles"/>
    /// has it wait, unless someone has played it or marked it a favourite: Jellyfin gives a title
    /// it deleted before its watch state back, without a save that would take the mark off again.
    /// </summary>
    public void Add(BaseItem item)
    {
        if (
            Mode == AddSearchTitlesMode.RightAway
            || (Mode == AddSearchTitlesMode.WithStreams && item is Series)
        )
            return;

        if (!SearchTitleMarks.Change(item.Id, libraryManager.Value, persistence,
                saved => IsPending(saved) || HasBeenUsed(saved) ? null : [.. saved.Tags ?? [], Tag], item))
            return;
        // Another request may have found the movie and synced its streams before the mark was set.
        ReleaseWithStreams(item.Id);
    }

    /// <summary>
    /// Takes the mark off a title that waits for streams and has some, and off a series, which
    /// does not wait for any. For the moments a stream sync's own release can miss: the mark set
    /// after the sync, or a title hidden before the setting was changed. Does nothing in the
    /// other modes.
    /// </summary>
    /// <returns>Whether the title was released.</returns>
    public bool ReleaseWithStreams(Guid id)
    {
        if (Mode != AddSearchTitlesMode.WithStreams || !IsMarked(id))
            return false;

        return SearchTitleMarks.Change(id, libraryManager.Value, persistence,
            saved => IsPending(saved) && (saved is Series || HasStreams(id)) ? WithoutMark(saved) : null);
    }

    private bool HasStreams(Guid id) =>
        lookup.VersionOwners([id]).TryGetValue(id, out var versions) && versions.StreamRows.Count > 0;

    private static AddSearchTitlesMode Mode =>
        GelatoPlugin.Instance?.Configuration.AddSearchTitles ?? AddSearchTitlesMode.RightAway;

    /// <summary>
    /// Takes the mark off the title <paramref name="item"/> belongs to: the item itself, a stream
    /// row's movie or episode, an episode's or season's series.
    /// </summary>
    public void Release(BaseItem? item)
    {
        if (item is null)
            return;

        Release(item.Id);
        if (item is Video { PrimaryVersionId: { } primary })
            Release(primary);
        if (item is Episode { SeriesId: var episodeSeries })
            Release(episodeSeries);
        if (item is Season { SeriesId: var seasonSeries })
            Release(seasonSeries);
    }

    public void Release(Guid id)
    {
        if (id == Guid.Empty || !IsMarked(id))
            return;

        SearchTitleMarks.Change(id, libraryManager.Value, persistence,
            saved => IsPending(saved) ? WithoutMark(saved) : null);
    }

    private static string[] WithoutMark(BaseItem item) =>
        [.. (item.Tags ?? []).Where(t => !t.Equals(Tag, StringComparison.OrdinalIgnoreCase))];

    /// <summary>Whether any user has played, started, favourited or liked <paramref name="item"/>.</summary>
    public bool HasBeenUsed(BaseItem item) =>
        userManager
            .GetUsers()
            .Any(user =>
                userDataManager.GetUserData(user, item) is { } data
                && (
                    data.Played
                    || data.IsFavorite
                    || data.Likes == true
                    || data.PlaybackPositionTicks > 0
                    || data.PlayCount > 0
                )
            );
}

/// <summary>
/// Takes a title off <see cref="PendingSearchTitles"/> when someone plays it or marks it a
/// favourite or likes it (the "watchlist" of KefinTweaks and other clients). A series counts as
/// played once any of its episodes is.
/// </summary>
public sealed class PendingSearchTitlesRelease(
    UserDataManagerDecorator userDataManager,
    PendingSearchTitles pending
) : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken)
    {
        userDataManager.ItemSaved += OnSaved;
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        userDataManager.ItemSaved -= OnSaved;
        return Task.CompletedTask;
    }

    private void OnSaved(object? sender, UserDataSaveEventArgs e)
    {
        if (
            e.SaveReason
                is UserDataSaveReason.PlaybackStart
                    or UserDataSaveReason.PlaybackProgress
                    or UserDataSaveReason.PlaybackFinished
            || e.UserData is { Played: true } or { IsFavorite: true } or { Likes: true }
        )
            pending.Release(e.Item);
    }
}
