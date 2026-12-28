namespace Gelato.Services;

/// <summary>What one stream sync did and where its time went.</summary>
/// <param name="Title">The movie or episode.</param>
/// <param name="Waited">Whether a request waited for it: an opened page or a playback.</param>
/// <param name="Streams">The streams that became versions.</param>
/// <param name="Torrents">The ones left out because no streaming server is set.</param>
public sealed record StreamSync(
    Guid Title,
    bool Waited,
    int Streams,
    int Torrents,
    TimeSpan Addon,
    TimeSpan Hosts,
    TimeSpan Rows,
    TimeSpan RemuxDb,
    TimeSpan Save
)
{
    public TimeSpan Total => Addon + Hosts + Rows + RemuxDb + Save;
}

/// <summary>
/// The last stream syncs, for the Status tab. Only in memory: it starts empty with the server.
/// </summary>
public sealed class StreamSyncLog
{
    private const int Capacity = 100;

    private readonly Queue<StreamSync> _syncs = new(Capacity);
    private readonly Lock _lock = new();

    public void Add(StreamSync sync)
    {
        lock (_lock)
        {
            if (_syncs.Count == Capacity)
                _syncs.Dequeue();
            _syncs.Enqueue(sync);
        }
    }

    /// <summary>The syncs kept, oldest first.</summary>
    public StreamSync[] Read()
    {
        lock (_lock)
            return [.. _syncs];
    }
}
