using System.Diagnostics;
using Microsoft.AspNetCore.Http;

namespace Gelato.Services;

/// <summary>What is timed. The name goes into the report as it is given in <see cref="HealthReport"/>.</summary>
public enum TimedOperation
{
    Search,
    OpenMovie,
    OpenSeries,
    Streams,
    Playback,
    VideoStart,
    Jump,
    Preview,
    Probe,
    RemuxDb,
    Subtitles,
    CatalogImport,
}

/// <summary>A part of an operation.</summary>
public enum TimedPhase
{
    Library,
    Addon,
    Answer,
    Meta,
    Details,
    Import,
    Page,
    Hosts,
    Rows,
    RemuxDb,
    Save,
    Streams,
    Probe,
    NextStream,
    Segments,
    Index,
    Subtitles,
    Move,
}

public enum TimedResult
{
    Done,
    Failed,
    TimedOut,
}

/// <summary>What a stream lookup found.</summary>
/// <param name="Title">The movie or episode, to count each once. Never shown.</param>
/// <param name="Streams">The streams that became versions.</param>
/// <param name="Torrents">The ones left out because no streaming server is set.</param>
public sealed record StreamCounts(Guid Title, int Streams, int Torrents);

/// <summary>One operation that ended.</summary>
/// <param name="Waited">Whether somebody waited for it: an opened page, a search, a playback.</param>
/// <param name="At">When it ended, to put them in order.</param>
public sealed record Timed(
    bool Waited,
    TimedResult Result,
    long At,
    TimeSpan Total,
    IReadOnlyList<(TimedPhase Phase, TimeSpan Time)> Phases,
    StreamCounts? Streams
);

/// <summary>One kind of operation since the start, in milliseconds.</summary>
/// <param name="Median">Of the last ones, null when all of them failed.</param>
/// <param name="P95">What 95 of 100 took at most; of fewer than 20, the slowest.</param>
public sealed record TimingSummary(
    TimedOperation Operation,
    bool Waited,
    int Count,
    int? Median,
    int? P95,
    int Failed,
    int TimedOut
);

/// <summary>
/// How long Gelato's own work took, for the Status tab and its report. Only in memory: it starts
/// empty with the server, keeps the last ones of each operation and sends nothing anywhere.
/// </summary>
public sealed class Timings
{
    private const int Capacity = 100;

    private sealed class Kept
    {
        public readonly Queue<Timed> Last = new();
        public readonly int[] Counts = new int[Enum.GetValues<TimedResult>().Length];
    }

    private static readonly TimedOperation[] Operations = Enum.GetValues<TimedOperation>();

    // Two of each: what ran in the background does not push out what somebody waited for.
    private readonly Kept[] _kept = [.. Operations.SelectMany(_ => new[] { new Kept(), new Kept() })];

    private Kept Of(TimedOperation operation, bool waited) => _kept[((int)operation * 2) + (waited ? 0 : 1)];

    /// <summary>Starts the clock. What is never ended is not counted.</summary>
    public Timing Start(TimedOperation operation, bool waited = true) => new(this, operation, waited);

    internal void Add(TimedOperation operation, Timed timed)
    {
        var kept = Of(operation, timed.Waited);
        lock (kept)
        {
            kept.Counts[(int)timed.Result]++;
            if (kept.Last.Count == Capacity)
                kept.Last.Dequeue();
            kept.Last.Enqueue(timed);
        }
    }

    private static Timed[] Read(Kept kept)
    {
        lock (kept)
            return [.. kept.Last];
    }

    /// <summary>The ones kept of an operation, oldest first.</summary>
    public IReadOnlyList<Timed> Read(TimedOperation operation) =>
        [.. Read(Of(operation, true)).Concat(Read(Of(operation, false))).OrderBy(t => t.At)];

    /// <summary>The operations that happened, those somebody waited for first.</summary>
    public IReadOnlyList<TimingSummary> Summarize() =>
        [
            .. new[] { true, false }
                .SelectMany(waited => Operations.Select(o => Summarize(o, waited)))
                .Where(s => s.Count > 0),
        ];

