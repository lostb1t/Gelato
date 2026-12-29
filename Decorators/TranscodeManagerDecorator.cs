using System.Collections.Concurrent;
using Gelato.Services;
using MediaBrowser.Controller.MediaEncoding;
using MediaBrowser.Controller.Streaming;
using Microsoft.Extensions.Logging;

namespace Gelato.Decorators;

/// <summary>
/// Ends a device's last stream when it starts the next one, and corrects how ffmpeg jumps in one.
/// Previews made ahead wait for it to play.
/// </summary>
/// <remarks>
/// A player that is closed or gives up does not always tell Jellyfin, which then lets its ffmpeg go
/// on for a minute. For a local file that costs a disk little. A stream is downloaded as fast as it
/// comes, next to the one that is starting: one went on for 70 s beside a start that took 23 s, and
/// most take 8.
/// Two browser tabs are one device to Jellyfin. The one whose stream was ended asks for its next
/// piece: it is watched, and ending the other in turn had them stop each other for good. So a
/// playback that comes back turns this off for its device for a while.
/// </remarks>
public sealed class TranscodeManagerDecorator(
    ITranscodeManager inner,
    InstantTrickplay previews,
    ILogger<TranscodeManagerDecorator> log
) : ITranscodeManager, IDisposable
{
    // The playback each device last had a stream remuxed or transcoded for.
    private readonly ConcurrentDictionary<string, string> _last = new(StringComparer.OrdinalIgnoreCase);

    // The playbacks ended here, and the devices one of which came back, each with when.
    private readonly ConcurrentDictionary<string, DateTime> _ended = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, DateTime> _several = new(StringComparer.OrdinalIgnoreCase);
    private static readonly TimeSpan Remembered = TimeSpan.FromHours(6);

    public Task<TranscodingJob> StartFfMpeg(
        StreamState state,
        string outputPath,
        string commandLineArguments,
        Guid userId,
        TranscodingJobType transcodingJobType,
        CancellationTokenSource cancellationTokenSource,
        string? workingDirectory = null
    )
    {
        var hls = transcodingJobType == TranscodingJobType.Hls;
        var stream = state.MediaSource?.Path.IsUrl() == true;
        // Only HLS: a progressive one ends with its connection, and may be a download.
        if (hls && state.Request is { DeviceId: { Length: > 0 } device, PlaySessionId: { Length: > 0 } session })
            EndLast(device, session, stream);

        if (hls && stream)
        {
            commandLineArguments = WithSoundFromTheStart(commandLineArguments);
            previews.StreamStarts(outputPath);
        }

        return inner.StartFfMpeg(
            state,
            outputPath,
            commandLineArguments,
            userId,
            transcodingJobType,
            cancellationTokenSource,
            workingDirectory
        );
    }

    /// <summary>
    /// Has the sound of a remuxed stream start where its picture does after a jump.
    /// </summary>
    /// <remarks>
    /// Jellyfin seeks half a second past the piece's start, for ffmpeg to take the full picture
    /// there. ffmpeg starts the copied picture at that one, and cuts converted sound at the exact
    /// time. A player that jumped into the half second without sound asks for the piece before,
    /// and Jellyfin starts ffmpeg all over again for it.
    /// </remarks>
    private static string WithSoundFromTheStart(string arguments)
    {
        const string Seek = "-ss ";
        var seek = arguments.IndexOf(Seek, StringComparison.Ordinal);
        var input = arguments.IndexOf("-i ", StringComparison.Ordinal);
        return
            seek >= 0
            && seek < input
            && arguments.Contains("-codec:v:0 copy", StringComparison.Ordinal)
            && !arguments.Contains("-noaccurate_seek", StringComparison.Ordinal)
            ? arguments.Insert(seek, "-noaccurate_seek ")
            : arguments;
    }

    private void EndLast(string device, string session, bool stream)
    {
        _last.TryGetValue(device, out var last);
        if (stream)
            _last[device] = session;
        else
            _last.TryRemove(device, out _);

        var now = DateTime.UtcNow;
        Forget(_ended, now);
        Forget(_several, now);
        if (_ended.TryRemove(session, out _))
        {
            log.LogDebug("Playback {Session} came back: its device plays several streams", session);
            _several[device] = now;
        }

        if (
            last is null
            || _several.ContainsKey(device)
            || string.Equals(last, session, StringComparison.OrdinalIgnoreCase)
            || inner.GetTranscodingJob(last) is not { HasExited: false }
        )
            return;

        log.LogDebug("Playback {Session} starts: ending {Last}, the last stream of its device", session, last);
        _ended[last] = now;
        // Not waited for: ffmpeg gets some seconds to stop.
        _ = Task.Run(async () =>
        {
            try
            {
                await inner.KillTranscodingJobs(device, last, _ => true).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                log.LogWarning(ex, "Could not end the last stream of a device");
            }
        });
    }

    private static void Forget(ConcurrentDictionary<string, DateTime> known, DateTime now)
    {
        foreach (var (key, at) in known)
        {
            if (now - at > Remembered)
                known.TryRemove(key, out _);
        }
    }

    public TranscodingJob? GetTranscodingJob(string playSessionId) => inner.GetTranscodingJob(playSessionId);

    public TranscodingJob? GetTranscodingJob(string path, TranscodingJobType type) =>
        inner.GetTranscodingJob(path, type);

    public void PingTranscodingJob(string playSessionId, bool? isUserPaused) =>
        inner.PingTranscodingJob(playSessionId, isUserPaused);

    public Task KillTranscodingJobs(string deviceId, string? playSessionId, Func<string, bool> deleteFiles) =>
        inner.KillTranscodingJobs(deviceId, playSessionId, deleteFiles);

    public void ReportTranscodingProgress(
        TranscodingJob job,
        StreamState state,
        TimeSpan? transcodingPosition,
        float? framerate,
        double? percentComplete,
        long? bytesTranscoded,
        int? bitRate
    ) =>
        inner.ReportTranscodingProgress(
            job,
            state,
            transcodingPosition,
            framerate,
            percentComplete,
            bytesTranscoded,
            bitRate
        );

    public TranscodingJob? OnTranscodeBeginRequest(string path, TranscodingJobType type) =>
        inner.OnTranscodeBeginRequest(path, type);

    public void OnTranscodeEndRequest(TranscodingJob job)
    {
        inner.OnTranscodeEndRequest(job);
        if (job.Path is { } output)
            previews.PieceServed(output);
    }

    public ValueTask<IDisposable> LockAsync(string outputPath, CancellationToken cancellationToken) =>
        inner.LockAsync(outputPath, cancellationToken);

    public void Dispose() => (inner as IDisposable)?.Dispose();
}
