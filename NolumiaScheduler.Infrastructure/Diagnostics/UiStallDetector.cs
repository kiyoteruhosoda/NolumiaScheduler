using System.Globalization;
using System.Text;

namespace NolumiaScheduler.Infrastructure.Diagnostics;

/// <summary>A stretch of time during which the UI thread did not answer.</summary>
/// <param name="StartTicks">When the unanswered ping was posted.</param>
/// <param name="EndTicks">When the UI thread finally ran it.</param>
/// <param name="UiThreadId">The thread that answered: the UI thread.</param>
public readonly record struct UiStall(long StartTicks, long EndTicks, int UiThreadId)
{
    public TimeSpan Duration => TimeSpan.FromMilliseconds(EndTicks - StartTicks);
}

/// <summary>
/// Finds short UI-thread stalls — the half-second to several-second freezes a user feels when
/// bringing the window to the front — that the once-a-minute <see cref="UiResponsivenessProbe"/>
/// is far too coarse to see.
/// <para>
/// A background timer calls <see cref="Sample"/> often (every 100 ms or so). Each call posts a tiny
/// ping to the UI thread unless one is already waiting. When the ping finally runs, the time it
/// waited is how long the UI thread was busy; if that is over the threshold the stall is reported,
/// once, with its start and end. The measured time can be short of the real stall by up to one
/// sampling interval (the stall may have begun just before the ping was posted), never longer.
/// </para>
/// <para>
/// Lives here rather than beside the dispatcher so it can be tested without a UI thread: the
/// caller supplies the enqueue and the tick source.
/// </para>
/// </summary>
public sealed class UiStallDetector
{
    public static readonly TimeSpan DefaultThreshold = TimeSpan.FromMilliseconds(500);

    private readonly Func<Action, bool> _enqueue;
    private readonly Func<long> _tickSource;
    private readonly Action<UiStall> _onStall;
    private readonly long _thresholdMs;

    private long _pingSentTicks;
    private int _pingPending;

    /// <param name="enqueue">Posts the ping to the UI thread; returns false when it could not be queued.</param>
    /// <param name="onStall">Called on the UI thread, right after a stall ended.</param>
    /// <param name="tickSource">
    /// Monotonic millisecond counter; must be the one <see cref="OperationTrace"/> uses so the
    /// stall can be matched with the work that caused it. Defaults to <see cref="Environment.TickCount64"/>.
    /// </param>
    public UiStallDetector(
        Func<Action, bool> enqueue,
        Action<UiStall> onStall,
        TimeSpan? threshold = null,
        Func<long>? tickSource = null)
    {
        _enqueue = enqueue;
        _onStall = onStall;
        _thresholdMs = (long)(threshold ?? DefaultThreshold).TotalMilliseconds;
        _tickSource = tickSource ?? (() => Environment.TickCount64);
    }

    /// <summary>Posts a ping unless the previous one is still waiting for the UI thread.</summary>
    public void Sample()
    {
        if (Interlocked.CompareExchange(ref _pingPending, 1, 0) != 0) return;

        // Written before the ping is posted, so the answer always reads this send time.
        Volatile.Write(ref _pingSentTicks, _tickSource());
        if (!_enqueue(Answer))
            Volatile.Write(ref _pingPending, 0);
    }

    private void Answer()
    {
        var now = _tickSource();
        var sent = Volatile.Read(ref _pingSentTicks);
        Volatile.Write(ref _pingPending, 0);

        if (now - sent >= _thresholdMs)
            _onStall(new UiStall(sent, now, Environment.CurrentManagedThreadId));
    }

    /// <summary>
    /// One log line for a stall: how long, when, and what the UI thread was running meanwhile
    /// (from <paramref name="trace"/>). Says so when nothing traced was running, which itself
    /// points away from the app's own heavy work (layout, paging back in after a long idle, …).
    /// </summary>
    public static string Describe(UiStall stall, OperationTrace trace, DateTimeOffset endedAt)
    {
        var startedAt = endedAt - stall.Duration;
        var text = new StringBuilder();
        text.Append(CultureInfo.InvariantCulture,
            $"UI thread was blocked for {stall.Duration.TotalMilliseconds:0} ms ({startedAt.ToLocalTime():HH:mm:ss.fff} - {endedAt.ToLocalTime():HH:mm:ss.fff}).");

        var during = trace.Overlapping(stall.StartTicks, stall.EndTicks, stall.UiThreadId);
        if (during.Count == 0)
        {
            text.Append(" No traced work ran on the UI thread meanwhile.");
            return text.ToString();
        }

        text.Append(" On the UI thread meanwhile: ");
        text.AppendJoin(", ", during.Select(o => string.Create(CultureInfo.InvariantCulture,
            $"{o.Name} {o.Duration.TotalMilliseconds:0} ms{(o.Finished ? "" : " (still running)")}")));
        text.Append('.');
        return text.ToString();
    }
}
