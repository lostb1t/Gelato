using System.Text.RegularExpressions;
using Gelato.Services;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.MediaEncoding;
using MediaBrowser.Model.Dlna;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.MediaInfo;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.Extensions.Logging;

namespace Gelato.Filters;

/// <summary>
/// Leaves out the subtitles inside a stream's file that a player would wait for all film long, or has the
/// addon's in their place.
/// </summary>
/// <remarks>
/// A player that cannot take one out of the film itself asks for it as a file or has it burnt in, and
/// Jellyfin reads the whole film for that: Android TV does not start before it has it, and the web
/// player shows it minutes later. Only the answer to PlaybackInfo is changed, which is for one player and one
/// playback: the item's page lists them all, and a player that reads the file gets them all.
/// One with few lines stays, it is read by the film's index (<see cref="EmbeddedSubtitle"/>), and so does
/// one per language the addon has a subtitle in: that one's text is given out for it (<see cref="AddonSubtitles"/>).
/// </remarks>
public sealed partial class SlowSubtitleFilter(
    Lazy<ILibraryManager> library,
    InstantTrickplay previews,
    AddonSubtitles addon,
    ILogger<SlowSubtitleFilter> log
) : IAsyncActionFilter
{
    /// <summary>How long a playback waits for what is asked here: it goes on without.</summary>
    private static readonly TimeSpan AtMost = TimeSpan.FromSeconds(4);

    /// <summary>What a link says of the subtitle to burn in.</summary>
    [GeneratedRegex("&Subtitle(StreamIndex|Method|Codec)=[^&]*", RegexOptions.IgnoreCase)]
    private static partial Regex Named { get; }

    public async Task OnActionExecutionAsync(ActionExecutingContext ctx, ActionExecutionDelegate next)
    {
        var done = await next();
        if (
            !ctx.HttpContext.IsPlaybackInfoAction()
            || done.Result is not ObjectResult { Value: PlaybackInfoResponse answer }
        )
            return;
        var plays = ShortPiecesFilter.PlayingOf(ctx, answer);
        using var phase = Timing.Of(ctx.HttpContext)?.In(TimedPhase.Subtitles);
        foreach (var source in answer.MediaSources)
        {
            if (
                !source.MediaStreams.Any(Extracted)
                || !Guid.TryParse(source.ETag, out var row)
                || library.Value.GetItemById(row)?.IsGelatoPlaybackItem() != true
            )
                continue;
            var index = (
                source == plays
                    ? await previews.IndexOfAsync(source, AtMost)
                    : previews.IndexOf(source)
            ) as MatroskaIndex;
            var slow = source
                .MediaStreams.Where(s =>
                    Extracted(s)
                    && index?.Subtitles.ContainsKey(EncodingHelper.FindIndex(source.MediaStreams, s)) != true
                )
                .ToHashSet();
            if (source == plays && slow.Count > 0)
                slow.ExceptWith(await ReplacedAsync(source, slow));
            Hide(source, slow.Contains);
        }
    }

    /// <summary>
    /// The ones that stay with the addon's text: one per language, as it would be the same text, and none
    /// where the addon's is attached to the title already.
    /// </summary>
    private async Task<List<MediaStream>> ReplacedAsync(MediaSourceInfo source, HashSet<MediaStream> slow)
    {
        var until = DateTime.UtcNow + AtMost;
        try
        {
            var languages = await addon.LanguagesAsync(source).WaitAsync(AtMost);
            foreach (var s in source.MediaStreams)
                if (s is { Type: MediaStreamType.Subtitle, IsExternal: true } && addon.CodeOf(s.Language) is { } code)
                    languages.Remove(code);
            var chosen = source.DefaultSubtitleStreamIndex;
            var replaced = slow.Where(s => !s.IsForced && addon.CodeOf(s.Language) is { } code && languages.Contains(code))
                .OrderByDescending(s => s.Index == chosen)
                .ThenBy(s => s.IsHearingImpaired)
                .ThenBy(s => s.Index)
                .DistinctBy(s => addon.CodeOf(s.Language))
                .ToList();
            // The one it starts with has to be there: ffmpeg does not start without the one it burns in.
            if (replaced.Find(s => s.Index == chosen) is { } first)
            {
                var left = until - DateTime.UtcNow;
                if (await FileInTimeAsync(source, first, left > TimeSpan.Zero ? left : TimeSpan.Zero) is null)
                    replaced.Remove(first);
            }
            foreach (var s in replaced)
            {
                // Says whose text it is: it may be made for another cut. The answer is a copy, the title keeps its own.
                s.Title = $"{s.LocalizedLanguage ?? s.Language} (addon)";
                s.IsHearingImpaired = false;
            }
            return replaced;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            log.LogDebug("Subtitles: the addon's are not known: {Error}", ex.GetType().Name);
            return [];
        }
    }

    private async Task<string?> FileInTimeAsync(MediaSourceInfo source, MediaStream stream, TimeSpan wait)
    {
        try
        {
            return await addon.FileAsync(source, stream.Language).WaitAsync(wait);
        }
        catch (TimeoutException)
        {
            return null;
        }
    }

    private static bool Extracted(MediaStream stream) =>
        stream is { Type: MediaStreamType.Subtitle, IsExternal: false, IsTextSubtitleStream: true }
        && stream.DeliveryMethod is SubtitleDeliveryMethod.External or SubtitleDeliveryMethod.Encode;

    private static void Hide(MediaSourceInfo source, Func<MediaStream, bool> slow)
    {
        var chosen = source.MediaStreams.FirstOrDefault(s => s.Index == source.DefaultSubtitleStreamIndex && slow(s));
        // The web player finds a stream by its place in the list, so something stays there. New
        // ones: the playback goes on with the streams these were.
        source.MediaStreams =
        [
            .. source.MediaStreams.Select(s =>
                slow(s) ? new MediaStream { Type = MediaStreamType.Data, Index = s.Index } : s
            ),
        ];
        if (chosen is null)
            return;
        source.TranscodingUrl = source.TranscodingUrl is { } url ? Named.Replace(url, "") : null;
        // The addon's before one inside the film: what is left there is short.
        source.DefaultSubtitleStreamIndex = source
            .MediaStreams.Where(s =>
                s.Type == MediaStreamType.Subtitle
                && s.DeliveryMethod == SubtitleDeliveryMethod.External
                && s.IsForced == chosen.IsForced
                && !string.IsNullOrEmpty(s.Language)
                && string.Equals(s.Language, chosen.Language, StringComparison.OrdinalIgnoreCase)
            )
            .MaxBy(s => s.IsExternal)
            ?.Index;
    }
}
