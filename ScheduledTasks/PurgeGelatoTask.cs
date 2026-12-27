using Gelato.Services;
using Jellyfin.Data.Enums;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Tasks;
using Microsoft.Extensions.Logging;

namespace Gelato.ScheduledTasks;

public sealed class PurgeGelatoTask(
    ILibraryManager libraryManager,
    ILogger<PurgeGelatoTask> log,
    GelatoManager manager,
    ItemIdLookup lookup
) : IScheduledTask
{
    public string Name => "WARNING: purge all gelato items";
    public string Key => "PurgeGelatoTask";
    public string Description =>
        "Removes all gelato items (local items are kept). Play positions, played flags and "
        + "favourites for those items are cleared as well, so this really is a fresh start.";
    public string Category => "Gelato Maintenance";

    public IEnumerable<TaskTriggerInfo> GetDefaultTriggers() => [];

    public Task ExecuteAsync(IProgress<double> progress, CancellationToken ct)
    {
        IReadOnlyList<Guid> Ids(params BaseItemKind[] kinds) =>
            libraryManager.GetItemIds(
                new InternalItemsQuery
                {
                    IncludeItemTypes = kinds,
                    Recursive = true,
                    HasAnyProviderId = new Dictionary<string, string>
                    {
                        { "Stremio", string.Empty },
                        { "stremio", string.Empty },
                    },
                    GroupByPresentationUniqueKey = false,
                    GroupBySeriesPresentationUniqueKey = false,
                    CollapseBoxSetItems = false,
                    IsDeadPerson = true,
                    // Stream rows are alternate versions, which Jellyfin leaves out of queries by
                    // default. DeleteItemsUnsafeFast deletes only what it is given, so without this
                    // every linked row would survive the purge, watch state included.
                    IncludeOwnedItems = true,
                }
            );

        // Ids only, each batch is loaded when it is its turn. What goes with something else is
        // deleted before it, or its watch state would be left: versions, episodes, seasons.
        var ids = lookup
            .StremioNonPrimaries()
            .Select(v => v.Id)
            .Concat(Ids(BaseItemKind.Episode))
            .Concat(Ids(BaseItemKind.Season))
            .Concat(Ids(BaseItemKind.Movie, BaseItemKind.Series))
            .Distinct()
            .ToList();
        var collectionIds = Ids(BaseItemKind.BoxSet);

        var stats = new Dictionary<BaseItemKind, int>();
        var totalItems = ids.Count + collectionIds.Count;
        var processed = 0;

        void Purge(IReadOnlyList<BaseItem> loaded, bool deleteSourceFiles)
        {
            var batch = loaded.Where(IsGelatos).ToList();
            // Unlinked first: Jellyfin asks each item for its media sources before it deletes it,
            // and a linked version loads every other version of the movie for that.
            foreach (var version in batch.OfType<Video>().Where(v => v.PrimaryVersionId.HasValue))
            {
                version.SetPrimaryVersionId(null);
            }

            manager.ForgetWatchState(batch, ct);
            libraryManager.DeleteItemsUnsafeFast(batch, deleteSourceFiles);
            foreach (var kind in batch.Select(i => i.GetBaseItemKind()))
            {
                stats[kind] = stats.GetValueOrDefault(kind) + 1;
            }

            processed += loaded.Count;
            progress?.Report(100.0 * processed / totalItems);
        }

        // A purge is deliberate, so the watch state goes with it. Otherwise Jellyfin parks it
        // and the next catalog import hands it straight back, which is not what "purge all
        // gelato items" is asking for.
        foreach (var batch in libraryManager.LoadInBatches(ids))
        {
            ct.ThrowIfCancellationRequested();
            Purge(batch, deleteSourceFiles: false);
        }

        // Collections are deleted with their folder: the database rows alone would leave
        // "<name> [boxset]/collection.xml" behind, and the next library scan reads it back in.
        foreach (var batch in libraryManager.LoadInBatches(collectionIds))
        {
            ct.ThrowIfCancellationRequested();
            Purge(batch, deleteSourceFiles: true);
        }

        manager.ClearCache();
        progress?.Report(100.0);

        var parts = stats.Select(kv => $"{kv.Key}={kv.Value}");
        log.LogInformation("Deleted: {Stats} (Total={Total})", string.Join(", ", parts), stats.Values.Sum());
        return Task.CompletedTask;
    }

    private bool IsGelatos(BaseItem item)
    {
        if (!item.HasStremioId())
        {
            return false;
        }

        // A collection lives in Jellyfin's own collections directory, so its path always exists
        // and the guard below skipped every one of them: a purge left the catalogs' collections
        // in the library. A collection carrying a Stremio id is one Gelato created.
        if (item.GetBaseItemKind() == BaseItemKind.BoxSet)
        {
            return true;
        }

        if (File.Exists(item.Path) || Directory.Exists(item.Path))
        {
            log.LogWarning("Skipping item {ItemId} with local path {Path}", item.Id, item.Path);
            return false;
        }

        return true;
    }
}
