using Gelato.Services;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.MediaInfo;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;

namespace Gelato.Filters;

/// <summary>
/// Starts a stream sooner that Jellyfin remuxes for the player: in pieces of 1 to 3 seconds in place of 6.
/// </summary>
/// <remarks>
/// Jellyfin hands out the first piece once the second one is begun, so a player waits for 12 seconds
/// of the film to arrive, or 6. The video is copied, and only cut where it has a full picture: a file
/// with few of them would fall behind the playlist's count of pieces, and the player ask for ones at
/// the end that never come. So only a file whose index was read for its previews and shows that the
/// cuts keep up (<see cref="PictureIndex.Allows"/>).
/// </remarks>
public sealed class ShortPiecesFilter(InstantTrickplay previews) : IAsyncActionFilter
{
    /// <summary>
    /// The lengths to try, the shortest first. Of a film of 86 Mbit/s the first piece was there after
    /// 3.7 seconds with 1, 5 with 2 and 6.8 with 3. Only for heavy files: the playlist has a link per
    /// piece and is not compressed, 4.7 MB for two hours in seconds. A light one is there soon anyway.
    /// </summary>
    private static int[] LengthsFor(MediaSourceInfo source) =>
        source.Bitrate switch
        {
            >= 40_000_000 => [1, 2, 3],
            >= 20_000_000 => [2, 3],
            _ => [3],
        };

    /// <summary>
    /// For a play that comes before the index was read. From a debrid that took 1.5 to 3.5 s, and
    /// long pieces of a heavy film cost more, at every jump again: two of 6 s at 57 Mbit/s took 7.
    /// </summary>
    private static TimeSpan WaitFor(MediaSourceInfo source) =>
        TimeSpan.FromSeconds(
            source.Bitrate switch
            {
                >= 40_000_000 => 4,
                >= 20_000_000 => 2.5,
                _ => 1,
            }
        );

    // Apple's players want 6, and Jellyfin keeps to it for them.
    private static readonly string[] Apple = ["AppleTV", "cfnetwork", "ipad", "iphone", "ipod"];

    public async Task OnActionExecutionAsync(ActionExecutingContext ctx, ActionExecutionDelegate next)
    {
        var done = await next();
        if (
            !ctx.HttpContext.IsPlaybackInfoAction()
            || done.Result is not ObjectResult { Value: PlaybackInfoResponse answer }
        )
            return;

        var agent = ctx.HttpContext.Request.Headers.UserAgent.ToString();
        if (Apple.Any(a => agent.Contains(a, StringComparison.OrdinalIgnoreCase)))
            return;

        var plays = PlayingOf(ctx, answer);

        using var phase = Timing.Of(ctx.HttpContext)?.In(TimedPhase.Index);
        foreach (var source in answer.MediaSources)
        {
            if (
                source.TranscodingUrl is { } url
                && url.Contains(".m3u8?", StringComparison.OrdinalIgnoreCase)
                && !url.Contains("SegmentLength=", StringComparison.OrdinalIgnoreCase)
                && (source == plays ? await previews.IndexOfAsync(source, WaitFor(source)) : previews.IndexOf(source))
                    is { } index
                && LengthsFor(source).FirstOrDefault(index.Allows) is > 0 and var seconds
            )
                source.TranscodingUrl = $"{url}&SegmentLength={seconds}";
        }
    }

    /// <summary>
    /// The version that is about to play: a client that names none gets them all, and plays the one
    /// with the item's id.
    /// </summary>
    internal static MediaSourceInfo? PlayingOf(ActionExecutingContext ctx, PlaybackInfoResponse answer)
    {
        var named = ctx.HttpContext.Items.TryGetValue("MediaSourceId", out var id) ? id as string : null;
        return answer.MediaSources.FirstOrDefault(s => SameId(s.Id, named))
            ?? answer.MediaSources.FirstOrDefault(s => SameId(s.Id, ctx.HttpContext.GetRouteValue("itemId") as string))
            ?? answer.MediaSources.FirstOrDefault();
    }

    private static bool SameId(string? a, string? b) =>
        Guid.TryParse(a, out var first) && Guid.TryParse(b, out var second) && first == second;
}
