using NolumiaScheduler.Infrastructure.Diagnostics;

namespace NolumiaScheduler.CoreTests.Diagnostics;

/// <summary>
/// Task #1148: freezes of a second or two when the window comes to the front must leave a log
/// line saying how long and what ran on the UI thread, and a healthy UI must leave none.
/// </summary>
[TestClass]
public class UiStallDetectorTests
{
    private sealed class RecordingLog : IAppLog
    {
        public List<(AppLogLevel Level, string Category, string Message)> Records { get; } = [];
        public void Write(AppLogLevel level, string category, string message, Exception? exception = null)
        {
            lock (Records) Records.Add((level, category, message));
        }
    }

    private long _ticks;
    private readonly List<Action> _queued = [];
    private readonly List<UiStall> _stalls = [];
    private UiStallDetector _detector = null!;

    [TestInitialize]
    public void Setup()
    {
        _ticks = 1_000;
        _queued.Clear();
        _stalls.Clear();
        _detector = new UiStallDetector(
            ping => { _queued.Add(ping); return true; },
            _stalls.Add,
            TimeSpan.FromMilliseconds(500),
            () => _ticks);
    }

    private void RunUiQueue()
    {
        var pending = _queued.ToArray();
        _queued.Clear();
        foreach (var ping in pending) ping();
    }

    [TestMethod]
    public void ResponsiveUi_ReportsNothing()
    {
        for (var i = 0; i < 50; i++)
        {
            _detector.Sample();
            _ticks += 100;
            RunUiQueue();
        }

        Assert.AreEqual(0, _stalls.Count);
    }

    [TestMethod]
    public void BlockedUi_ReportsOneStallWithItsLength_WhenItAnswers()
    {
        _detector.Sample();
        // The UI thread is busy for 1.8 s; the background timer keeps sampling meanwhile.
        for (var i = 0; i < 18; i++)
        {
            _ticks += 100;
            _detector.Sample();
        }
        Assert.AreEqual(0, _stalls.Count, "Reported only once the UI answers");
        Assert.AreEqual(1, _queued.Count, "No second ping while the first is waiting");

        RunUiQueue();

        Assert.AreEqual(1, _stalls.Count);
        Assert.AreEqual(TimeSpan.FromMilliseconds(1800), _stalls[0].Duration);
        Assert.AreEqual(1_000, _stalls[0].StartTicks);
    }

    [TestMethod]
    public void WaitUnderThreshold_IsNotAStall()
    {
        _detector.Sample();
        _ticks += 499;
        RunUiQueue();

        Assert.AreEqual(0, _stalls.Count);
    }

    [TestMethod]
    public void WaitAtThreshold_IsAStall()
    {
        _detector.Sample();
        _ticks += 500;
        RunUiQueue();

        Assert.AreEqual(1, _stalls.Count);
    }

    [TestMethod]
    public void AfterAStall_TheNextPingStartsFresh()
    {
        _detector.Sample();
        _ticks += 2_000;
        RunUiQueue();
        _detector.Sample();
        _ticks += 100;
        RunUiQueue();

        Assert.AreEqual(1, _stalls.Count);
    }

    [TestMethod]
    public void PingThatCouldNotBeQueued_IsNotCountedAsAStall()
    {
        var accept = false;
        var detector = new UiStallDetector(
            ping => { if (accept) _queued.Add(ping); return accept; },
            _stalls.Add, TimeSpan.FromMilliseconds(500), () => _ticks);

        detector.Sample();
        _ticks += 5_000;
        accept = true;
        detector.Sample();
        _ticks += 100;
        RunUiQueue();

        Assert.AreEqual(0, _stalls.Count);
    }

    [TestMethod]
    public void Describe_NamesTheWorkThatRanOnTheUiThreadDuringTheStall()
    {
        var trace = new OperationTrace(() => new RecordingLog(), () => _ticks);
        var ui = Environment.CurrentManagedThreadId;

        using (trace.Begin("before"))
            _ticks += 100;
        var start = _ticks;
        using (trace.Begin("server.build"))
            _ticks += 1_200;
        using (trace.Begin("server.cache-write"))
            _ticks += 300;

        var text = UiStallDetector.Describe(new UiStall(start, _ticks, ui), trace,
            new DateTimeOffset(2026, 12, 4, 3, 0, 0, TimeSpan.Zero));

        StringAssert.StartsWith(text, "UI thread was blocked for 1500 ms (");
        StringAssert.Contains(text, "server.build 1200 ms, server.cache-write 300 ms.");
        Assert.IsFalse(text.Contains("before"), text);
    }

    [TestMethod]
    public void Describe_IgnoresWorkOnOtherThreads_AndSaysWhenNothingTracedRan()
    {
        var trace = new OperationTrace(() => new RecordingLog(), () => _ticks);
        var start = _ticks;
        var worker = new Thread(() =>
        {
            using (trace.Begin("server.fetch"))
                Interlocked.Add(ref _ticks, 900);
        });
        worker.Start();
        worker.Join();

        var text = UiStallDetector.Describe(new UiStall(start, _ticks, Environment.CurrentManagedThreadId), trace,
            DateTimeOffset.UnixEpoch);

        StringAssert.Contains(text, "No traced work ran on the UI thread meanwhile.");
    }

    [TestMethod]
    public void Describe_MarksWorkStillRunning()
    {
        var trace = new OperationTrace(() => new RecordingLog(), () => _ticks);
        var start = _ticks;
        using var running = trace.Begin("view.load-month");
        _ticks += 700;

        var text = UiStallDetector.Describe(new UiStall(start, _ticks, Environment.CurrentManagedThreadId), trace,
            DateTimeOffset.UnixEpoch);

        StringAssert.Contains(text, "view.load-month 700 ms (still running)");
    }

    [TestMethod]
    public void Trace_LogsOnlyWorkSlowerThanTheThreshold()
    {
        var log = new RecordingLog();
        var trace = new OperationTrace(() => log, slowThreshold: TimeSpan.FromMilliseconds(30));

        trace.Time("fast", () => { });
        trace.Time("slow", () => Thread.Sleep(60));

        Assert.AreEqual(1, log.Records.Count);
        Assert.AreEqual(AppLogCategories.Performance, log.Records[0].Category);
        StringAssert.StartsWith(log.Records[0].Message, "Slow: slow took ");
    }

    [TestMethod]
    public void Trace_KeepsABoundedHistory()
    {
        var trace = new OperationTrace(() => new RecordingLog(), () => _ticks);
        for (var i = 0; i < 1_000; i++)
            trace.Time($"op{i}", () => _ticks++);

        var kept = trace.Overlapping(long.MinValue, long.MaxValue);

        Assert.IsTrue(kept.Count <= 128, $"{kept.Count} kept");
        Assert.AreEqual("op999", kept[^1].Name);
    }
}
