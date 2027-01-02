using System.Collections.Concurrent;
using Gelato.Providers;
using Jellyfin.Data;
using Jellyfin.Extensions;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using Microsoft.Extensions.Logging;

namespace Gelato.Decorators.MediaSources;

/// <summary>
/// Syncs a movie's or an episode's streams from the addon when its page opens, or ahead of a
/// pre-probe, once per <see cref="SyncCacheKey"/> until the stream cache expires.
/// </summary>
/// <remarks>
/// A request waits for its sync on its own thread, so only <see cref="Slots"/> of them may wait at
/// once, and as many playback requests besides: a client asking for thousands of items had every
/// thread waiting on the addon, and the server stopped answering.
/// </remarks>
internal sealed class StreamSyncOnOpen(
    ILibraryManager libraryManager,
    ILogger<MediaSourceManagerDecorator> log,
    Lazy<GelatoManager> manager,
    Lazy<SubtitleProvider> subtitleProvider
)
{
    private readonly ILibraryManager _libraryManager = libraryManager;
    private readonly ILogger<MediaSourceManagerDecorator> _log = log;
    private readonly Lazy<GelatoManager> _manager = manager;
    private readonly Lazy<SubtitleProvider> _subtitleProvider = subtitleProvider;

    // One per user: who opens a title while another user's sync of it runs needs one of their own,
    // or the versions are listed without any of his. The syncs of one title still run one after
    // the other (GelatoManager.SyncStreams).
    private readonly ConcurrentDictionary<Guid, KeyLock> _locks = new();

    private KeyLock LockOf(Guid userId) => _locks.GetOrAdd(userId, _ => new KeyLock());

    private static readonly int Slots = Math.Max(8, Environment.ProcessorCount);

    private const long SkipWarningInterval = 60_000;

    private readonly SemaphoreSlim _pageSlots = new(Slots, Slots);

    // Their own, so pressing play still syncs while many pages are loading.
    private readonly SemaphoreSlim _playbackSlots = new(Slots, Slots);

    private long _lastSkipWarning = -SkipWarningInterval;

    internal static string SyncCacheKey(BaseItem item, Guid userId)
    {
        var syncItemId = (item as Video)?.PrimaryVersionId ?? item.Id;
        var key = $"{syncItemId}:{item.DateCreated.Ticks}";
        return userId != Guid.Empty ? $"{userId}:{key}" : key;
    }

    /// <summary>
    /// Syncs the item's streams for the user, once at a time per item and user, and waits for it: the
    /// version list built next lists what the sync wrote. Skipped, so the list has what the
    /// library holds, when <see cref="Slots"/> requests are waiting for a sync already, and,
    /// unless the request is for playback, when the item's sync failed a moment ago.
    /// </summary>
    internal void SyncNow(
        BaseItem item,
        Guid userId,
        StremioUri uri,
        string cacheKey,
        bool playback
    )
    {
        var syncItemId = (item as Video)?.PrimaryVersionId ?? item.Id;
        if (!playback && _manager.Value.HasStreamSyncFailed(cacheKey, syncItemId))
        {
            return;
        }

        var slots = playback ? _playbackSlots : _pageSlots;
        if (!slots.Wait(0))
        {
            WarnSkipped(item.Id);
            return;
        }

        try
        {
            SyncAndWait(item, userId, uri, cacheKey);
        }
        finally
        {
            slots.Release();
        }
    }

    /// <summary>One warning a minute: the skips come hundreds at a time.</summary>
    private void WarnSkipped(Guid id)
    {
        _log.LogDebug("Not syncing streams for {Id}: too many syncs at once", id);

        var now = Environment.TickCount64;
        var last = Interlocked.Read(ref _lastSkipWarning);
        if (
            now - last >= SkipWarningInterval
            && Interlocked.CompareExchange(ref _lastSkipWarning, now, last) == last
        )
        {
            _log.LogWarning(
                "{Slots} stream syncs are running, further items are listed without one",
                Slots
            );
        }
    }

    private void SyncAndWait(BaseItem item, Guid userId, StremioUri uri, string cacheKey)
    {
        // Bug in web UI that calls the detail page twice. So that's why there's a lock.
        LockOf(userId)
            .RunSingleFlightAsync(
                item.Id,
                async ct =>
                {
                    _log.LogDebug("GetStaticMediaSources refreshing streams for {Id}", item.Id);

                    // Prewarm subtitle cache in the background if Gelato Subtitles
                    // is enabled for this library.
                    var libraryOptions = _libraryManager.GetLibraryOptions(item);
                    var subtitlePrewarmEnabled =
                        libraryOptions.SubtitleDownloadLanguages?.Length > 0
                        && !libraryOptions.DisabledSubtitleFetchers.Contains(
                            "Gelato Subtitles",
                            StringComparer.OrdinalIgnoreCase
                        );

                    if (subtitlePrewarmEnabled)
                    {
                        _ = Task.Run(async () =>
                        {
                            try
                            {
                                await _subtitleProvider
                                    .Value.GetSubtitlesAsync(
                                        uri.ExternalId,
                                        uri.MediaType,
                                        false,
                                        CancellationToken.None
                                    )
                                    .ConfigureAwait(false);
                            }
                            catch (Exception ex) when (IsAddonFailure(ex))
                            {
                                // The addon client logged it.
                                _log.LogDebug(ex, "Subtitle prewarm failed for {Uri}", uri);
                            }
                            catch (Exception ex)
                            {
                                _log.LogWarning(ex, "Subtitle prewarm failed for {Uri}", uri);
                            }
                        });
                    }

                    await SyncOrRememberFailureAsync(item, userId, cacheKey, true, ct)
                        .ConfigureAwait(false);
                }
            )
            .GetAwaiter()
            .GetResult();

        // refresh item
        _libraryManager.GetItemById(item.Id);
    }

    /// <summary>
    /// The sync inside the item's and user's single flight. It does not throw: every request that joins the
    /// flight would get the exception.
    /// </summary>
    private async Task SyncOrRememberFailureAsync(
        BaseItem item,
        Guid userId,
        string cacheKey,
        bool waitedFor,
        CancellationToken ct
    )
    {
        var manager = _manager.Value;
        var generation = manager.CacheGeneration;
        try
        {
            var count = await manager
                .SyncStreams(item, userId, ct, waitedFor)
                .ConfigureAwait(false);
            if (count > 0)
            {
                manager.SetStreamSync(cacheKey, generation);
            }
        }
        catch (Exception ex)
        {
            manager.SetStreamSyncFailed(cacheKey, generation);
            if (IsAddonFailure(ex))
            {
                // The addon client logged it.
                _log.LogDebug(ex, "Failed to sync streams for {Id}", item.Id);
            }
            else
            {
                _log.LogError(ex, "Failed to sync streams for {Id}", item.Id);
            }
        }
    }

    private static bool IsAddonFailure(Exception ex) =>
        ex is HttpRequestException or TaskCanceledException;

    /// <summary>The sync <see cref="SyncNow"/> runs, when the item's streams are not synced.</summary>
    internal async Task SyncIfDueAsync(BaseItem item, Guid userId)
    {
        var manager = _manager.Value;

        var syncKey = SyncCacheKey(item, userId);
        var syncItemId = (item as Video)?.PrimaryVersionId ?? item.Id;
        if (
            !manager.HasStreamSync(syncKey, syncItemId)
            && !manager.HasStreamSyncFailed(syncKey, syncItemId)
        )
        {
            await LockOf(userId)
                .RunSingleFlightAsync(
                    item.Id,
                    ct => SyncOrRememberFailureAsync(item, userId, syncKey, false, ct)
                )
                .ConfigureAwait(false);
        }
    }
}
