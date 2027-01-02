using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using Gelato.Decorators.MediaSources;
using Jellyfin.Database.Implementations.Entities;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.MediaEncoding;
using MediaBrowser.Controller.Persistence;
using MediaBrowser.Controller.Session;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Gelato.Services;

/// <summary>
/// Scrubbing previews for streams, made when a client asks for one.
/// </summary>
/// <remarks>
/// Clients are told that a stream has a preview every ten seconds, each a file of its own, before
/// any exists. The one they ask for is then made: the file's index says where the closest full
/// picture is, one range request on an open connection fetches it, and ffmpeg only decodes it.
/// Once a stream has played a while, some spread over it are made ahead, for the ones asked for too fast,
/// and with <see cref="PluginConfiguration.FillPreviews"/> all the others, one after the other.
/// </remarks>
public sealed class InstantTrickplay(
    IHttpClientFactory http,
    KeptBytes kept,
    IMediaEncoder encoder,
    PreviewFiles files,
    Lazy<ILibraryManager> library,
    Lazy<ISessionManager> sessions,
    Lazy<IMediaSourceManager> sources,
    IHttpContextAccessor request,
    IChapterRepository chapters,
    Timings timings,
    ILogger<InstantTrickplay> log
) : IHostedService
{
    public const int Width = 320;
    private const int Height = 180;
    public const int IntervalMs = 10_000;

    /// <summary>The HttpClient previews are fetched with.</summary>
    public const string ClientName = "GelatoPreviews";

    /// <summary>
    /// Open connections per host. A debrid service takes many of them for abuse, and playback needs
    /// its own.
    /// </summary>
    public const int Connections = 2;

    /// <summary>Previews of a stream made at once while a client waits for them.</summary>
    private const int Workers = 3;

    /// <summary>A preview is no longer waited for once this many were asked for after it.</summary>
    private const int Passed = 2;

    /// <summary>
    /// How many previews, spread over the film, are made once it has played a while: those of its
    /// chapters where there are some (<see cref="ChapterPictures"/>).
    /// </summary>
    private const int Ahead = 30;

    /// <summary>
    /// How far a playback gets first, in previews: a player that starts, or a client that only
    /// asked how it would play, has the host to itself.
    /// </summary>
    private const int Settled = 2;

    /// <summary>Asked for in order from the first on, this many are a client loading them all.</summary>
    private const int InOrder = 10;

    /// <summary>How many are made for such a client.</summary>
    private const int AtMost = 60;

    /// <summary>Fetches or decodes in a row that fail before the file is given up for a while.</summary>
    private const int Tries = 3;

    /// <summary>The pictures two versions are compared by, and how alike each pair has to be.</summary>
    private const int Compared = 6;
    private const double Alike = 0.9;
    private const int GreyWidth = 32;
    private const int GreyHeight = 18;

    /// <summary>How long a client has to stay on a spot before its preview is made.</summary>
    private static readonly TimeSpan Dwell = TimeSpan.FromMilliseconds(60);

    /// <summary>After this a preview from close by is good enough.</summary>
    private static readonly TimeSpan Patience = TimeSpan.FromMilliseconds(250);
    private static readonly TimeSpan GiveUp = TimeSpan.FromSeconds(12);

    private static readonly TimeSpan Rest = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan WaitForAll = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan AheadPause = TimeSpan.FromMilliseconds(500);

    /// <summary>
    /// How long a host that takes no connection is left alone. Debrid nodes shut out an address
    /// that asks too much, its playback too, and more attempts could prolong that.
    /// </summary>
    private static readonly TimeSpan ShutOut = TimeSpan.FromMinutes(30);

    /// <summary>Between two previews made in the background: playback comes first.</summary>
    private static readonly TimeSpan FillPause = TimeSpan.FromSeconds(2);

    /// <summary>For a client that vanishes without a stop: it reports its playback every ten seconds or so.</summary>
    private static readonly TimeSpan PlaysFor = TimeSpan.FromSeconds(45);
    // A header and two pieces: it plays. The longest seen took 23 s.
    private const int StartPieces = 3;
    private static readonly TimeSpan StartsFor = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan FillRest = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan Forget = TimeSpan.FromHours(2);

    private readonly IHttpClientFactory _http = http;
    private readonly KeptBytes _kept = kept;
    private readonly IMediaEncoder _encoder = encoder;
    private readonly ILogger _log = log;
    private readonly ConcurrentDictionary<(Guid User, Guid Title), (Guid Row, DateTime Until)> _rows = new();
    private readonly ConcurrentDictionary<Guid, Film> _streams = new();
    private readonly ConcurrentDictionary<Guid, Uri> _links = new();
    private readonly ConcurrentDictionary<string, Host> _hosts = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The playbacks that wait for their first pieces, by ffmpeg's output.</summary>
    private readonly ConcurrentDictionary<string, Start> _starts = new(StringComparer.Ordinal);

    /// <summary>ffmpeg runs at once, for all streams together.</summary>
    private readonly SemaphoreSlim _decoding = new(3, 3);

    /// <summary>
    /// ffmpeg starts for a stream's playback or a jump: previews nobody asked for wait until its
    /// player has something to show. They share the line, and a heavy film needs all of it then.
    /// </summary>
    /// <param name="output">ffmpeg's output, which names the playback.</param>
    public void StreamStarts(string output)
    {
        var start = new Start();
        _starts[output] = start;
        // One that is given up never gets that far.
        _ = Task.Run(async () =>
        {
            await Task.Delay(StartsFor).ConfigureAwait(false);
            if (_starts.TryRemove(new KeyValuePair<string, Start>(output, start)))
                GoOn();
        });
    }

    /// <summary>The player got a piece of the stream.</summary>
    public void PieceServed(string output)
    {
        if (
            _starts.TryGetValue(output, out var start)
            && Interlocked.Increment(ref start.Served) >= StartPieces
            && _starts.TryRemove(new KeyValuePair<string, Start>(output, start))
        )
            GoOn();
    }

    private void GoOn()
    {
        foreach (var film in _streams.Values)
            film.GoOn();
    }

    private sealed class Start
    {
        public int Served;
    }

    /// <summary>Connects for the previews, not to a host that did not answer lately.</summary>
    public async ValueTask<Stream> ConnectAsync(SocketsHttpConnectionContext context, CancellationToken ct)
    {
        var name = context.DnsEndPoint.Host;
        var host = _hosts.GetOrAdd(name, _ => new Host());
        if (host.QuietUntil > DateTime.UtcNow)
            throw new HttpRequestException("left alone");
        _log.LogDebug("Previews: new connection to {Host}", name);
        try
        {
            return await StreamHosts.ConnectAsync(context, ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // One that says no is up, or back soon: only silence is a door that was shut.
            var silent =
                ex is OperationCanceledException or TimeoutException
                || ex is SocketException { SocketErrorCode: SocketError.TimedOut };
            host.QuietUntil = DateTime.UtcNow + (silent ? ShutOut : Rest);
            host.Said = null;
            _log.LogDebug("Previews: {Host} takes no connection: {Error}", name, ex.GetType().Name);
            throw;
        }
    }

    /// <summary>What all streams of a host share: their turns, and a pause it asked for.</summary>
    private sealed class Host
    {
        public SemaphoreSlim Turns { get; } = new(Connections, Connections);
        public DateTime QuietUntil { get; set; }

        /// <summary>Its answer when it asked for the pause; null when it took no connection.</summary>
        public HttpStatusCode? Said { get; set; }
        public bool AskedForPause => Said is not null && QuietUntil > DateTime.UtcNow;
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        sessions.Value.PlaybackStart += OnStart;
        sessions.Value.PlaybackProgress += OnProgress;
        sessions.Value.PlaybackStopped += OnStopped;
        library.Value.ItemRemoved += OnRemoved;
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        sessions.Value.PlaybackStart -= OnStart;
        sessions.Value.PlaybackProgress -= OnProgress;
        sessions.Value.PlaybackStopped -= OnStopped;
        library.Value.ItemRemoved -= OnRemoved;
        return Task.CompletedTask;
    }

    private void OnStart(object? sender, PlaybackProgressEventArgs e) =>
        Aside(e.MediaSourceId, e.Item, e.Users.FirstOrDefault(), (stream, _) => stream.Start(PlaceOf(e)));

    private void OnStopped(object? sender, PlaybackStopEventArgs e) =>
        Aside(e.MediaSourceId, e.Item, e.Users.FirstOrDefault(), (stream, _) => stream.Stop());

    private void OnProgress(object? sender, PlaybackProgressEventArgs e)
    {
        // Jellyfin counts on by itself every second between two reports of the client.
        if (!e.IsAutomated)
            Aside(e.MediaSourceId, e.Item, e.Users.FirstOrDefault(), (stream, count) => stream.Plays(PlaceOf(e), count));
    }

    private static int PlaceOf(PlaybackProgressEventArgs e) =>
        (int)((e.PlaybackPositionTicks ?? 0) / TimeSpan.TicksPerMillisecond / IntervalMs);

    private void OnRemoved(object? sender, ItemChangeEventArgs e)
    {
        foreach (var (key, known) in _rows)
        {
            if (key.Title == e.Item.Id || known.Row == e.Item.Id)
                _rows.TryRemove(key, out _);
        }
        _links.TryRemove(e.Item.Id, out _);
        if (_streams.TryRemove(e.Item.Id, out var stream))
            stream.Close();
    }

    /// <summary>
    /// The stream row behind an item a client plays: a title's first stream goes by the title's own
    /// id, and its source keeps the row's as the tag (VersionList). Which one that is depends on
    /// the user, and on a stream that did not start (StreamFailover).
    /// </summary>
    public BaseItem? RowOf(BaseItem item, User? user = null)
    {
        if (!item.Path.IsGelatoUri() || item is not Video video)
            return item;
        var key = (UserId(user), item.Id);
        // Opening a title syncs its streams, which can replace the row found before.
        if (
            _rows.TryGetValue(key, out var known)
            && known.Until > DateTime.UtcNow
            && library.Value.GetItemById(known.Row) is { } same
        )
            return same;
        var own = item.Id.ToString("N", CultureInfo.InvariantCulture);
        var tag = sources.Value
            .GetStaticMediaSources(video, false, user)
            .FirstOrDefault(s => s.Id == own)
            ?.ETag;
        if (!Guid.TryParse(tag, out var row) || row == item.Id)
            return null;
        _rows[key] = (row, DateTime.UtcNow.AddMinutes(10));
        return library.Value.GetItemById(row);
    }

    private Guid UserId(User? user) =>
        user?.Id ?? request.ReadRequest(ctx => ctx.TryGetUserId(out var id) ? id : Guid.Empty, Guid.Empty);

    /// <summary>The stream's link, also while a probe has the row point at a temporary file that holds it.</summary>
    private Uri? LinkOf(BaseItem item)
    {
        if (StreamLinks.AsHttpUri(item.Path) is { } link)
            return _links[item.Id] = link;
        return item.IsStreamRow() ? _links.GetValueOrDefault(item.Id) ?? InFile(item.Path) : null;

        static Uri? InFile(string? path)
        {
            try
            {
                return path?.EndsWith(".strm", StringComparison.Ordinal) == true
                    ? StreamLinks.AsHttpUri(File.ReadAllText(path).Trim())
                    : null;
            }
            catch (IOException)
            {
                return null;
            }
        }
    }

    /// <summary>
    /// The previews of every version a title has, by the ids its media sources go by.
    /// </summary>
    /// <remarks>
    /// From the rows there are, not from the source list: building that one syncs the streams, and
    /// a title without any was looked up at the addon twice per visit.
    /// </remarks>
    public IEnumerable<(Guid Source, TrickplayInfo Info)> Listed(Video title, IReadOnlyList<Video> rows)
    {
        if (!library.Value.GetLibraryOptions(title).EnableTrickplayImageExtraction)
            yield break;

        var user = UserId(null);
        var first = true;
        foreach (
            var row in rows
                .Where(v =>
                    user == Guid.Empty || (v.GelatoData<List<Guid>>("userIds")?.Contains(user) ?? false)
                )
                .OrderBy(v => VersionOrder.IsShortClip(v, title))
                .ThenBy(v => v.GelatoData<int?>("index") ?? int.MaxValue)
        )
        {
            if (DescribeIn(row, title) is { } info)
            {
                yield return (row.Id, info);
                // The first one goes by the title's own id.
                if (first)
                    yield return (title.Id, info);
            }
            first = false;
        }
    }

    /// <summary>What a client is told about the stream's previews; null when it gets none.</summary>
    public TrickplayInfo? Describe(BaseItem item) =>
        library.Value.GetLibraryOptions(item).EnableTrickplayImageExtraction ? DescribeIn(item, null) : null;

    /// <summary>The same whether or not the library has them on.</summary>
    private TrickplayInfo? DescribeIn(BaseItem item, Video? title)
    {
        if (
            LinkOf(item) is not { } link
            || !item.IsGelatoPlaybackItem()
            || item.IsUncachedStream()
            || StreamLinks.IsOnStreamingServer(link.OriginalString)
        )
            return null;

        var ticks = item.RunTimeTicks;
        if (ticks is null or 0 && item is Video { PrimaryVersionId: { } primary })
            ticks = (title ?? library.Value.GetItemById(primary))?.RunTimeTicks;
        if (ticks is null or 0)
            return null;

        var ms = ticks.Value / TimeSpan.TicksPerMillisecond;
        return new TrickplayInfo
        {
            ItemId = item.Id,
            Width = Width,
            Height = Height,
            TileWidth = 1,
            TileHeight = 1,
            Interval = IntervalMs,
            ThumbnailCount = (int)Math.Max(1, (ms + IntervalMs - 1) / IntervalMs),
            Bandwidth = 8000,
        };
    }

    /// <summary>The file of a preview, made now when there is none; null when it cannot be.</summary>
    public async Task<string?> GetAsync(BaseItem item, int index)
    {
        if (item is not Video row || Describe(row) is not { } info || index < 0 || index >= info.ThumbnailCount)
            return null;

        var stream = Of(row, info);
        var watch = Stopwatch.StartNew();
        // Ended only for one that had to be made, and that somebody stayed for.
        var timing = timings.Start(TimedOperation.Preview);
        var device = request.ReadRequest(ctx => ctx.User.FindFirst("Jellyfin-DeviceId")?.Value, null) ?? "";
        var asker = stream.AskerOf(device);
        var all =
            request.ReadRequest(ctx => ctx.User.FindFirst("Jellyfin-Client")?.Value, null)?.Contains("Roku") == true
            && stream.LoadsAll(asker, index);
        if (File.Exists(stream.FileOf(index)))
        {
            _log.LogDebug("Preview {Index}: there already", index);
            return Itself(stream.FileOf(index));
        }

        var turn = asker.Arrive();
        if (all)
        {
            // Roku loads the whole film's when it starts, one by one next to its playback, and
            // never again: it gets one per stretch, made at the pace of the ones made ahead.
            var stretch = Math.Max(1, info.ThumbnailCount / AtMost);
            await stream.Want(index / stretch * stretch, info.ThumbnailCount, WaitForAll).ConfigureAwait(false);
            return Closest(stretch * 2);
        }

        // A spot someone only passes on the way is not worth a download. Neither are those of an
        // app that loads them all at once (Wholphin), its video in the same queue: it asks again
        // for the ones it shows.
        for (var waited = 0; waited < Dwell.TotalMilliseconds && asker.AskedSince(turn) == 0; waited += 20)
            await Task.Delay(20).ConfigureAwait(false);
        if (asker.AskedSince(turn) > 0)
            return Closest(12);

        var made = stream.Ask(asker, index, info.ThumbnailCount);
        // Browsers ask for six files at a time: while someone drags along the bar, each spot they
        // passed that is still answered here keeps the one they are on now waiting.
        while (!made.IsCompleted && watch.Elapsed < GiveUp)
        {
            var passed = asker.AskedSince(turn) >= Passed;
            var near =
                passed || watch.Elapsed > Patience ? stream.Near(index, 12) : null;
            if (near is not null || passed)
            {
                _log.LogDebug(
                    "Preview {Index}: {Result} after {Ms} ms",
                    index,
                    near is null ? "passed by" : "one from close by",
                    watch.ElapsedMilliseconds
                );
                if (near is not null)
                    timing.Done();
                return Instead(near);
            }
            await Task.WhenAny(made, Task.Delay(40)).ConfigureAwait(false);
        }

        var ok = made.IsCompletedSuccessfully && made.Result;
        if (ok)
            timing.Done();
        else if (made.IsCompleted)
            timing.Failed();
        else
            timing.TimedOut();
        _log.LogDebug("Preview {Index}: {Result} after {Ms} ms", index, ok ? "made" : "none", watch.ElapsedMilliseconds);
        return ok ? Itself(stream.FileOf(index)) : Closest(12);

        // The one asked for can be there by now: made ahead, or for another device.
        string? Closest(int within) =>
            File.Exists(stream.FileOf(index)) ? Itself(stream.FileOf(index)) : Instead(stream.Near(index, within));
    }

    /// <summary>The preview that was asked for: going over the same spot again takes no request.</summary>
    private string Itself(string made)
    {
        request.ReadRequest(ctx => ctx.Response.Headers.CacheControl = "private, max-age=600", default);
        return made;
    }

    /// <summary>A preview from close by: not one to keep for the spot that was asked for.</summary>
    private string? Instead(string? near)
    {
        request.ReadRequest(ctx => ctx.Response.Headers.CacheControl = "no-store", default);
        return near;
    }

    /// <summary>The index of a source's file, when it was read already.</summary>
    public PictureIndex? IndexOf(MediaSourceInfo source) =>
        Guid.TryParse(source.ETag, out var row) && _streams.TryGetValue(row, out var stream) ? stream.Index : null;

    /// <summary>
    /// The index of a source's file, when it has one that is read in time. Opens the file: only for
    /// the source that plays, not for each one an answer lists.
    /// </summary>
    public async Task<PictureIndex?> IndexOfAsync(MediaSourceInfo source, TimeSpan wait)
    {
        if (
            !Guid.TryParse(source.ETag, out var id)
            || library.Value.GetItemById(id) is not Video row
            || !row.IsStreamRow()
            || DescribeIn(row, null) is not { } info
        )
            return null;
        try
        {
            return await Of(row, info).ReadIndexAsync().WaitAsync(wait).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Slow, or not readable: the playback goes on without.
            return null;
        }
    }

    /// <summary>
    /// A subtitle out of a stream's file as a file of its own, when the index of the stream lists its lines and
    /// they are few; null otherwise.
    /// </summary>
    /// <param name="stream">The number ffmpeg has for the subtitle.</param>
    public async Task<string?> SubtitleAsync(MediaSourceInfo source, int stream)
    {
        if (
            !Guid.TryParse(source.ETag, out var id)
            || library.Value.GetItemById(id) is not Video row
            || !row.IsStreamRow()
            || DescribeIn(row, null) is not { } info
        )
            return null;
        try
        {
            return await Of(row, info).SubtitleAsync(stream).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            log.LogDebug("Subtitle {Stream}: not read by the index: {Error}", stream, ex.GetType().Name);
            return null;
        }
    }

    /// <summary>
    /// Opens a stream's file before a client asks for a preview: its title's page is open, or it is
    /// about to play.
    /// </summary>
    /// <param name="source">The source; its tag names the row, whatever id it goes by.</param>
    public void Prepare(MediaSourceInfo source, User user, BaseItem title, bool plays)
    {
        if (!Guid.TryParse(source.ETag, out var row))
            return;
        // For as long as it may play, as a playback keeps to the stream it moved on to.
        if (plays && Guid.TryParse(source.Id, out var id) && id == title.Id)
            _rows[(user.Id, id)] = (row, DateTime.UtcNow.AddHours(12));
        Aside(source.ETag, title, user, (stream, _) => stream.Open(), always: true);
    }

    /// <summary>
    /// Starts to read a stream's film where ffmpeg will begin; null when its index does not say.
    /// </summary>
    /// <param name="second">Where it is told to; null for the beginning.</param>
    /// <param name="start">Where what is kept of the file's start ends.</param>
    public ReadAhead? AheadOf(MediaSourceInfo source, double? second, long start) =>
        Guid.TryParse(source.ETag, out var row) && _streams.TryGetValue(row, out var stream)
            ? stream.AheadOf(second, start, source.Bitrate ?? 0)
            : null;

    /// <summary>Names the file a source plays, for what is kept of it; null when that is not known.</summary>
    public string? FileOf(MediaSourceInfo source) =>
        Guid.TryParse(source.ETag, out var id) && library.Value.GetItemById(id) is Video row
            ? PreviewFiles.FileOf(row)
            : null;

    /// <summary>
    /// Does something with a source's stream and its number of previews, when it gets any: not in
    /// the caller's context, and never in its way.
    /// </summary>
    /// <param name="always">
    /// Also in a library without previews: what is read of the file makes its playback start sooner.
    /// </param>
    private void Aside(string? sourceId, BaseItem? title, User? user, Action<Film, int> act, bool always = false)
    {
        using (ExecutionContext.SuppressFlow())
            _ = Task.Run(() =>
            {
                try
                {
                    var item = Guid.TryParse(sourceId, out var id) ? library.Value.GetItemById(id) : title;
                    item = item is null ? null : RowOf(item, user);
                    if (item is Video row && (always ? DescribeIn(row, null) : Describe(row)) is { } info)
                        act(Of(row, info), info.ThumbnailCount);
                }
                catch (Exception ex)
                {
                    _log.LogDebug("Previews: not prepared: {Error}", ex.GetType().Name);
                }
            });
    }

    private Film Of(Video row, TrickplayInfo info)
    {
        var folder = files.FolderOf(row);
        if (_streams.TryGetValue(row.Id, out var known))
        {
            if (known.Folder == folder)
            {
                known.Used = DateTime.UtcNow;
                known.Runtime = info.ThumbnailCount * (IntervalMs / 1000d);
                known.Relink(LinkOf(row)!);
                return known;
            }
            // Another file under the same id.
            if (_streams.TryRemove(row.Id, out var other))
                other.Close();
        }

        // An index is some hundred KB in memory: gone with the evening it was used in.
        foreach (var (id, stream) in _streams)
        {
            if (DateTime.UtcNow - stream.Used > Forget)
                _streams.TryRemove(id, out _);
        }

        return _streams.GetOrAdd(
            row.Id,
            _ => new Film(
                this,
                LinkOf(row)!,
                () => SmallerVersions(row),
                () => chapters.GetChapters(row.Id),
                folder,
                PreviewFiles.FileOf(row),
                row.GelatoData<long?>("videoSize") ?? 0,
                info.ThumbnailCount * (IntervalMs / 1000d)
            )
        );
    }

    /// <summary>
    /// The links of the title's lighter versions, the smallest first. One with the same cut
    /// shows the same pictures, for a fraction of the download.
    /// </summary>
    private List<Uri> SmallerVersions(BaseItem item)
    {
        if (
            item is not Video { PrimaryVersionId: { } primary }
            || library.Value.GetItemById(primary) is not Video title
        )
            return [];
        var size = SizeOf(item) is > 0 and { } known ? known : long.MaxValue;
        // A link is its user's: only versions everyone who has this one has too.
        var users = item.GelatoData<List<Guid>>("userIds") ?? [];
        return
        [
            .. sources
                .Value.GetStaticMediaSources(title, false)
                .Select(s => Guid.TryParse(s.ETag, out var id) ? library.Value.GetItemById(id) : null)
                .OfType<BaseItem>()
                .Where(v =>
                    v.Id != item.Id
                    && !users.Except(v.GelatoData<List<Guid>>("userIds") ?? []).Any()
                    && SizeOf(v) is > 300_000_000 and { } other
                    && other < size / 2
                    && !v.IsUncachedStream()
                    && !StreamLinks.IsOnStreamingServer(v.Path)
                )
                .OrderBy(SizeOf)
                .Select(v => StreamLinks.AsHttpUri(v.Path))
                .OfType<Uri>()
                .Take(4),
        ];

        // Only RemuxDB fills a row's size: for a file it does not know, what the addon says.
        static long? SizeOf(BaseItem row) => row.Size is > 0 ? row.Size : row.GelatoData<long?>("videoSize");
    }

    /// <summary>A device that asks for a stream's previews: two that watch it do not push each other aside.</summary>
    private sealed class Asker
    {
        private int _turn;

        /// <summary>What it waits for, the last one first: where the finger is now.</summary>
        public List<int> Asked { get; } = [];
        public long Served { get; set; }

        /// <summary>How far it asked in order from the first preview on; -1 when it did not.</summary>
        public int Reached { get; set; } = -1;
        public int Run { get; set; }

        public int Arrive() => Interlocked.Increment(ref _turn);

        public int AskedSince(int turn) => Volatile.Read(ref _turn) - turn;
    }

    /// <summary>One stream: its open link, its index and the previews still to make.</summary>
    private sealed class Film(
        InstantTrickplay owner,
        Uri link,
        Func<List<Uri>> smaller,
        Func<IReadOnlyList<ChapterInfo>> chapters,
        string folder,
        string? file,
        long said,
        double runtime
    )
    {
        public DateTime Used { get; set; } = DateTime.UtcNow;
        public string Folder => folder;

        /// <summary>In seconds, as far as known: the title's until the stream was probed.</summary>
        public double Runtime { get; set; } = runtime;

        /// <summary>
        /// The addon has another link to the same file now. What is open stays so: the new one is
        /// asked once the address behind the old one no longer answers.
        /// </summary>
        public void Relink(Uri to)
        {
            lock (_lock)
            {
                if (_link == to)
                    return;
                _link = to;
                _own?.Link = to;
                _failed = null;
            }
        }

        private Uri _link = link;

        /// <summary>The index of the stream's own file, not of a lighter version.</summary>
        public PictureIndex? Index => _own?.Index;

        /// <summary><see cref="Index"/>, read now if it was not.</summary>
        public async Task<PictureIndex?> ReadIndexAsync()
        {
            if (_own is null)
                await OpenAsync().ConfigureAwait(false);
            return _own?.Index;
        }

        private readonly ConcurrentDictionary<int, Lazy<Task<string?>>> _subtitles = new();

        /// <summary>Read once, for everyone who asks: a player that waits asks again meanwhile.</summary>
        public async Task<string?> SubtitleAsync(int stream)
        {
            var path = Path.Combine(folder, string.Create(CultureInfo.InvariantCulture, $"subtitle-{stream}"));
            foreach (var kind in (string[])[".srt", ".ass"])
                if (File.Exists(path + kind))
                    return path + kind;
            var reading = _subtitles.GetOrAdd(stream, _ => new Lazy<Task<string?>>(() => ReadSubtitleAsync(stream, path)));
            try
            {
                return await reading.Value.ConfigureAwait(false);
            }
            finally
            {
                _subtitles.TryRemove(new KeyValuePair<int, Lazy<Task<string?>>>(stream, reading));
            }
        }

        private async Task<string?> ReadSubtitleAsync(int stream, string path)
        {
            if (
                await ReadIndexAsync().ConfigureAwait(false) is not MatroskaIndex index
                || _own is not { } own
                || !index.Subtitles.TryGetValue(stream, out var subtitle)
            )
                return null;
            var watch = Stopwatch.StartNew();
            // As many at once as the host is asked for anyway.
            var lines = await Task.WhenAll(subtitle.Lines.Select(l => LineAsync(own, l))).ConfigureAwait(false);
            path += subtitle.Ass ? ".ass" : ".srt";
            Directory.CreateDirectory(folder);
            var temp = $"{path}.{Guid.NewGuid():N}.tmp";
            await File.WriteAllTextAsync(temp, subtitle.Write(lines, index.Tick)).ConfigureAwait(false);
            File.Move(temp, path, true);
            owner._log.LogDebug(
                "Subtitle {Stream}: {Lines} lines read by the index in {Ms} ms",
                stream,
                lines.Length,
                watch.ElapsedMilliseconds
            );
            return path;
        }

        private async Task<(byte[] Text, long? Lasts)> LineAsync(Source own, EmbeddedSubtitle.Line line)
        {
            var bytes = await FetchAsync(own, line.Position, EmbeddedSubtitle.Usual).ConfigureAwait(false);
            var read = MatroskaIndex.LineIn(bytes, out var end);
            if (read is null && end > bytes.Length)
                read = MatroskaIndex.LineIn(await FetchAsync(own, line.Position, (int)end).ConfigureAwait(false), out _);
            // One that is missing would go unnoticed: then the whole file is read for it, as before.
            return read ?? throw new InvalidDataException("no line where the index says");
        }

        public ReadAhead? AheadOf(double? second, long start, int bitrate)
        {
            if (_own is not { Index: MatroskaIndex index, Size: > 0 } own)
                return null;
            // ffmpeg goes back three frames for a video whose pictures are out of order.
            var to = second - (3 / 23d);
            var from = second is null ? start : index.Pictures.LastOrDefault(p => p.Second <= to).Position;
            // Some seconds of it: there for the first pieces, and it asks for the rest meanwhile.
            var count = Math.Min(Math.Clamp(bitrate / 8L * 4, 4 << 20, 40 << 20), own.Size - from);
            return from < start || count <= 0 ? null : new ReadAhead(owner._http.CreateClient(StreamHosts.ClientName), own.Uri, from, (int)count);
        }

        private readonly Lock _lock = new();
        private readonly Dictionary<string, Asker> _askers = [];
        private readonly LinkedList<int> _ahead = [];
        private readonly Dictionary<int, TaskCompletionSource<bool>> _made = [];
        private readonly HashSet<int> _busy = [];
        private DateTime _lastAsked;
        private int _filled = 32;

        private readonly SemaphoreSlim _opening = new(1, 1);
        private Source? _open;
        private Source? _own;
        private int _failures;
        private bool _worthLighter;
        private bool _looked;
        private long? _failed;
        private Task _lighter = Task.CompletedTask;
        private volatile bool _closed;
        private bool _filling;
        private bool _full;
        // Some moments have no picture that can be read: filled in once, not on every round.
        private readonly HashSet<int> _tried = [];
        private int _place;
        private DateTime _played;
        private int? _started;

        /// <summary>A file pictures are taken from: the addon's link, the one behind it, its index.</summary>
        private sealed class Source(Uri link, Uri uri, PictureIndex? index)
        {
            /// <summary>What was read of the file for its index, and how large all of it is.</summary>
            public List<(long From, byte[] Bytes)> Read { get; init; } = [];
            public long Size { get; init; }
            public Uri Link { get; set; } = link;
            public Uri Uri { get; set; } = uri;
            public PictureIndex? Index => index;
            public int Usual { get; set; } = 256 * 1024;
        }

        public string FileOf(int index) =>
            PreviewFiles.PathOf(folder, index);

        public string? Near(int index, int within)
        {
            for (var off = 1; off <= within; off++)
            {
                if (File.Exists(FileOf(index - off)))
                    return FileOf(index - off);
                if (File.Exists(FileOf(index + off)))
                    return FileOf(index + off);
            }
            return null;
        }

        public Asker AskerOf(string device)
        {
            lock (_lock)
            {
                if (!_askers.TryGetValue(device, out var asker))
                    _askers[device] = asker = new Asker();
                return asker;
            }
        }

        /// <summary>
        /// Whether a client is loading all previews: it asks for one after the other from the first
        /// on, a little out of order when it sends several at once.
        /// </summary>
        public bool LoadsAll(Asker asker, int index)
        {
            lock (_lock)
            {
                if (index == 0)
                    (asker.Reached, asker.Run) = (0, 1);
                else if (asker.Reached >= 0 && Math.Abs(index - asker.Reached) <= InOrder)
                    (asker.Reached, asker.Run) = (Math.Max(asker.Reached, index), asker.Run + 1);
                else
                    (asker.Reached, asker.Run) = (-1, 0);
                // Skipping some on the way or going back, it is somebody dragging.
                return asker.Run >= InOrder
                    && asker.Run <= asker.Reached + 1
                    && asker.Run * 5 >= asker.Reached * 4;
            }
        }

        /// <summary>Waits for a preview that is made when its turn among the ones made ahead comes.</summary>
        public async Task Want(int index, int count, TimeSpan wait)
        {
            Task<bool>? made;
            lock (_lock)
            {
                AddAhead(index, count, false);
                made = File.Exists(FileOf(index)) ? null : _made.GetValueOrDefault(index)?.Task;
            }
            Pump();
            if (made is not null)
                await Task.WhenAny(made, Task.Delay(wait)).ConfigureAwait(false);
        }

        public Task<bool> Ask(Asker asker, int index, int count)
        {
            Task<bool> made;
            lock (_lock)
            {
                _lastAsked = DateTime.UtcNow;
                if (!_made.TryGetValue(index, out var known))
                    _made[index] = known = New();
                made = known.Task;
                if (!_busy.Contains(index))
                {
                    asker.Asked.Remove(index);
                    asker.Asked.Add(index);
                }
                // Passed long ago: only after what is wanted now.
                while (asker.Asked.Count > Workers)
                {
                    _ahead.Remove(asker.Asked[0]);
                    _ahead.AddLast(asker.Asked[0]);
                    asker.Asked.RemoveAt(0);
                }
                foreach (var next in new[] { index + 3, index - 2, index + 2, index - 1, index + 1 })
                    AddAhead(next, count, true);
            }
            Pump();
            FindLighter();
            return made;
        }

        /// <summary>Reads the file's index, so the first preview does not wait for it.</summary>
        public void Open() =>
            _ = Task.Run(async () =>
            {
                try
                {
                    await OpenAsync().ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    owner._log.LogDebug("Previews: not opened: {Error}", ex.GetType().Name);
                }
            });

        /// <summary>Makes what waited for a playback to start.</summary>
        public void GoOn() => Pump();

        public void Start(int place)
        {
            lock (_lock)
                _started = place;
        }

        /// <summary>
        /// Says the stream plays. Once it has for a while, previews spread over it are made, and
        /// with the setting all the others while it goes on.
        /// </summary>
        public void Plays(int place, int count)
        {
            bool spread;
            lock (_lock)
            {
                _started ??= place;
                if (Math.Abs(place - _started.Value) < Settled)
                    return;
                spread = _filled > 1;
            }
            if (spread)
            {
                var (even, others) = Spread(count);
                lock (_lock)
                {
                    // Coarse first, then the gaps halved, so any moment soon has one close by.
                    while (_filled > 1)
                    {
                        _filled /= 2;
                        for (var i = 0; i <= Ahead; i += _filled)
                            AddAhead(even[i], count, false);
                    }
                    foreach (var index in others)
                        AddAhead(index, count, false);
                }
            }
            Pump();
            FindLighter();
            if (GelatoPlugin.Instance!.Configuration.FillPreviews)
                Fill(place, count);
        }

        /// <summary>
        /// The moments spread over the film, each moved to the chapter next to it, and the chapters
        /// that are left: half the films then get a picture for each for one more request at most.
        /// </summary>
        private (int[] Even, IEnumerable<int> Others) Spread(int count)
        {
            var left = chapters()
                .Select(c => Math.Min(ChapterPictures.IndexOf(c.StartPositionTicks), count - 1))
                .ToHashSet();
            var even = new int[Ahead + 1];
            for (var i = 0; i <= Ahead; i++)
            {
                even[i] = (int)((long)i * (count - 1) / Ahead);
                var at = even[i];
                var near = left.Count == 0 ? -1 : left.MinBy(c => Math.Abs(c - at));
                if (near >= 0 && Math.Abs(near - at) <= (count - 1) / Ahead / 2)
                {
                    even[i] = near;
                    left.Remove(near);
                }
            }
            return (even, left.Order().Take(AtMost - even.Length));
        }

        /// <summary>
        /// The playback ended: no more of what was made for it. Somebody else who plays the stream
        /// has it go on with their next report.
        /// </summary>
        public void Stop()
        {
            lock (_lock)
            {
                _started = null;
                _played = default;
                DropAhead();
            }
        }

        /// <summary>The stream is gone from the library, and its previews with it: no more of them.</summary>
        public void Close()
        {
            _closed = true;
            lock (_lock)
                DropAhead();
        }

        private void Fill(int place, int count)
        {
            lock (_lock)
            {
                _place = place;
                _played = DateTime.UtcNow;
                if (_filling || _full)
                    return;
                _filling = true;
            }
            _ = Task.Run(() => FillAsync(count));
        }

        private async Task FillAsync(int count)
        {
            var failed = 0;
            var made = 0;
            try
            {
                await OpenAsync().ConfigureAwait(false);
                // From the lighter version, when there is one: that is most of the download.
                await _lighter.ConfigureAwait(false);
                while (!_closed)
                {
                    Task<bool>? next = null;
                    lock (_lock)
                    {
                        if (
                            DateTime.UtcNow - _played > PlaysFor
                            || !GelatoPlugin.Instance!.Configuration.FillPreviews
                        )
                            break;
                        // Only once nobody waits for one. What comes next first, then the start.
                        if (_askers.Values.All(a => a.Asked.Count == 0) && _ahead.Count == 0 && _busy.Count == 0)
                        {
                            var missing = Enumerable
                                .Range(0, count)
                                .Select(i => (i + _place) % count)
                                .FirstOrDefault(i => !_tried.Contains(i) && !File.Exists(FileOf(i)), -1);
                            if (missing < 0)
                            {
                                _full = true;
                                break;
                            }
                            _tried.Add(missing);
                            // Made before, and its file deleted since.
                            _made.Remove(missing);
                            AddAhead(missing, count, false);
                            next = _made.GetValueOrDefault(missing)?.Task;
                        }
                    }
                    if (next is not null)
                    {
                        Pump();
                        var ok = await next.ConfigureAwait(false);
                        failed = ok ? 0 : failed + 1;
                        made += ok ? 1 : 0;
                        if (failed == 5)
                            throw new HttpRequestException("five in a row");
                    }
                    await Task.Delay(FillPause).ConfigureAwait(false);
                }
            }
            catch (Exception ex)
            {
                owner._log.LogDebug("Previews: not filled: {Error}", ex.GetType().Name);
                // The next report of the playback would start it again at once.
                await Task.Delay(FillRest).ConfigureAwait(false);
            }
            owner._log.LogDebug("Previews: {Count} filled in during playback", made);
            lock (_lock)
                _filling = false;
        }

        private static TaskCompletionSource<bool> New() =>
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        private void AddAhead(int index, int count, bool first)
        {
            if (index < 0 || index >= count || _made.ContainsKey(index) || File.Exists(FileOf(index)))
                return;
            _made[index] = New();
            if (first)
                _ahead.AddFirst(index);
            else
                _ahead.AddLast(index);
        }

        private void Pump()
        {
            lock (_lock)
            {
                while (true)
                {
                    int index;
                    // Next to one someone looks at, its neighbours are likely next.
                    var scrubbing = DateTime.UtcNow - _lastAsked < TimeSpan.FromSeconds(5);
                    // The one served longest ago first.
                    var asker = _askers.Values.Where(a => a.Asked.Count > 0).MinBy(a => a.Served);
                    var asked = asker is not null;
                    if (asker is not null && _busy.Count < Workers)
                    {
                        asker.Served = Stopwatch.GetTimestamp();
                        index = asker.Asked[^1];
                        asker.Asked.RemoveAt(asker.Asked.Count - 1);
                        _ahead.Remove(index);
                    }
                    else if (!asked && owner._starts.IsEmpty && _ahead.First is { } first && _busy.Count < (scrubbing ? 2 : 1))
                    {
                        index = first.Value;
                        _ahead.RemoveFirst();
                    }
                    else
                        return;
                    if (_busy.Contains(index))
                        continue;
                    if (File.Exists(FileOf(index)))
                    {
                        if (_made.TryGetValue(index, out var there))
                            there.TrySetResult(true);
                        continue;
                    }
                    _busy.Add(index);
                    _ = Task.Run(() => RunAsync(index, !asked, !asked && !scrubbing));
                }
            }
        }

        private async Task RunAsync(int index, bool ahead, bool slowly)
        {
            var ok = false;
            try
            {
                ok = await MakeAsync(index, ahead).ConfigureAwait(false);
                if (ok)
                    Volatile.Write(ref _failures, 0);
                if (slowly)
                    await Task.Delay(AheadPause).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                // No message: it can hold the link, and that the debrid key.
                owner._log.LogDebug(
                    "Preview {Index} failed: {Error} {Status}",
                    index,
                    ex.GetType().Name,
                    (ex as HttpRequestException)?.StatusCode
                );
                CountFailure();
            }
            lock (_lock)
            {
                _busy.Remove(index);
                // Asked for again, one that failed gets another try.
                if (ok ? _made.TryGetValue(index, out var made) : _made.Remove(index, out made))
                    made!.TrySetResult(ok);
            }
            Pump();
        }

        /// <summary>
        /// Some failures in a row: back from a lighter version to the stream itself, or no more of
        /// it for a while. A host that turns requests away gets no queue of them.
        /// </summary>
        private void CountFailure()
        {
            lock (_lock)
            {
                if (_open is null || ++_failures < Tries)
                    return;
                _failures = 0;
                if (_open != _own)
                {
                    _open = _own;
                    return;
                }
                _open = _own = null;
                _failed = Stopwatch.GetTimestamp();
                DropAhead();
            }
        }

        private async Task<bool> MakeAsync(int index, bool ahead)
        {
            var second = index * (IntervalMs / 1000d);
            var source = await OpenAsync().ConfigureAwait(false);
            var film = source.Index;
            var watch = Stopwatch.StartNew();
            // Without an index ffmpeg would have to open the file anew for every picture.
            if (film is null)
                return false;
            var (picture, fetched) = await PictureAsync(source, film, film.Closest(second), false, ahead)
                .ConfigureAwait(false);
            if (picture is not { Length: > 0 } || _closed)
                return false;

            Directory.CreateDirectory(folder);
            var temp = Path.Combine(folder, Guid.NewGuid().ToString("N") + ".tmp");
            await File.WriteAllBytesAsync(temp, picture).ConfigureAwait(false);
            File.Move(temp, FileOf(index), true);
            owner._log.LogDebug(
                "Preview {Index} made in {Ms} ms, {Fetched} of them the download",
                index,
                watch.ElapsedMilliseconds,
                fetched
            );
            return true;
        }

        /// <summary>One full picture of a file: as a preview, or as the small grey one two files are compared by.</summary>
        private async Task<(byte[]? Picture, long Fetched)> PictureAsync(
            Source source,
            PictureIndex film,
            PictureIndex.Picture at,
            bool grey,
            bool ahead
        )
        {
            var watch = Stopwatch.StartNew();
            var bytes = await FetchAsync(source, film.From(at), (int?)film.EndOf(at, []) ?? source.Usual).ConfigureAwait(false);
            var end = film.EndOf(at, bytes) + film.After;
            if (end > bytes.Length && end < 12 * 1024 * 1024)
                bytes =
                [
                    .. bytes,
                    .. await FetchAsync(source, film.From(at) + bytes.Length, (int)end - bytes.Length).ConfigureAwait(false),
                ];
            if (end is { } size)
            {
                // The next one asks for about what this one took.
                source.Usual = (int)Math.Clamp(Math.Max(size * 5 / 4, source.Usual * 0.9), 64 * 1024, 3 * 1024 * 1024);
                if (size < bytes.Length)
                    bytes = bytes[..(int)size];
            }
            var fetched = watch.ElapsedMilliseconds;
            string[] skip = film.After > 0 ? [] : ["-skip_frame", "nokey"];
            var picture = await DecodeAsync(
                    ["-f", film.Format, "-probesize", "32", "-analyzeduration", "0", .. skip, "-i", "pipe:0"],
                    film.Wrap(at, bytes),
                    film.Hdr,
                    grey,
                    ahead
                )
                .ConfigureAwait(false);
            return (picture, fetched);
        }

        /// <summary>
        /// Whether two files show the same film cut the same way. Their length alone does not say
        /// so: pictures both have at the same moment, spread over the film, have to look alike.
        /// </summary>
        private async Task<bool> SameCutAsync(Source one, PictureIndex a, Source other, PictureIndex b)
        {
            // Encoders put a full picture on a hard cut, so two files share many moments.
            var shared = a.Pictures
                .Select(p => (One: p, Other: b.Closest(p.Second)))
                .Where(p => Math.Abs(p.One.Second - p.Other.Second) < 0.06)
                .ToList();
            if (shared.Count < Compared * 2)
            {
                owner._log.LogDebug("Previews: only {Count} moments to compare", shared.Count);
                return false;
            }

            var likeness = new List<double>();
            for (var i = 0; i < Compared * 2 && likeness.Count < Compared; i++)
            {
                // The middles of even parts first, then their edges for the ones that were flat.
                var part = i < Compared ? i + 0.5 : i - Compared + 0.95;
                var (first, second) = shared[(int)(part / Compared * (shared.Count - 1))];
                await NoStartAsync().ConfigureAwait(false);
                var pictures = await Task.WhenAll(
                        PictureAsync(one, a, first, true, true),
                        PictureAsync(other, b, second, true, true)
                    )
                    .ConfigureAwait(false);
                if (Likeness(pictures[0].Picture, pictures[1].Picture) is not { } alike)
                    continue;
                likeness.Add(alike);
                if (alike < Alike)
                    break;
            }
            owner._log.LogDebug(
                "Previews: pictures compared: {Likeness}",
                string.Join(' ', likeness.Select(l => l.ToString("F2", CultureInfo.InvariantCulture)))
            );
            return likeness.Count == Compared && likeness.All(l => l >= Alike);
        }

        /// <summary>
        /// How alike two small grey pictures are, 1 for the same, whatever their brightness (HDR
        /// next to SDR). Null when one is flat, a black one say, which is like any other.
        /// </summary>
        private static double? Likeness(byte[]? a, byte[]? b)
        {
            const int size = GreyWidth * GreyHeight;
            if (a?.Length != size || b?.Length != size)
                return null;
            // Without the rows at the top and bottom, where black bars are.
            var from = GreyWidth * (GreyHeight / 6);
            var x = a[from..^from].Select(v => (double)v).ToArray();
            var y = b[from..^from].Select(v => (double)v).ToArray();
            double mx = x.Average(), my = y.Average(), xy = 0, xx = 0, yy = 0;
            for (var i = 0; i < x.Length; i++)
            {
                xy += (x[i] - mx) * (y[i] - my);
                xx += (x[i] - mx) * (x[i] - mx);
                yy += (y[i] - my) * (y[i] - my);
            }
            return xx / x.Length < 25 || yy / y.Length < 25 ? null : xy / Math.Sqrt(xx * yy);
        }

        private void DropAhead()
        {
            foreach (var index in _ahead)
                if (_made.Remove(index, out var never))
                    never.TrySetResult(false);
            _ahead.Clear();
            _filled = 32;
        }

        private async Task<Source> OpenAsync()
        {
            if (_open is { } open)
                return open;
            await _opening.WaitAsync().ConfigureAwait(false);
            var resting = false;
            try
            {
                if (_open is { } done)
                    return done;
                // It just failed: a host that turns requests away is left alone for a while.
                if (_failed is { } failed && Stopwatch.GetElapsedTime(failed) < Rest)
                {
                    resting = true;
                    throw new HttpRequestException("did not open");
                }
                Source own;
                try
                {
                    own = await ReadAsync(_link, file).ConfigureAwait(false);
                }
                catch (Exception ex) when (IsWorthRetry(ex))
                {
                    own = await ReadAsync(_link, file).ConfigureAwait(false);
                }
                // A debrid service answers with a short clip while it does not have the file.
                if (own.Index is { Seconds: > 0 } read && read.Seconds < Runtime / 2)
                    throw new HttpRequestException("too short");
                if (file is not null && own is { Index: not null, Size: > 0 })
                {
                    foreach (var (from, bytes) in own.Read)
                        owner._kept.Keep(file, own.Size, from, bytes);
                    owner._kept.Trim();
                }
                own.Read.Clear();
                lock (_lock)
                {
                    own.Link = _link;
                    _open = _own = own;
                    _failed = null;
                }
                // Meanwhile this one serves: a lighter one takes over once it is found.
                FindLighter(false);
                return own;
            }
            catch
            {
                // Not by an attempt during the rest: a playback makes one with every report, and it
                // would never end.
                if (!resting)
                    _failed = Stopwatch.GetTimestamp();
                lock (_lock)
                    DropAhead();
                throw;
            }
            finally
            {
                _opening.Release();
            }
        }

        /// <summary>
        /// Looks for a lighter version once the pictures are worth it: a client asked for one, or
        /// the stream plays. It opens several files, too much for a page someone only looks at.
        /// </summary>
        private void FindLighter(bool worth = true)
        {
            lock (_lock)
            {
                _worthLighter |= worth;
                if (!_worthLighter || _own is not { } own || _looked)
                    return;
                _looked = true;
                _lighter = Task.Run(() => FindLighterAsync(own));
            }
        }

        /// <summary>Waits while a stream starts: comparing versions is work nobody asked for.</summary>
        private async Task NoStartAsync()
        {
            while (!_closed && !owner._starts.IsEmpty)
                await Task.Delay(250).ConfigureAwait(false);
        }

        private async Task FindLighterAsync(Source own)
        {
            // Without its index there are no pictures to compare, so nothing to be sure by.
            if (own.Index is not { Seconds: > 0 } index)
                return;
            try
            {
                foreach (var other in smaller())
                {
                    try
                    {
                        await NoStartAsync().ConfigureAwait(false);
                        var source = await ReadAsync(other).ConfigureAwait(false);
                        // Another cut runs longer or shorter, mostly.
                        var off = Math.Abs((source.Index?.Seconds ?? 0) - index.Seconds);
                        owner._log.LogDebug("Previews: a lighter version is {Off:F1} s off", off);
                        if (source.Index is null || off > 1.5)
                            continue;
                        // What the addon says about its size can be wrong.
                        if (own.Size > 0 && source.Size >= own.Size)
                        {
                            owner._log.LogDebug("Previews: a lighter version is not lighter");
                            continue;
                        }
                        if (!await SameCutAsync(own, index, source, source.Index).ConfigureAwait(false))
                            continue;
                        owner._log.LogDebug("Previews: the lighter version is the same cut, used from here on");
                        lock (_lock)
                        {
                            if (_open == own)
                                _open = source;
                        }
                        return;
                    }
                    catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException)
                    {
                        owner._log.LogDebug("Previews: a lighter version does not open");
                        // The next one is likely on the host that just asked for a pause.
                        if (!IsWorthRetry(ex))
                            await Task.Delay(Rest).ConfigureAwait(false);
                    }
                }
            }
            catch (Exception ex)
            {
                owner._log.LogDebug("Previews: no lighter version: {Error}", ex.GetType().Name);
            }
        }

        /// <param name="keptAs">The file's name, to take what is kept of it.</param>
        private async Task<Source> ReadAsync(Uri from, string? keptAs = null)
        {
            var watch = Stopwatch.StartNew();
            var uri = from;
            var size = keptAs is null ? 0 : owner._kept.SizeOf(keptAs) ?? 0;
            var read = new List<(long From, byte[] Bytes)>();
            var end = Task.CompletedTask;
            var head = PartAsync(0, keptAs is null ? 256 * 1024 : KeptBytes.Head);
            // Most films have their index at the end: asked for together with the start, not after it.
            if (keptAs is not null && size == 0 && said > KeptBytes.Head + KeptBytes.Tail)
                end = EndAsync(said - KeptBytes.Tail);
            var index = await PictureIndex.ReadAsync(await head.ConfigureAwait(false), PartAsync).ConfigureAwait(false);
            await end.ConfigureAwait(false);
            owner._log.LogDebug(
                "Previews: opened a stream in {Ms} ms, {Count} full pictures indexed",
                watch.ElapsedMilliseconds,
                index?.Pictures.Length ?? 0
            );
            return new Source(from, uri, index) { Read = read, Size = size };

            async Task EndAsync(long at)
            {
                try
                {
                    var (bytes, _, whole) = await RangeAsync(from, at, KeptBytes.Tail).ConfigureAwait(false);
                    // Not what the addon said: where it is in the file is not known to be right.
                    if (whole == said)
                    {
                        lock (read)
                            read.Add((at, bytes));
                    }
                }
                catch (Exception ex) when (ex is HttpRequestException or IOException or OperationCanceledException)
                {
                    // Read after the start then.
                }
            }

            async Task<byte[]> PartAsync(long at, int count)
            {
                var bytes = keptAs is null ? null : owner._kept.Read(keptAs, at, count);
                if (bytes is not null)
                    return bytes;
                if (at > 0 && size == said)
                    await end.ConfigureAwait(false);
                lock (read)
                {
                    foreach (var part in read)
                    {
                        // The end of the file ends the read too.
                        var to = Math.Min(at + count, size);
                        if (part.From <= at && at < to && part.From + part.Bytes.Length >= to)
                            return part.Bytes[(int)(at - part.From)..(int)(to - part.From)];
                    }
                }
                // What little follows an index at the end, ffmpeg asks for too.
                var rest = size - at - count;
                var all = keptAs is not null && rest is > 0 and < KeptBytes.Tail ? count + (int)rest : count;
                (bytes, uri, size) = await RangeAsync(uri, at, all).ConfigureAwait(false);
                if (keptAs is not null)
                {
                    lock (read)
                        read.Add((at, bytes));
                }
                return bytes.Length > count ? bytes[..count] : bytes;
            }
        }

        /// <summary>
        /// Whether to ask the addon's link once more: not after a host asked for a pause, as the
        /// link can lead back to it, over a connection that is open.
        /// </summary>
        private bool IsWorthRetry(Exception ex, Uri? at = null)
        {
            if (at is not null && owner._hosts.TryGetValue(at.IdnHost, out var host) && host.AskedForPause)
                return false;
            return ex is HttpRequestException { StatusCode: var status }
                ? status is not (HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable)
                : ex is OperationCanceledException;
        }

        private async Task<byte[]> FetchAsync(Source source, long at, int count)
        {
            try
            {
                (var bytes, source.Uri, _) = await RangeAsync(source.Uri, at, count).ConfigureAwait(false);
                return bytes;
            }
            catch (Exception ex) when (IsWorthRetry(ex, source.Uri))
            {
                // The link behind the addon's one runs out after a while: asked for anew.
                (var bytes, source.Uri, _) = await RangeAsync(source.Link, at, count).ConfigureAwait(false);
                return bytes;
            }
        }

        private async Task<(byte[] Bytes, Uri Final, long Size)> RangeAsync(Uri uri, long at, int count)
        {
            var host = owner._hosts.GetOrAdd(uri.IdnHost, _ => new Host());
            // Waits for its turn here: in the client's own queue the time would count as the host's.
            await host.Turns.WaitAsync().ConfigureAwait(false);
            try
            {
                if (host.QuietUntil > DateTime.UtcNow)
                    throw new HttpRequestException("left alone", inner: null, host.Said);
                return await ReadRangeAsync(uri, at, count).ConfigureAwait(false);
            }
            finally
            {
                host.Turns.Release();
            }
        }

        private async Task<(byte[] Bytes, Uri Final, long Size)> ReadRangeAsync(Uri uri, long at, int count)
        {
            // A node of a debrid service that hangs is left soon: the next link is on another one.
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(4));
            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            request.Headers.Range = new RangeHeaderValue(at, at + count - 1);
            using var response = await owner
                ._http.CreateClient(ClientName)
                .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cts.Token)
                .ConfigureAwait(false);
            // A host that ignores the range would send the whole film.
            if (response.StatusCode is HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable)
            {
                var host = owner._hosts.GetOrAdd((response.RequestMessage?.RequestUri ?? uri).IdnHost, _ => new Host());
                host.QuietUntil = DateTime.UtcNow + Rest;
                host.Said = response.StatusCode;
            }
            if (response.StatusCode != HttpStatusCode.PartialContent)
                throw new HttpRequestException("no range", inner: null, response.StatusCode);
            if (response.Content.Headers.ContentLength is not { } length || length > count)
                throw new HttpRequestException("more than asked for");
            cts.CancelAfter(TimeSpan.FromSeconds(15));
            var bytes = await response.Content.ReadAsByteArrayAsync(cts.Token).ConfigureAwait(false);
            return (
                bytes,
                response.RequestMessage?.RequestUri ?? uri,
                response.Content.Headers.ContentRange?.Length ?? 0
            );
        }

        private async Task<byte[]?> DecodeAsync(string[] input, byte[] stdin, bool hdr, bool grey, bool ahead)
        {
            await owner._decoding.WaitAsync().ConfigureAwait(false);
            try
            {
                return await RunDecoderAsync(input, stdin, hdr, grey, ahead).ConfigureAwait(false);
            }
            finally
            {
                owner._decoding.Release();
            }
        }

        private async Task<byte[]?> RunDecoderAsync(string[] input, byte[] stdin, bool hdr, bool grey, bool ahead)
        {
            var filter =
                $"scale={Width}:{Height}:force_original_aspect_ratio=decrease:force_divisible_by=2"
                + (hdr ? ",tonemapx=tonemap=bt2390:desat=0:peak=100:t=bt709:m=bt709:p=bt709:format=yuv420p" : "")
                + $",pad={Width}:{Height}:(ow-iw)/2:(oh-ih)/2,"
                + (grey ? $"scale={GreyWidth}:{GreyHeight}:flags=area,format=gray" : "scale=out_range=pc,format=yuvj420p");
            string[] output = grey ? ["-f", "rawvideo"] : ["-q:v", "4", "-f", "image2pipe", "-c:v", "mjpeg"];
            using var process = new Process
            {
                StartInfo = new ProcessStartInfo(owner._encoder.EncoderPath)
                {
                    RedirectStandardInput = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                },
            };
            foreach (
                var a in (string[])
                    [
                        "-v", "error", "-threads", "4", .. input,
                        "-an", "-sn", "-dn", "-frames:v", "1", "-vf", filter,
                        .. output, "pipe:1",
                    ]
            )
                process.StartInfo.ArgumentList.Add(a);

            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(12));
            process.Start();
            try
            {
                if (ahead)
                {
                    try
                    {
                        process.PriorityClass = ProcessPriorityClass.BelowNormal;
                    }
                    catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
                    {
                        // Not allowed here: it runs like the others.
                    }
                }
                using var made = new MemoryStream();
                var reading = process.StandardOutput.BaseStream.CopyToAsync(made, cts.Token);
                var errors = process.StandardError.ReadToEndAsync(cts.Token);
                try
                {
                    await process.StandardInput.BaseStream.WriteAsync(stdin, cts.Token).ConfigureAwait(false);
                    process.StandardInput.Close();
                }
                catch (IOException)
                {
                    // It has its picture and wants no more.
                }
                await reading.ConfigureAwait(false);
                var said = await errors.ConfigureAwait(false);
                await process.WaitForExitAsync(cts.Token).ConfigureAwait(false);
                if (made.Length == 0)
                    owner._log.LogDebug("Previews: ffmpeg made nothing: {Error}", said.Length > 300 ? said[..300] : said);
                return made.ToArray();
            }
            finally
            {
                if (!process.HasExited)
                    process.Kill();
            }
        }
    }
}
