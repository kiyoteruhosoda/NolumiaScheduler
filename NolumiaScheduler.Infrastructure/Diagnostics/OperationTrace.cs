using System.Diagnostics;
using System.Globalization;

namespace NolumiaScheduler.Infrastructure.Diagnostics;

/// <summary>One timed piece of work: what it was, when it ran and on which thread.</summary>
/// <param name="StartTicks">Start, on the trace's millisecond tick source.</param>
/// <param name="EndTicks">End, on the same source; for work still running, the moment it was asked about.</param>
/// <param name="Finished">False while the work is still running.</param>
public readonly record struct TracedOperation(
    string Name, long StartTicks, long EndTicks, int ThreadId, bool Finished)
{
    public TimeSpan Duration => TimeSpan.FromMilliseconds(EndTicks - StartTicks);
}

/// <summary>
/// Times the app's heavy entry points (reading the server, rebuilding the copy, writing the cache,
/// redrawing the calendar, alarm checks) and keeps the last few so that a UI stall can be explained
/// after the fact: <see cref="UiStallDetector"/> only knows *that* the UI thread was blocked, this
/// knows *what* ran on it at the time.
/// <para>
/// Work slower than <see cref="SlowThreshold"/> is also logged on its own, so a slow step is
/// visible even when it did not run on the UI thread.
/// </para>
/// </summary>
public sealed class OperationTrace
{
    /// <summary>Kept finished operations; enough to cover several seconds of a busy UI thread.</summary>
    private const int Capacity = 128;

    public static readonly TimeSpan DefaultSlowThreshold = TimeSpan.FromMilliseconds(200);

    /// <summary>The process-wide trace, logging to <see cref="AppLog.Current"/>.</summary>
    public static OperationTrace Current { get; } = new(() => AppLog.Current);

    private readonly Func<IAppLog> _log;
    private readonly Func<long> _tickSource;
    private readonly object _gate = new();
    private readonly Queue<TracedOperation> _finished = new();
    private readonly Dictionary<long, TracedOperation> _running = [];
    private long _nextId;

    /// <param name="log">Where slow operations are written; resolved on each write.</param>
    /// <param name="tickSource">
    /// Monotonic millisecond counter shared with <see cref="UiStallDetector"/> so both can be
    /// compared. Defaults to <see cref="Environment.TickCount64"/>.
    /// </param>
    public OperationTrace(Func<IAppLog> log, Func<long>? tickSource = null, TimeSpan? slowThreshold = null)
    {
        _log = log;
        _tickSource = tickSource ?? (() => Environment.TickCount64);
        SlowThreshold = slowThreshold ?? DefaultSlowThreshold;
    }

    public TimeSpan SlowThreshold { get; }

    /// <summary>The tick source this trace stamps operations with.</summary>
    public long Now => _tickSource();

    /// <summary>Starts timing <paramref name="name"/>; dispose the result when the work ends.</summary>
    public Scope Begin(string name)
    {
        var started = new TracedOperation(name, _tickSource(), 0, Environment.CurrentManagedThreadId, Finished: false);
        long id;
        lock (_gate)
        {
            id = ++_nextId;
            _running[id] = started;
        }
        return new Scope(this, id, Stopwatch.GetTimestamp());
    }

    /// <summary>Runs <paramref name="work"/> under <see cref="Begin"/>.</summary>
    public T Time<T>(string name, Func<T> work)
    {
        using var _ = Begin(name);
        return work();
    }

    /// <summary>Runs <paramref name="work"/> under <see cref="Begin"/>.</summary>
    public void Time(string name, Action work)
    {
        using var _ = Begin(name);
        work();
    }

    private void End(long id, long startTimestamp)
    {
        var elapsed = Stopwatch.GetElapsedTime(startTimestamp);
        var now = _tickSource();
        TracedOperation done;
        lock (_gate)
        {
            if (!_running.Remove(id, out var started)) return;
            done = started with { EndTicks = now, Finished = true };
            _finished.Enqueue(done);
            while (_finished.Count > Capacity) _finished.Dequeue();
        }

        if (elapsed >= SlowThreshold)
        {
            _log().Info(AppLogCategories.Performance, string.Format(
                CultureInfo.InvariantCulture,
                "Slow: {0} took {1:0} ms (thread {2}).",
                done.Name, elapsed.TotalMilliseconds, done.ThreadId));
        }
    }

    /// <summary>
    /// Operations that ran at any point between <paramref name="fromTicks"/> and
    /// <paramref name="toTicks"/>, optionally only those on one thread, oldest first. Work still
    /// running is included and marked unfinished.
    /// </summary>
    public IReadOnlyList<TracedOperation> Overlapping(long fromTicks, long toTicks, int? threadId = null)
    {
        var now = _tickSource();
        lock (_gate)
        {
            return [.. _finished
                .Concat(_running.Values.Select(r => r with { EndTicks = now }))
                .Where(o => o.StartTicks < toTicks && o.EndTicks > fromTicks)
                .Where(o => threadId is null || o.ThreadId == threadId)
                .OrderBy(o => o.StartTicks)];
        }
    }

    /// <summary>Ends the timing when disposed. A default instance does nothing.</summary>
    public readonly struct Scope : IDisposable
    {
        private readonly OperationTrace? _owner;
        private readonly long _id;
        private readonly long _startTimestamp;

        internal Scope(OperationTrace owner, long id, long startTimestamp)
        {
            _owner = owner;
            _id = id;
            _startTimestamp = startTimestamp;
        }

        public void Dispose() => _owner?.End(_id, _startTimestamp);
    }
}
