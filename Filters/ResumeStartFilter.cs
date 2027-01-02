using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.MediaEncoding;
using MediaBrowser.Model.MediaInfo;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.Extensions.Logging;

namespace Gelato.Filters;

/// <summary>
/// Lets a stream that is resumed as HLS start at its position right away.
/// </summary>
/// <remarks>
/// A player asks for the fMP4 header first (piece -1), and Jellyfin starts ffmpeg at the film's
/// beginning for it, waits for two pieces, and starts ffmpeg again for the position. The header is
/// the same wherever ffmpeg starts. So the position goes along in the links: PlaybackInfo's to the
/// playlist, the playlist's to the header. Asked for the header, Jellyfin makes the piece at the
/// position, and the header next to it is handed out.
/// </remarks>
public sealed partial class ResumeStartFilter(
    Lazy<ILibraryManager> library,
    ITranscodeManager transcodes,
    ILogger<ResumeStartFilter> log
) : IAsyncActionFilter
{
    private const string Start = "GelatoStart";
    private const string Piece = "GelatoPiece";

    [GeneratedRegex(@"/(\d+)\.\w+\?.*&runtimeTicks=(\d+)&actualSegmentLengthTicks=(\d+)")]
    private static partial Regex PieceLink { get; }

    public async Task OnActionExecutionAsync(ActionExecutingContext ctx, ActionExecutionDelegate next)
    {
        var action = ctx.HttpContext.GetActionName();
        if (action == "GetHlsVideoSegment" && PieceFor(ctx) is { } piece)
        {
            ctx.ActionArguments["segmentId"] = piece;
            var made = await next();
            if (made.Result is PhysicalFileResult file)
                made.Result = HeaderNextTo(file, piece);
            return;
        }

        var done = await next();
        if (ctx.HttpContext.IsPlaybackInfoAction())
        {
            if (done.Result is ObjectResult { Value: PlaybackInfoResponse answer } && PositionOf(ctx) is > 0 and { } at)
                AddStart(answer, at);
        }
        else if (
            action == "GetVariantHlsVideoPlaylist"
            && done.Result is FileContentResult list
            && long.TryParse(ctx.HttpContext.Request.Query[Start], CultureInfo.InvariantCulture, out var start)
        )
        {
            list.FileContents = Encoding.UTF8.GetBytes(PointHeader(Encoding.UTF8.GetString(list.FileContents), start));
        }
    }

    // The query's or the body's, whose type is Jellyfin.Api's, which plugins do not reference.
    private static long? PositionOf(ActionExecutingContext ctx)
    {
        var body = Argument(ctx, "playbackInfoDto");
        return Argument(ctx, "startTimeTicks") as long?
            ?? body?.GetType().GetProperty("StartTimeTicks")?.GetValue(body) as long?;
    }

    private static object? Argument(ActionExecutingContext ctx, string name) =>
        ctx.ActionArguments.TryGetValue(name, out var value) ? value : null;

    private void AddStart(PlaybackInfoResponse answer, long at)
    {
        foreach (var source in answer.MediaSources)
        {
            if (
                source.TranscodingUrl is { } url
                && url.Contains(".m3u8?", StringComparison.OrdinalIgnoreCase)
                && Guid.TryParse(source.ETag, out var row)
                && library.Value.GetItemById(row)?.IsGelatoPlaybackItem() == true
            )
                source.TranscodingUrl = string.Create(CultureInfo.InvariantCulture, $"{url}&{Start}={at}");
        }
    }

    /// <summary>Gives the link to the header the number and the times of the piece the position is in.</summary>
    private static string PointHeader(string playlist, long start)
    {
        const string None = "&runtimeTicks=0&actualSegmentLengthTicks=0\"";
        if (!playlist.Contains(None, StringComparison.Ordinal))
            return playlist;
        foreach (Match link in PieceLink.Matches(playlist))
        {
            var from = long.Parse(link.Groups[2].Value, CultureInfo.InvariantCulture);
            var length = long.Parse(link.Groups[3].Value, CultureInfo.InvariantCulture);
            if (length == 0 || start >= from + length)
                continue;
            return from == 0
                ? playlist
                : playlist.Replace(
                    None,
                    $"&runtimeTicks={from}&actualSegmentLengthTicks={length}&{Piece}={link.Groups[1].Value}\"",
                    StringComparison.Ordinal
                );
        }
        return playlist;
    }

    /// <summary>
    /// The piece to make for the header. None once the playback has an ffmpeg: the header is there
    /// then, and a player that asks again may be somewhere else.
    /// </summary>
    private int? PieceFor(ActionExecutingContext ctx) =>
        Argument(ctx, "segmentId") is -1
        && int.TryParse(ctx.HttpContext.Request.Query[Piece], CultureInfo.InvariantCulture, out var piece)
        && Argument(ctx, "playSessionId") is string { Length: > 0 } session
        && transcodes.GetTranscodingJob(session) is null
            ? piece
            : null;

    private IActionResult HeaderNextTo(PhysicalFileResult file, int piece)
    {
        var extension = Path.GetExtension(file.FileName);
        var end = piece.ToString(CultureInfo.InvariantCulture) + extension;
        if (file.FileName.EndsWith(end, StringComparison.Ordinal))
        {
            var header = file.FileName[..^end.Length] + "-1" + extension;
            if (File.Exists(header))
            {
                log.LogDebug("A resumed stream starts at piece {Piece}", piece);
                return new PhysicalFileResult(header, file.ContentType) { EnableRangeProcessing = true };
            }
        }
        // The player asks again, and gets it from Jellyfin.
        return new NotFoundResult();
    }
}
