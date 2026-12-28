using Jellyfin.Database.Implementations;
using Jellyfin.Database.Implementations.Entities;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Gelato.Services;

/// <summary>
/// Keeps every episode of a removed local file of several (S01E04-E05) played when the file was.
/// </summary>
/// <remarks>
/// Jellyfin keeps the watch state of a removed item under its season and episode number, a file's
/// under its first episode's, and gives it back to the item that comes next with that number.
/// Gelato's episode for a later number then came back as it was before the file. What the file
/// held is only known while it is removed, so its finished watch is kept under the later numbers
/// here, in the same place. A resume position is not: it means a point of the file.
/// </remarks>
public sealed class MultiEpisodeFileWatchState(
    ILibraryManager libraryManager,
    IDbContextFactory<JellyfinDbContext> dbFactory,
    ILogger<MultiEpisodeFileWatchState> log
) : IHostedService
{
    /// <summary>The item Jellyfin hangs the watch state of removed items on.</summary>
    private static readonly Guid RemovedItems = new("00000000-0000-0000-0000-000000000001");

    public Task StartAsync(CancellationToken cancellationToken)
    {
        libraryManager.ItemRemoved += OnItemRemoved;
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        libraryManager.ItemRemoved -= OnItemRemoved;
        return Task.CompletedTask;
    }

    private void OnItemRemoved(object? sender, ItemChangeEventArgs e)
    {
        if (
            e.Item is not Episode { IndexNumber: { } first, ParentIndexNumber: not null } file
            || !(file.IndexNumberEnd > first)
            || !file.IsFileProtocol
            || file.HasStremioId()
            || GelatoPlugin.Instance?.Configuration.ExtendLocalSeriesTrees != true
        )
            return;

        try
        {
            KeepPlayed(file);
        }
        catch (Exception ex)
        {
            log.LogWarning(ex, "Could not keep the watch state of {Name}'s episodes", file.Name);
        }
    }

    private void KeepPlayed(Episode file)
    {
        var fileKeys = NumberKeys(file, file.IndexNumber!.Value);
        if (fileKeys.Count == 0)
            return;

        // One row per key, of which Jellyfin reads the first key's: one under a later key can be
        // left from a time the series had other provider ids.
        using var db = dbFactory.CreateDbContext();
        var played = db
            .UserData.AsNoTracking()
            .Where(d => d.ItemId == RemovedItems && fileKeys.Contains(d.CustomDataKey))
            .ToList()
            .GroupBy(d => d.UserId)
            .Select(g => g.MinBy(d => fileKeys.IndexOf(d.CustomDataKey))!)
            .Where(d => d.Played)
            .ToList();
        if (played.Count == 0)
            return;

        foreach (var number in GelatoManager.EpisodeNumbers(file).Skip(1))
        {
            var keys = NumberKeys(file, number);
            var kept = db
                .UserData.Where(d =>
                    d.ItemId == RemovedItems && keys.Contains(d.CustomDataKey)
                )
                .ToList();

            foreach (var watch in played)
            {
                var own = kept.Where(d => d.UserId == watch.UserId).ToList();
                foreach (var row in own.Where(d => !IsNewer(d, watch)))
                {
                    row.Played = true;
                    row.PlayCount = Math.Max(row.PlayCount, watch.PlayCount);
                    row.LastPlayedDate = watch.LastPlayedDate;
                    row.PlaybackPositionTicks = 0;
                }

                if (own.Count > 0)
                    continue;

                db.UserData.AddRange(
                    keys.Select(key => new UserData
                    {
                        ItemId = RemovedItems,
                        Item = null,
                        UserId = watch.UserId,
                        User = null,
                        CustomDataKey = key,
                        Played = true,
                        PlayCount = watch.PlayCount,
                        LastPlayedDate = watch.LastPlayedDate,
                        RetentionDate = watch.RetentionDate,
                    })
                );
            }
        }

        db.SaveChanges();
        log.LogDebug("Kept {Name}'s episodes played for {Count} user(s)", file.Name, played.Count);
    }

    private static bool IsNewer(UserData own, UserData watch) =>
        (own.Played || own.PlayCount > 0 || own.PlaybackPositionTicks > 0)
        && (own.LastPlayedDate ?? DateTime.MinValue) >= (watch.LastPlayedDate ?? DateTime.MinValue);

    /// <summary>
    /// The keys Jellyfin keeps the watch state of an episode of that number under, without the one
    /// made of the item's id.
    /// </summary>
    private static List<string> NumberKeys(Episode file, int number)
    {
        var episode = new Episode
        {
            Id = file.Id,
            SeriesId = file.SeriesId,
            ParentIndexNumber = file.ParentIndexNumber,
            IndexNumber = number,
        };
        var keys = episode.GetUserDataKeys();
        keys.Remove(file.Id.ToString());
        return keys;
    }
}
