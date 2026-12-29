using System.Collections.Concurrent;
using MediaBrowser.Controller.MediaEncoding;
using MediaBrowser.Controller.Streaming;
using Microsoft.Extensions.Logging;

namespace Gelato.Decorators;

/// <summary>
/// Ends a device's last stream when it starts the next one.
/// </summary>
/// <remarks>
/// A player that is closed or gives up does not always tell Jellyfin, which then lets its ffmpeg go
/// on for a minute. For a local file that costs a disk little. A stream is downloaded as fast as it
/// comes, next to the one that is starting: one went on for 70 s beside a start that took 23 s, and
/// most take 8.
/// </remarks>
public sealed class TranscodeManagerDecorator(
    ITranscodeManager inner,
    ILogger<TranscodeManagerDecorator> log
) : ITranscodeManager, IDisposable
{
    // The playback each device last had a stream remuxed or transcoded for.
    private readonly ConcurrentDictionary<string, string> _last = new(StringComparer.OrdinalIgnoreCase);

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
        // Only HLS: a progressive one ends with its connection, and may be a download.
        if (
            transcodingJobType == TranscodingJobType.Hls
            && state.Request is { DeviceId: { Length: > 0 } device, PlaySessionId: { Length: > 0 } session }
        )
            EndLast(device, session, state.MediaSource?.Path.IsUrl() == true);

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

    private void EndLast(string device, string session, bool stream)
    {
        _last.TryGetValue(device, out var last);
        if (stream)
            _last[device] = session;
        else
            _last.TryRemove(device, out _);

        if (
            last is null
            || string.Equals(last, session, StringComparison.OrdinalIgnoreCase)
            || inner.GetTranscodingJob(last) is not { HasExited: false }
        )
            return;

        log.LogDebug("Playback {Session} starts: ending {Last}, the last stream of its device", session, last);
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

    public void OnTranscodeEndRequest(TranscodingJob job) => inner.OnTranscodeEndRequest(job);

    public ValueTask<IDisposable> LockAsync(string outputPath, CancellationToken cancellationToken) =>
        inner.LockAsync(outputPath, cancellationToken);

    public void Dispose() => (inner as IDisposable)?.Dispose();
}
