using Gelato.Services;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.MediaEncoding;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.MediaInfo;

namespace Gelato.Decorators;

/// <summary>
/// Gives a stream's embedded subtitle out by its lines' places in the file, or the addon's in its place.
/// </summary>
/// <remarks>
/// Jellyfin extracts every subtitle of a file before it answers for one, and reads the whole film for that:
/// 81 GB for 20 forced lines. The Android apps do not start a film before they have its subtitle.
/// </remarks>
public sealed class SubtitleEncoderDecorator(
    ISubtitleEncoder inner,
    Lazy<IMediaSourceManager> sources,
    InstantTrickplay previews,
    AddonSubtitles addon
) : ISubtitleEncoder
{
    /// <summary>
    /// Set while Jellyfin converts a subtitle read here to the format a client wants: the source it asks
    /// for has that subtitle as a file.
    /// </summary>
    internal static readonly AsyncLocal<MediaSourceInfo?> Read = new();

    public async Task<Stream> GetSubtitles(
        BaseItem item,
        string mediaSourceId,
        int subtitleStreamIndex,
        string outputFormat,
        long startTimeTicks,
        long endTimeTicks,
        bool preserveOriginalTimestamps,
        CancellationToken cancellationToken
    )
    {
        if (item is Video)
        {
            var source = (
                await sources
                    .Value.GetPlaybackMediaSources(item, null, true, false, cancellationToken)
                    .ConfigureAwait(false)
            ).FirstOrDefault(s => string.Equals(s.Id, mediaSourceId, StringComparison.OrdinalIgnoreCase));
            var stream = source?.MediaStreams.FirstOrDefault(s =>
                s.Type == MediaStreamType.Subtitle && s.Index == subtitleStreamIndex
            );
            if (
                source is not null
                && stream is not null
                && await FileOfAsync(source, stream, cancellationToken).ConfigureAwait(false) is { } file
            )
                Read.Value = new MediaSourceInfo
                {
                    Id = source.Id,
                    Path = file,
                    Protocol = MediaProtocol.File,
                    MediaStreams =
                    [
                        new MediaStream
                        {
                            Type = MediaStreamType.Subtitle,
                            Index = stream.Index,
                            Codec = stream.Codec,
                            Language = stream.Language,
                            IsExternal = true,
                            Path = file,
                        },
                    ],
                };
        }
        return await inner
            .GetSubtitles(
                item!,
                mediaSourceId,
                subtitleStreamIndex,
                outputFormat,
                startTimeTicks,
                endTimeTicks,
                preserveOriginalTimestamps,
                cancellationToken
            )
            .ConfigureAwait(false);
    }

    public Task<string> GetSubtitleFileCharacterSet(
        MediaStream subtitleStream,
        string language,
        MediaSourceInfo mediaSource,
        CancellationToken cancellationToken
    ) => inner.GetSubtitleFileCharacterSet(subtitleStream, language, mediaSource, cancellationToken);

    public async Task<string> GetSubtitleFilePath(
        MediaStream subtitleStream,
        MediaSourceInfo mediaSource,
        CancellationToken cancellationToken
    ) =>
        await FileOfAsync(mediaSource, subtitleStream, cancellationToken).ConfigureAwait(false)
        ?? await inner.GetSubtitleFilePath(subtitleStream, mediaSource, cancellationToken).ConfigureAwait(false);

    public Task ExtractAllExtractableSubtitles(MediaSourceInfo mediaSource, CancellationToken cancellationToken) =>
        inner.ExtractAllExtractableSubtitles(mediaSource, cancellationToken);

    private async Task<string?> FileOfAsync(MediaSourceInfo source, MediaStream stream, CancellationToken ct)
    {
        if (
            stream is not { Type: MediaStreamType.Subtitle, IsExternal: false, IsTextSubtitleStream: true }
            || StreamLinks.AsHttpUri(source.Path) is null
        )
            return null;
        var number = EncodingHelper.FindIndex(source.MediaStreams, stream);
        if (number < 0)
            return null;
        if (await previews.SubtitleAsync(source, number).WaitAsync(ct).ConfigureAwait(false) is { } read)
            return read;
        // As SlowSubtitleFilter offered it. The addon's are of the whole film, not of its signs.
        return stream.IsForced ? null : await addon.FileAsync(source, stream.Language).WaitAsync(ct).ConfigureAwait(false);
    }
}
