using Gelato.Services;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.MediaInfo;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;

namespace Gelato.Filters;

/// <summary>
/// Times how long a player waits for the answer a playback of a stream starts with. Around Gelato's
/// other filters, which do a part of that work.
/// </summary>
public sealed class PlaybackTimingFilter(Lazy<ILibraryManager> library, Timings timings) : IAsyncActionFilter
{
    public async Task OnActionExecutionAsync(ActionExecutingContext ctx, ActionExecutionDelegate next)
    {
        if (!ctx.HttpContext.IsPlaybackInfoAction())
        {
            await next();
            return;
        }

        var timing = timings.Start(TimedOperation.Playback);
        timing.CarryOn(ctx.HttpContext);
        var done = await next();

        var answer = (done.Result as ObjectResult)?.Value as PlaybackInfoResponse;
        var plays = answer is null ? null : ShortPiecesFilter.PlayingOf(ctx, answer);
        // A file of the user's own is Jellyfin's work.
        if (
            !(Guid.TryParse(plays?.ETag, out var id) || ctx.TryGetRouteGuid(out id))
            || library.Value.GetItemById(id)?.IsGelatoPlaybackItem() != true
        )
            return;

        if (done.Exception is { } ex)
            timing.Failed(ex, ctx.HttpContext.RequestAborted);
        else if (plays is null)
            timing.Failed();
        else
            timing.Done();
    }
}
