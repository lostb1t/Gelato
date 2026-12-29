using System.Reflection;
using MediaBrowser.Controller.MediaEncoding;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.MediaInfo;

namespace Gelato.Decorators;

/// <summary>
/// Jellyfin's encoder, with a probe of a stream analysing one second of it.
/// </summary>
/// <remarks>
/// ffprobe reads as many seconds as the settings say, 5 by default: 30 MB of a heavy film, before
/// its playback starts. The header of a Matroska or MP4 file lists the tracks, and the first
/// pictures and sounds have the rest.
/// A proxy and not a class with every member: only one of them is of interest here.
/// </remarks>
public class MediaEncoderProxy : DispatchProxy, IDisposable
{
    private const int Milliseconds = 1000;

    /// <summary>Set around the probe of a file whose header lists its tracks.</summary>
    internal static readonly AsyncLocal<bool> Shortly = new();

    private IMediaEncoder _inner = null!;

    public static IMediaEncoder Around(IMediaEncoder inner)
    {
        var proxy = Create<IMediaEncoder, MediaEncoderProxy>();
        ((MediaEncoderProxy)(object)proxy)._inner = inner;
        return proxy;
    }

    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) =>
        targetMethod!.Name == nameof(IMediaEncoder.GetMediaInfo)
        && Shortly.Value
        && args is [MediaInfoRequest { MediaSource: { AnalyzeDurationMs: null } } request, CancellationToken ct]
            ? ProbeAsync(request, ct)
            : targetMethod.Invoke(_inner, BindingFlags.DoNotWrapExceptions, null, args, null);

    private async Task<MediaInfo> ProbeAsync(MediaInfoRequest request, CancellationToken ct)
    {
        request.MediaSource.AnalyzeDurationMs = Milliseconds;
        try
        {
            var info = await _inner.GetMediaInfo(request, ct).ConfigureAwait(false);
            if (IsWhole(info))
                return info;
        }
        finally
        {
            request.MediaSource.AnalyzeDurationMs = null;
        }
        return await _inner.GetMediaInfo(request, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Whether a second was enough to know every picture's size and every sound's channels. A frame
    /// rate is measured, which takes more than a few frames.
    /// </summary>
    private static bool IsWhole(MediaInfo info) =>
        info.MediaStreams.Any(s => s.Type == MediaStreamType.Video)
        && info.MediaStreams.All(s =>
            s.Type switch
            {
                MediaStreamType.Video => s.Width > 0 && s.Height > 0 && (s.RealFrameRate ?? s.AverageFrameRate) >= 10,
                MediaStreamType.Audio => s.Channels > 0 && s.SampleRate > 0,
                _ => true,
            }
        );

    public void Dispose()
    {
        (_inner as IDisposable)?.Dispose();
        GC.SuppressFinalize(this);
    }
}
