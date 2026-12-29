using Gelato.Services;
using MediaBrowser.Model.MediaInfo;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;

namespace Gelato.Filters;

/// <summary>
/// Starts a stream sooner that Jellyfin remuxes for the player: in pieces of 3 seconds in place of 6.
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
    private const int Seconds = 3;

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

        foreach (var source in answer.MediaSources)
        {
            if (
                source.TranscodingUrl is { } url
                && url.Contains(".m3u8?", StringComparison.OrdinalIgnoreCase)
                && !url.Contains("SegmentLength=", StringComparison.OrdinalIgnoreCase)
                && previews.IndexOf(source)?.Allows(Seconds) == true
            )
                source.TranscodingUrl = $"{url}&SegmentLength={Seconds}";
        }
    }
}
