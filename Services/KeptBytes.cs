using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using MediaBrowser.Common.Configuration;
using Microsoft.Extensions.Logging;

namespace Gelato.Services;

/// <summary>
/// Keeps the parts of a stream's file that ffmpeg reads at every start and every jump, its first
/// megabytes and its index, and gives them to it from here.
/// </summary>
/// <remarks>
/// ffmpeg asks a film's host about six times in a row before it reads the place it starts at: the
/// header, the end, the header again, the index. A debrid node took 0.7 s to answer each, and a
/// jump in an 82 GB film 8 s; with these parts from here it took 2 to 4.
/// ffmpeg asks an address on this machine only, behind a path nobody can guess, as the answer for
/// the film itself names its link. That part it reads from the host, as before.
/// </remarks>
public sealed class KeptBytes(IApplicationPaths paths, ILogger<KeptBytes> log) : IDisposable
{
    /// <summary>
    /// How much of the start is kept: ffmpeg reads up to there to know a file with 34 tracks, and it
    /// is what the first seconds of a light film take.
    /// </summary>
    public const int Head = 4 * 1024 * 1024;

    /// <summary>
    /// How much of the end is read at once: an index of 174 KB to 3.5 MB is there in most films, and
    /// ffmpeg reads the tags behind it.
    /// </summary>
    public const int Tail = 4 * 1024 * 1024;

    /// <summary>For all films together. Jellyfin deletes what was not used for 30 days.</summary>
    private const long AtMost = 2L * 1024 * 1024 * 1024;

    private static readonly TimeSpan OfferedFor = TimeSpan.FromDays(1);

    private readonly record struct Part(string File, long Size, long From, long Count)
    {
        public long End => From + Count;
    }

    private sealed record Offer(string Key, Uri Link, long Size, DateTime Since)
    {
        public volatile bool Asked;

        /// <summary>The film from where ffmpeg starts.</summary>
        public ReadAhead? Ahead { get; init; }
    }

    private readonly ConcurrentDictionary<string, Offer> _offers = new(StringComparer.Ordinal);

    // Films ffmpeg could not start with what is kept of them.
    private readonly ConcurrentDictionary<string, bool> _refused = new(StringComparer.Ordinal);
    private readonly Lock _lock = new();
    private readonly CancellationTokenSource _ending = new();
    private TcpListener? _listener;
    private bool _unreachable;

    private string Root => Path.Combine(paths.CachePath, "gelato", "streams");

    private string FolderOf(string key) => Path.Combine(Root, key);

