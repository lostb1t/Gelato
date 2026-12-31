using Gelato.Decorators;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Dto;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.Extensions.Logging;

namespace Gelato.Filters;

/// <summary>
/// Marks a stream dead whose server refuses the connection when a player asks for its video, so that
/// the title's next start moves on to another one, with "try the next stream" on.
/// </summary>
/// <remarks>
/// Jellyfin fetches a stream that plays as it is by itself, and its link is not checked again once it
/// was probed: every start got the same server. The request that fails stays failed.
/// Only a connection that failed counts: a server that answers, with an error too, or that Jellyfin
/// gave up waiting for says nothing certain, and a player that hangs up says nothing at all.
/// </remarks>
public sealed class DeadStreamFilter(IMediaSourceManager mediaSourceManager, ILogger<DeadStreamFilter> log)
    : IAsyncActionFilter
{
    public async Task OnActionExecutionAsync(ActionExecutingContext ctx, ActionExecutionDelegate next)
    {
        var done = await next();
        // The source is only there once Jellyfin has it: what fails after that is the stream itself.
        if (
            done.Exception is not HttpRequestException { HttpRequestError: HttpRequestError.ConnectionError }
            || !GelatoPlugin.Instance!.Configuration.PlaybackFailover
            || ctx.HttpContext.RequestAborted.IsCancellationRequested
            || ctx.GetActionName() is not ("GetVideoStream" or "GetVideoStreamByContainer")
            || mediaSourceManager is not MediaSourceManagerDecorator decorator
            || ctx.HttpContext.Items[MediaSourceManagerDecorator.PlayedSourceKey] is not MediaSourceInfo source
        )
            return;

        decorator.MarkDead(source);
        // No URL in the log: stream links carry the debrid key.
        log.LogWarning(
            "The server of stream {Source} could not be reached: the next start moves on from it",
            source.Id
        );
    }
}
