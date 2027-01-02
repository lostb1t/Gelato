using System.Collections.Concurrent;
using System.Globalization;
using Gelato.Services;
using MediaBrowser.Common;
using MediaBrowser.Controller.MediaEncoding;
using MediaBrowser.Controller.Streaming;
using MediaBrowser.Model.Dto;
using Microsoft.Extensions.Logging;

namespace Gelato.Decorators;

/// <summary>
/// Ends a device's last stream when it starts the next one, and corrects how ffmpeg jumps in one.
/// Previews made ahead wait for it to play, and what is kept of its file is read from here.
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
    KeptBytes kept,
    Timings timings,
    ILogger<TranscodeManagerDecorator> log
) : ITranscodeManager, IDisposable
{
    // The playback each device last had a stream remuxed or transcoded for.
    private readonly ConcurrentDictionary<string, string> _last = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// ffmpeg looks for the key that ends it as often as it says how far it is, by itself every half
    /// second. At a jump Jellyfin waits for the last one to end before it starts the next: a copied
    /// film took 0.4 s for that, and takes 0.03 so.
    /// </summary>
    private const string EndsSoon = "-stats_period 0.1 ";

    // What each stream's ffmpeg was given to open, and when, by its output.
    private readonly ConcurrentDictionary<string, (string Address, DateTime At)> _addresses = new(StringComparer.Ordinal);

    // The playbacks ended here, and the devices one of which came back, each with when.
    private readonly ConcurrentDictionary<string, DateTime> _ended = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, DateTime> _several = new(StringComparer.OrdinalIgnoreCase);
    private static readonly TimeSpan Remembered = TimeSpan.FromHours(6);

    public async Task<TranscodingJob> StartFfMpeg(
        StreamState state,
        string outputPath,
        string commandLineArguments,
        Guid userId,
        TranscodingJobType transcodingJobType,
        CancellationTokenSource cancellationTokenSource,
        string? workingDirectory = null
    )
    {
        // A piece outside what the playback's ffmpeg makes has Jellyfin start the next one.
        var jump =
            state.Request is { DeviceId: { } id, PlaySessionId: { Length: > 0 } playback }
            && _last.TryGetValue(id, out var last)
            && string.Equals(last, playback, StringComparison.OrdinalIgnoreCase);
        var timing = timings.Start(jump ? TimedOperation.Jump : TimedOperation.VideoStart);
        // Only a progressive one is there at once: an HLS one when its first piece is.
        var counts = transcodingJobType == TranscodingJobType.Hls && state.MediaSource?.Path.IsUrl() == true;
        try
        {
            var job = await StartAsync(
                    state,
                    outputPath,
                    commandLineArguments,
                    userId,
                    transcodingJobType,
                    cancellationTokenSource,
                    workingDirectory
                )
                .ConfigureAwait(false);
            if (counts)
                timing.Done();
            return job;
        }
        catch (Exception ex) when (counts)
        {
            timing.Failed(ex, cancellationTokenSource.Token);
            throw;
        }
    }

    private async Task<TranscodingJob> StartAsync(
        StreamState state,
        string outputPath,
        string commandLineArguments,
        Guid userId,
        TranscodingJobType transcodingJobType,
        CancellationTokenSource cancellationTokenSource,
        string? workingDirectory
    )
    {
        var hls = transcodingJobType == TranscodingJobType.Hls;
        var stream = state.MediaSource?.Path.IsUrl() == true;
        // Only HLS: a progressive one ends with its connection, and may be a download.
        if (hls && state.Request is { DeviceId: { Length: > 0 } device, PlaySessionId: { Length: > 0 } session })
            EndLast(device, session, stream);

        string? address = null;
        var atHost = commandLineArguments;
        if (hls && stream)
        {
            commandLineArguments = EndsSoon + WithSoundFromTheStart(commandLineArguments);
            atHost = commandLineArguments;
            (commandLineArguments, address) = WithKept(commandLineArguments, state.MediaSource!);
            previews.StreamStarts(outputPath);
            WithdrawOld(outputPath);
            if (address is not null)
                _addresses[outputPath] = (address, DateTime.UtcNow);
        }

        try
        {
            if (address is null)
                return await AtHostAsync(cancellationTokenSource).ConfigureAwait(false);
            var job = await RunAsync(commandLineArguments, cancellationTokenSource).ConfigureAwait(false);
            if (!kept.Refused(address))
                return job;
            // With what is kept it opens a film whose link ran out too, and ends with an empty piece
            // and no error: the player has to hear of one.
            for (var i = 0; !job.HasExited && i < 50; i++)
                await Task.Delay(10).ConfigureAwait(false);
            if (!await ClearAsync(state, outputPath, transcodingJobType, true).ConfigureAwait(false))
                return job;
            kept.Withdraw(address);
        }
        catch (Exception ex) when (ex is FfmpegException && address is not null)
        {
            // Ended for a jump, or by its player: nobody waits for it.
            if (!kept.Offers(address) || !await ClearAsync(state, outputPath, transcodingJobType, false).ConfigureAwait(false))
                throw;
            // The first one took its source with it.
            var job = await AtHostAsync(new CancellationTokenSource()).ConfigureAwait(false);
            kept.Failed(address);
            return job;
        }
        return await AtHostAsync(new CancellationTokenSource()).ConfigureAwait(false);

        Task<TranscodingJob> RunAsync(string arguments, CancellationTokenSource cts) =>
            inner.StartFfMpeg(state, outputPath, arguments, userId, transcodingJobType, cts, workingDirectory);

        async Task<TranscodingJob> AtHostAsync(CancellationTokenSource cts)
        {
            try
            {
                return await RunAsync(atHost, cts).ConfigureAwait(false);
            }
            catch (FfmpegException) when (hls && stream)
            {
                await ClearAsync(state, outputPath, transcodingJobType, false).ConfigureAwait(false);
                throw;
            }
        }
    }

    /// <summary>
    /// Withdraws the address of the ffmpeg an output had before, and those of the ones Jellyfin
    /// ended by itself, a minute after their player was last heard of.
    /// </summary>
    private void WithdrawOld(string output)
    {
        foreach (var (key, (address, at)) in _addresses)
        {
            if (
                key == output
                || (
                    DateTime.UtcNow - at > TimeSpan.FromMinutes(1)
                    && inner.GetTranscodingJob(key, TranscodingJobType.Hls) is not { HasExited: false }
                )
            )
                Withdraw(key, (address, at));
        }
    }

    private void Withdraw(string output, (string Address, DateTime At) given)
    {
        // Not the one the next ffmpeg has got meanwhile.
        if (_addresses.TryRemove(KeyValuePair.Create(output, given)))
            kept.Withdraw(given.Address);
    }

    /// <summary>
    /// Has Jellyfin forget an ffmpeg that did not start. It keeps it as one a request still waits
    /// for, and every later request of the playback waits for that one to end.
    /// </summary>
    /// <param name="pieces">Deletes what it wrote as well.</param>
    private async Task<bool> ClearAsync(StreamState state, string output, TranscodingJobType type, bool pieces)
    {
        if (
            state.Request is not { DeviceId: { } device, PlaySessionId: { Length: > 0 } session }
            || inner.GetTranscodingJob(output, type) is not { HasExited: true } job
        )
            return false;
        // It is taken apart by itself right after its end.
        for (var i = 0; job.Process is not null && i < 100; i++)
            await Task.Delay(10).ConfigureAwait(false);
        await inner.KillTranscodingJobs(device, session, _ => pieces).ConfigureAwait(false);
        return true;
    }

    /// <summary>
    /// Has ffmpeg open the stream here when parts of its file are kept, and ask on where they end.
    /// </summary>
    private (string Arguments, string? Address) WithKept(string arguments, MediaSourceInfo source)
    {
        var input = $"-i \"{source.Path}\"";
        var at = arguments.IndexOf(input, StringComparison.Ordinal);
        if (
            at < 0
            || StreamLinks.AsHttpUri(source.Path) is not { } link
            || previews.FileOf(source) is not { } file
            || kept.AddressFor(file, link, start => previews.AheadOf(source, SeekOf(arguments[..at]), start)) is not { } address
        )
            return (arguments, null);
        log.LogDebug("ffmpeg reads the stream's header and index from here");
        return (
            // By itself it waits up to two minutes between its tries.
            $"{arguments[..at]}-reconnect 1 -reconnect_delay_max 2 -i \"{address}\"{arguments[(at + input.Length)..]}",
            address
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

    /// <summary>Where ffmpeg is told to start, in seconds.</summary>
    private static double? SeekOf(string arguments)
    {
        const string Seek = "-ss ";
        var at = arguments.IndexOf(Seek, StringComparison.Ordinal);
        return
            at >= 0
            && TimeSpan.TryParse(
                arguments[(at + Seek.Length)..].Split(' ')[0],
                CultureInfo.InvariantCulture,
                out var time
            )
            ? time.TotalSeconds
            : null;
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
                await KillTranscodingJobs(device, last, _ => true).ConfigureAwait(false);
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

    public async Task KillTranscodingJobs(string deviceId, string? playSessionId, Func<string, bool> deleteFiles)
    {
        var output = string.IsNullOrWhiteSpace(playSessionId) ? null : inner.GetTranscodingJob(playSessionId)?.Path;
        var known = _addresses.TryGetValue(output ?? "", out var given);
        await inner.KillTranscodingJobs(deviceId, playSessionId, deleteFiles).ConfigureAwait(false);
        if (known)
            Withdraw(output!, given);
    }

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
