using Gelato.Filters;
using Gelato.Services;
using Jellyfin.Data.Enums;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Tasks;
using Microsoft.Extensions.Logging;

namespace Gelato.ScheduledTasks;

/// <summary>
/// Deletes the titles opened from search that nobody played, marked a favourite or put into a
/// collection or playlist within <see cref="Config.PluginConfiguration.RemoveUnplayedSearchTitlesDays"/>
/// days (5) of being opened (<see cref="PendingSearchTitles"/>).
/// </summary>
/// <remarks>
/// Hidden from the task list: <see cref="Config.PluginConfiguration.AddSearchTitles"/> switches
/// it, and it does nothing while opened titles are added right away. A title is kept, and shows in
/// the library again, when anything of the above is found on it, also where the event that should
/// have released it was missed. So is, while streams are enough, one of any age that has some: it
/// can have been hidden before the setting was changed.
/// </remarks>
public sealed class RemoveUnplayedSearchTitlesTask(
    ILibraryManager libraryManager,
    IUserManager userManager,
    PendingSearchTitles pending,
    PrivateSearchTitles privateTitles,
    ItemIdLookup itemIds,
    GelatoManager manager,
    DeleteResourceFilter deleter,
    ItemIdLookup lookup,
    ILogger<RemoveUnplayedSearchTitlesTask> log
) : IScheduledTask, IConfigurableScheduledTask
{
    public string Name => "Remove unplayed titles opened from search";
    public string Key => "GelatoRemoveUnplayedSearchTitles";

    public string Description =>
        "Deletes titles opened from search that nobody played within 5 days, while Gelato keeps them out of the library.";

    public string Category => "Gelato Maintenance";
    public bool IsHidden => true;
    public bool IsEnabled => true;
    public bool IsLogged => true;

    public IEnumerable<TaskTriggerInfo> GetDefaultTriggers() =>
        [
            new TaskTriggerInfo
            {
                Type = TaskTriggerInfoType.IntervalTrigger,
                IntervalTicks = TimeSpan.FromDays(1).Ticks,
            },
        ];

    public async Task ExecuteAsync(IProgress<double> progress, CancellationToken cancellationToken)
    {
        // A private title whose only owner was deleted would be hidden from everyone: release it.
        // Search already reveals that the title exists, and the deleted user's watch state is gone.
        privateTitles.ReleaseOrphans(
            itemIds
                .WithTag(PrivateSearchTitles.Tag)
                .Select(id => libraryManager.GetItemById(id))
                .OfType<BaseItem>(),
            userManager.GetUsers().Select(user => user.Id)
        );

        var cfg = GelatoPlugin.Instance!.Configuration;
        var ids = pending.Ids();
        if (!cfg.HidesSearchTitles || ids.Length == 0)
            return;

        var days =
            cfg.RemoveUnplayedSearchTitlesDays > 0
                ? cfg.RemoveUnplayedSearchTitlesDays
                : Config.PluginConfiguration.DefaultRemoveUnplayedSearchTitlesDays;
        var cutoff = DateTime.UtcNow.AddDays(-days);
        var listed = lookup.InCollectionsAndPlaylists();
        var users = userManager.GetUsers().ToList();
        var done = 0;
        foreach (var id in ids)
        {
            cancellationToken.ThrowIfCancellationRequested();
            progress.Report(100.0 * done++ / ids.Length);

            if (libraryManager.GetItemById(id) is not { } item)
                continue;

            if (pending.ReleaseWithStreams(id))
            {
                log.LogInformation("Keeping {Name} ({Id}): it has streams", item.Name, item.Id);
                continue;
            }

            if (item.DateCreated > cutoff)
                continue;

            if (IsKept(item, users, listed))
            {
                log.LogInformation("Keeping {Name} ({Id}): it has been used", item.Name, item.Id);
                pending.Release(id);
                continue;
            }

            log.LogInformation(
                "Removing {Name} ({Id}), opened from search on {Date:d} and never played",
                item.Name,
                item.Id,
                item.DateCreated
            );
            await manager.StopInsertRefreshAsync(item.Id).ConfigureAwait(false);
            await deleter.DeleteItemAsync(item).ConfigureAwait(false);
        }

        progress.Report(100);
    }

    private bool IsKept(
        BaseItem item,
        IReadOnlyList<Jellyfin.Database.Implementations.Entities.User> users,
        HashSet<Guid> listed
    )
    {
        var episodes =
            item is Series
                ? libraryManager.GetItemIds(
                    new InternalItemsQuery
                    {
                        AncestorIds = [item.Id],
                        Recursive = true,
                        IsDeadPerson = true,
                    }
                )
                : [];
        if (listed.Contains(item.Id) || episodes.Any(listed.Contains))
            return true;

        if (pending.HasBeenUsed(item))
            return true;

        foreach (var user in users)
        {
            if (
                item is Series
                && libraryManager
                    .GetItemIds(
                        new InternalItemsQuery(user)
                        {
                            AncestorIds = [item.Id],
                            Recursive = true,
                            IsPlayed = true,
                            IsDeadPerson = true,
                            Limit = 1,
                        }
                    )
                    .Count > 0
            )
                return true;
        }

        return false;
    }
}