    private TimingSummary Summarize(TimedOperation operation, bool waited)
    {
        var kept = Of(operation, waited);
        int[] counts;
        lock (kept)
            counts = [.. kept.Counts];
        // One that failed at once says nothing about how long it takes. One that ran into its limit
        // was waited for all that time.
        var times = Read(kept)
            .Where(t => t.Result != TimedResult.Failed)
            .Select(t => Milliseconds(t.Total))
            .Order()
            .ToArray();
        return new TimingSummary(
            operation,
            waited,
            counts.Sum(),
            times.Length == 0 ? null : times[times.Length / 2],
            times.Length == 0 ? null : times[((times.Length * 95) + 99) / 100 - 1],
            counts[(int)TimedResult.Failed],
            counts[(int)TimedResult.TimedOut]
        );
    }

    public static int Milliseconds(TimeSpan time) => (int)Math.Round(time.TotalMilliseconds);
}

/// <summary>
/// The clock of one operation under way. Its parts are measured one after the other, by one task at
/// a time.
/// </summary>
public sealed class Timing(Timings owner, TimedOperation operation, bool waited)
{
    private const string Key = "GelatoTiming";

    private readonly long _started = Stopwatch.GetTimestamp();
    private readonly List<(TimedPhase Phase, TimeSpan Time)> _phases = [];
    private long _marked = Stopwatch.GetTimestamp();
    private bool _inside;
    private int _ended;

    /// <summary>The clock the request carries, for the code that does a part of its work.</summary>
    public static Timing? Of(HttpContext ctx) => ctx.Items[Key] as Timing;

    public void CarryOn(HttpContext ctx) => ctx.Items[Key] = this;

    /// <summary>Counts the time since the last mark, or the start, to the phase that ends here.</summary>
    public void Mark(TimedPhase phase)
    {
        var now = Stopwatch.GetTimestamp();
        Count(phase, Stopwatch.GetElapsedTime(_marked, now));
        _marked = now;
    }

    /// <summary>
    /// Counts the time until the answer is disposed to the phase. A phase inside another one is the
    /// outer one's.
    /// </summary>
    public IDisposable? In(TimedPhase phase) => _inside ? null : new Scope(this, phase);

    /// <summary>What a phase took so far, in milliseconds.</summary>
    public int this[TimedPhase phase] =>
        Timings.Milliseconds(_phases.Find(p => p.Phase == phase).Time);

    public int ElapsedMilliseconds => Timings.Milliseconds(Stopwatch.GetElapsedTime(_started));

    public void Done(StreamCounts? streams = null) => End(TimedResult.Done, streams);

    public void Failed() => End(TimedResult.Failed);

    public void TimedOut() => End(TimedResult.TimedOut);

    /// <summary>Ends it by what it threw. One nobody waits for any more is not counted.</summary>
    public void Failed(Exception ex, CancellationToken ct = default)
    {
        if (ct.IsCancellationRequested)
            return;
        if (ex is OperationCanceledException or TimeoutException)
            TimedOut();
        else
            Failed();
    }

    private void End(TimedResult result, StreamCounts? streams = null)
    {
        var now = Stopwatch.GetTimestamp();
        if (Interlocked.Exchange(ref _ended, 1) == 0)
            owner.Add(
                operation,
                new Timed(waited, result, now, Stopwatch.GetElapsedTime(_started, now), [.. _phases], streams)
            );
    }

    private void Count(TimedPhase phase, TimeSpan time)
    {
        var at = _phases.FindIndex(p => p.Phase == phase);
        if (at < 0)
            _phases.Add((phase, time));
        else
            _phases[at] = (phase, _phases[at].Time + time);
    }

    private sealed class Scope : IDisposable
    {
        private readonly Timing _timing;
        private readonly TimedPhase _phase;
        private readonly long _from = Stopwatch.GetTimestamp();

        public Scope(Timing timing, TimedPhase phase)
        {
            (_timing, _phase) = (timing, phase);
            timing._inside = true;
        }

        public void Dispose()
        {
            _timing._inside = false;
            _timing.Count(_phase, Stopwatch.GetElapsedTime(_from));
        }
    }
}
