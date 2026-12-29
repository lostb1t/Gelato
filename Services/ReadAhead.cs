using System.Net;
using System.Net.Http.Headers;

namespace Gelato.Services;

/// <summary>
/// The bytes of a film from where ffmpeg is about to start: asked for while it still opens the
/// file, and handed on as they come. Up to 40 MB, let go once they were read, or after a minute.
/// </summary>
public sealed class ReadAhead : IDisposable
{
    /// <summary>A node that hangs is left soon: the film's own link may lead to another.</summary>
    private static readonly TimeSpan Silence = TimeSpan.FromSeconds(4);

    private readonly CancellationTokenSource _ending = new(TimeSpan.FromSeconds(60));
    private readonly Lock _lock = new();
    private TaskCompletionSource _more = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private byte[]? _bytes;
    private int _count;
    private bool _done;

    /// <summary>The host turned the request away: a link that ran out, perhaps.</summary>
    public bool Refused { get; private set; }

    public long From { get; }
    public long End { get; }

    /// <param name="link">The film's own address, without the way to it when that is known.</param>
    public ReadAhead(HttpClient client, Uri link, long from, int count)
    {
        From = from;
        End = from + count;
        var bytes = _bytes = new byte[count];
        _ending.Token.Register(LetGo);
        using (ExecutionContext.SuppressFlow())
            _ = Task.Run(() => ReadAsync(client, link, bytes));
    }

    private async Task ReadAsync(HttpClient client, Uri link, byte[] bytes)
    {
        using var waits = CancellationTokenSource.CreateLinkedTokenSource(_ending.Token);
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, link);
            request.Headers.Range = new RangeHeaderValue(From, End - 1);
            waits.CancelAfter(Silence);
            using var response = await client
                .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, waits.Token)
                .ConfigureAwait(false);
            Refused = response.StatusCode != HttpStatusCode.PartialContent;
            if (Refused)
                return;
            var stream = await response.Content.ReadAsStreamAsync(waits.Token).ConfigureAwait(false);
            await using (stream.ConfigureAwait(false))
            {
                for (var at = 0; at < bytes.Length;)
                {
                    waits.CancelAfter(Silence);
                    var read = await stream.ReadAsync(bytes.AsMemory(at), waits.Token).ConfigureAwait(false);
                    if (read == 0)
                        return;
                    at += read;
                    Say(read, false);
                }
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or OperationCanceledException)
        {
            // ffmpeg asks the host itself for what is missing.
        }
        finally
        {
            Say(0, true);
        }
    }

    private void Say(int read, bool done)
    {
        TaskCompletionSource more;
        lock (_lock)
        {
            _count += read;
            _done |= done;
            more = _more;
            _more = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        }
        more.TrySetResult();
    }

    private void LetGo()
    {
        lock (_lock)
            _bytes = null;
        Say(0, true);
    }

    /// <summary>The bytes there are from a position on, once there are some; none when no more come.</summary>
    public async Task<ReadOnlyMemory<byte>> NextAsync(long at, CancellationToken ct)
    {
        while (true)
        {
            Task more;
            lock (_lock)
            {
                if (_bytes is null || at < From)
                    return default;
                if (at < From + _count)
                    return _bytes.AsMemory((int)(at - From), (int)(From + _count - at));
                if (_done || at >= End)
                {
                    // Read to its end: ffmpeg goes on at the host, for the rest of the film.
                    _bytes = null;
                    return default;
                }
                more = _more.Task;
            }
            await more.WaitAsync(ct).ConfigureAwait(false);
        }
    }

    public void Dispose() => _ending.Cancel();
}