    /// <summary>Keeps a part of a file.</summary>
    /// <param name="key">Names the file, whatever link it comes by.</param>
    /// <param name="size">How large the whole file is.</param>
    public void Keep(string key, long size, long from, byte[] bytes)
    {
        if (bytes.Length == 0 || _refused.ContainsKey(key))
            return;
        try
        {
            if (Read(key, from, bytes.Length) is not null)
                return;
            var folder = FolderOf(key);
            Directory.CreateDirectory(folder);
            var file = Path.Combine(folder, string.Create(CultureInfo.InvariantCulture, $"{size}-{from}"));
            var temp = $"{file}.{Guid.NewGuid():N}.tmp";
            try
            {
                File.WriteAllBytes(temp, bytes);
                File.Move(temp, file, true);
            }
            catch
            {
                File.Delete(temp);
                throw;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            log.LogDebug("Kept bytes: not written: {Error}", ex.GetType().Name);
        }
    }

    /// <summary>Bytes of a file, or null when they are not all kept.</summary>
    public byte[]? Read(string key, long from, int count)
    {
        try
        {
            foreach (var part in PartsOf(key))
            {
                // The end of the file ends the read too.
                var end = Math.Min(from + count, part.Size);
                if (part.From > from || part.End < end || end <= from)
                    continue;
                using var file = File.OpenRead(part.File);
                file.Position = from - part.From;
                var bytes = new byte[end - from];
                file.ReadExactly(bytes);
                return bytes;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Deleted meanwhile: read from the host again.
        }
        return null;
    }

    /// <summary>How large the file is, or null when nothing of it is kept.</summary>
    public long? SizeOf(string key) => PartsOf(key) is [var part, ..] ? part.Size : null;

    private List<Part> PartsOf(string key)
    {
        if (_refused.ContainsKey(key))
            return [];
        var folder = new DirectoryInfo(FolderOf(key));
        if (!folder.Exists)
            return [];
        var parts = new List<Part>();
        foreach (var file in folder.EnumerateFiles())
        {
            if (
                file.Name.Split('-') is [var size, var from]
                && long.TryParse(size, NumberStyles.None, CultureInfo.InvariantCulture, out var whole)
                && long.TryParse(from, NumberStyles.None, CultureInfo.InvariantCulture, out var at)
            )
                parts.Add(new Part(file.FullName, whole, at, file.Length));
        }
        // Another size is another file: none of them can be trusted.
        return parts.Select(p => p.Size).Distinct().Count() > 1 ? [] : parts;
    }

    /// <summary>
    /// The address ffmpeg opens in place of the link; null when nothing is kept of the file, or
    /// ffmpeg does not get to this one.
    /// </summary>
    /// <param name="ahead">Starts to read the film where ffmpeg will, given where the kept start ends.</param>
    public string? AddressFor(string key, Uri link, Func<long, ReadAhead?> ahead)
    {
        if (_unreachable || PartsOf(key) is not { Count: > 0 } parts)
            return null;
        // Without the start every open begins at the host anyway.
        if (parts.All(p => p.From > 0))
            return null;
        try
        {
            foreach (var part in parts)
                File.SetLastWriteTimeUtc(part.File, DateTime.UtcNow);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Only its age: it is deleted sooner.
        }

        if (Listen() is not { } port)
            return null;
        foreach (var (old, offer) in _offers)
        {
            if (DateTime.UtcNow - offer.Since > OfferedFor)
                Withdraw(old);
        }
        var start = 0L;
        while (Next(parts, start) is { } part)
            start = part.End;
        var token = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(24));
        _offers[token] = new Offer(key, link, parts[0].Size, DateTime.UtcNow) { Ahead = ahead(start) };
        return string.Create(CultureInfo.InvariantCulture, $"http://127.0.0.1:{port}/{token}");
    }

    /// <summary>The ffmpeg that was given an address has ended.</summary>
    public void Withdraw(string address)
    {
        if (_offers.TryRemove(TokenOf(address), out var offer))
            offer.Ahead?.Dispose();
    }

    private static string TokenOf(string address) => address[(address.LastIndexOf('/') + 1)..];

    /// <summary>False once the address was withdrawn: its ffmpeg was ended.</summary>
    public bool Offers(string address) => _offers.ContainsKey(TokenOf(address));

    /// <summary>Whether the host turned away who asked for the film itself.</summary>
    public bool Refused(string address) =>
        _offers.TryGetValue(TokenOf(address), out var offer) && offer.Ahead is { Refused: true };

    /// <summary>
    /// ffmpeg started at the film's host and not with an address from here: this file is read from
    /// its host from now on.
    /// </summary>
    public void Failed(string address)
    {
        if (!_offers.TryRemove(TokenOf(address), out var offer))
            return;
        offer.Ahead?.Dispose();
        if (!offer.Asked)
        {
            // An ffmpeg that runs on another machine.
            _unreachable = true;
            log.LogInformation("ffmpeg does not reach this server's own address: it opens streams at their host");
            return;
        }
        _refused[offer.Key] = true;
        log.LogDebug("Kept bytes: ffmpeg did not start with them, not used for this file any more");
        try
        {
            Directory.Delete(FolderOf(offer.Key), true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // In use: it goes with the ones not used for long.
        }
    }

    /// <summary>Deletes the files used longest ago while there are too many.</summary>
    public void Trim()
    {
        try
        {
            var root = new DirectoryInfo(Root);
            if (!root.Exists)
                return;
            var files = root.EnumerateFiles("*", SearchOption.AllDirectories).ToList();
            var total = files.Sum(f => f.Length);
            foreach (var file in files.OrderBy(f => f.LastWriteTimeUtc))
            {
                if (total <= AtMost)
                    return;
                total -= file.Length;
                file.Delete();
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            log.LogDebug("Kept bytes: not trimmed: {Error}", ex.GetType().Name);
        }
    }

    private int? Listen()
    {
        lock (_lock)
        {
            if (_ending.IsCancellationRequested)
                return null;
            if (_listener is null)
            {
                try
                {
                    var listener = new TcpListener(IPAddress.Loopback, 0);
                    listener.Start();
                    _listener = listener;
                }
                catch (SocketException ex)
                {
                    log.LogDebug("Kept bytes: no address to serve them at: {Error}", ex.SocketErrorCode);
                    _unreachable = true;
                    return null;
                }
                using (ExecutionContext.SuppressFlow())
                    _ = Task.Run(() => AcceptAsync(_listener));
            }
            return ((IPEndPoint)_listener.LocalEndpoint).Port;
        }
    }

    private async Task AcceptAsync(TcpListener listener)
    {
        while (!_ending.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await listener.AcceptTcpClientAsync(_ending.Token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException)
            {
                return;
            }
            catch (SocketException)
            {
                // That one was gone before it was taken, or there are too many open files.
                await Task.Delay(100).ConfigureAwait(false);
                continue;
            }
            _ = Task.Run(() => AnswerAsync(client));
        }
    }

    private async Task AnswerAsync(TcpClient client)
    {
        using (client)
        {
            try
            {
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(_ending.Token);
                cts.CancelAfter(TimeSpan.FromSeconds(10));
                var stream = client.GetStream();
                if (await RequestAsync(stream, cts.Token).ConfigureAwait(false) is not var (token, from))
                    return;
                if (!_offers.TryGetValue(token, out var offer))
                {
                    await SayAsync(stream, "404 Not Found", "Content-Length: 0", cts.Token).ConfigureAwait(false);
                    return;
                }
                offer.Asked = true;
                // A player that is paused has ffmpeg wait with what it read so far.
                cts.CancelAfter(TimeSpan.FromMinutes(10));
                await ServeAsync(stream, offer, from, cts.Token).ConfigureAwait(false);
            }
            catch (Exception ex)
                when (ex is IOException or OperationCanceledException or SocketException or UnauthorizedAccessException)
            {
                // It has what it needs, and jumps on.
            }
            catch (Exception ex)
            {
                log.LogWarning(ex, "Could not serve the start of a stream");
            }
        }
    }

    /// <summary>
    /// Sends what is kept from there on, or the way to the film. What is kept ends in the middle of
    /// the answer, and ffmpeg asks for the rest.
    /// </summary>
    private async Task ServeAsync(NetworkStream stream, Offer offer, long from, CancellationToken ct)
    {
        var parts = PartsOf(offer.Key);
        if (Next(parts, from) is not { } first)
        {
            if (offer.Ahead is { } ahead && from >= ahead.From && from < ahead.End)
            {
                var bytes = await ahead.NextAsync(from, ct).ConfigureAwait(false);
                if (bytes.Length > 0)
                {
                    await StartAsync(offer.Size).ConfigureAwait(false);
                    for (; bytes.Length > 0; bytes = await ahead.NextAsync(from, ct).ConfigureAwait(false))
                    {
                        await stream.WriteAsync(bytes, ct).ConfigureAwait(false);
                        from += bytes.Length;
                    }
                    return;
                }
            }
            log.LogDebug("Kept bytes: ffmpeg goes to the host for the film from {From} on, read ahead from {Ahead}", from, offer.Ahead?.From);
            await SayAsync(
                    stream,
                    "302 Found",
                    $"Location: {offer.Link.AbsoluteUri}\r\nContent-Length: 0",
                    ct
                )
                .ConfigureAwait(false);
            return;
        }

        await StartAsync(first.Size).ConfigureAwait(false);
        for (Part? part = first; part is { } p; part = Next(parts, from))
        {
            var file = File.OpenRead(p.File);
            await using (file.ConfigureAwait(false))
            {
                file.Position = from - p.From;
                await file.CopyToAsync(stream, ct).ConfigureAwait(false);
            }
            from = p.End;
        }

        ValueTask StartAsync(long size) =>
            SayAsync(
                stream,
                "206 Partial Content",
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"Content-Type: application/octet-stream\r\nAccept-Ranges: bytes\r\nContent-Range: bytes {from}-{size - 1}/{size}\r\nContent-Length: {size - from}"
                ),
                ct
            );
    }

    /// <summary>The part with a byte that reaches farthest.</summary>
    private static Part? Next(List<Part> parts, long at) =>
        parts.Where(p => p.From <= at && p.End > at).OrderByDescending(p => p.End).Cast<Part?>().FirstOrDefault();

    /// <summary>The path and the first byte a request asks for.</summary>
    private static async Task<(string Token, long From)?> RequestAsync(NetworkStream stream, CancellationToken ct)
    {
        var bytes = new byte[16 * 1024];
        var count = 0;
        while (bytes.AsSpan(0, count).IndexOf("\r\n\r\n"u8) < 0)
        {
            if (count == bytes.Length)
                return null;
            var read = await stream.ReadAsync(bytes.AsMemory(count), ct).ConfigureAwait(false);
            if (read == 0)
                return null;
            count += read;
        }

        var lines = Encoding.ASCII.GetString(bytes, 0, count).Split("\r\n");
        if (lines[0].Split(' ') is not ["GET", ['/', .. var token], _])
            return null;
        const string Range = "Range: bytes=";
        var range = lines.FirstOrDefault(l => l.StartsWith(Range, StringComparison.OrdinalIgnoreCase));
        var from = 0L;
        return
            range is not null
            && !long.TryParse(
                range[Range.Length..].Split('-')[0],
                NumberStyles.None,
                CultureInfo.InvariantCulture,
                out from
            )
            ? null
            : (token, from);
    }

    /// <summary>
    /// Every answer says that the connection ends: ffmpeg would ask for the next part on it, and
    /// takes the end it finds there for the file's.
    /// </summary>
    private static ValueTask SayAsync(NetworkStream stream, string status, string headers, CancellationToken ct) =>
        stream.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 {status}\r\n{headers}\r\nConnection: close\r\n\r\n"), ct);

    public void Dispose()
    {
        lock (_lock)
        {
            _ending.Cancel();
            _listener?.Dispose();
        }
    }
}
