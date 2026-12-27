using Gelato.Services;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Persistence;
using MediaBrowser.Model.Tasks;
using Microsoft.Extensions.Logging;

namespace Gelato.ScheduledTasks;

public sealed class PurgeGelatoStreamsTask(
    ILibraryManager libraryManager,
    IItemPersistenceService persistence,
    ILogger<PurgeGelatoStreamsTask> log,
    GelatoManager manager,
    ItemIdLookup lookup
) : IScheduledTask
{
    public string Name => "Purge streams";
    public string Key => "PurgeGelatoStreamsTask";
    public string Description => "Removes all stremio streams";
    public string Category => "Gelato Maintenance";

    public IEnumerable<TaskTriggerInfo> GetDefaultTriggers()
    {
        return
        [
            new TaskTriggerInfo
            {
                Type = TaskTriggerInfoType.IntervalTrigger,
                IntervalTicks = TimeSpan.FromDays(7).Ticks,
            },
        ];
    }

    public async Task ExecuteAsync(IProgress<double> progress, CancellationToken cancellationToken)
    {
        // Ids only: the rows of one movie/episode are loaded when it is its turn.
        var streams = lookup.StremioNonPrimaries();
        var total = streams.Count;
        var done = 0;
        var failed = 0;
        log.LogInformation("purging {Count} stream(s)", total);

        // Per movie/episode, as its only writer: a sync of the same item running at the same time
        // would save the rows back. Rows never linked to an item go by themselves.
        foreach (var group in streams.GroupBy(v => v.PrimaryId ?? v.Id, v => v.Id))
        {
            cancellationToken.ThrowIfCancellationRequested();
            await manager
                .RunExclusiveAsync(
                    group.Key,
                    ct =>
                    {
                        // Loaded here: a sync that ran before this may have replaced them.
                        var rows = libraryManager
                            .LoadByIds([.. group])
                            .OfType<Video>()
                            .Where(v => (v.PrimaryVersionId ?? v.Id) == group.Key)
                            .ToArray();
                        done += group.Count() - rows.Length;
                        if (rows.Length == 0)
                            return Task.CompletedTask;

                        // Unlink them first: deleting a linked version makes Jellyfin save its
                        // movie once per row.
                        if (
                            rows[0].PrimaryVersionId.HasValue
                            && libraryManager.GetItemById(group.Key) is Video primary
                        )
                        {
                            // Playlist and collection entries that name a row move to the movie.
                            manager.RerouteLinks(rows, primary.Id);

                            var ids = rows.Select(v => v.Id).ToHashSet();
                            primary.LinkedAlternateVersions = primary
                                .LinkedAlternateVersions.Where(l =>
                                    l.ItemId is not { } id || !ids.Contains(id)
                                )
                                .ToArray();
                            persistence.SaveItems([primary], ct);
                        }

                        foreach (var stream in rows)
                        {
                            stream.SetPrimaryVersionId(null);
                        }

                        // Their watch state is on the movie/episode (StreamUserDataSync). Deleted
                        // items park their user data under their keys, which rows share with the
                        // movie, so clear it first instead of leaving a stale copy that could be
                        // handed to another item with the same keys.
                        manager.ForgetWatchState(rows, ct);

                        foreach (var item in rows)
                        {
                            ct.ThrowIfCancellationRequested();

                            try
                            {
                                log.LogDebug(
                                    "Purging stream {ItemId} {Path}",
                                    item.Id,
                                    Redact.Url(item.Path)
                                );
                                manager.DeleteStreamRow(
                                    item,
                                    new DeleteOptions { DeleteFileLocation = true },
                                    true
                                );
                            }
                            catch (Exception ex)
                            {
                                failed++;
                                log.LogWarning(ex, "Failed to delete item {ItemId}", item.Id);
                            }

                            done++;
                            progress?.Report(Math.Min(100.0, 100.0 * done / total));
                        }

                        return Task.CompletedTask;
                    },
                    cancellationToken
                )
                .ConfigureAwait(false);
        }

        progress?.Report(100.0);
        manager.ClearCache();

        log.LogInformation(
            "stream purge completed: {Deleted} of {Total} stream(s) deleted, {Failed} failed",
            done - failed,
            total,
            failed
        );
    }
}
