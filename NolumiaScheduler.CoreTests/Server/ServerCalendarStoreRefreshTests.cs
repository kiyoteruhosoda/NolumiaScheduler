using System.Collections.Concurrent;
using System.Net;
using NolumiaScheduler.Domain.Aggregates;
using NolumiaScheduler.Domain.ValueObjects;
using NolumiaScheduler.Infrastructure.Server;

namespace NolumiaScheduler.CoreTests.Server;

/// <summary>
/// Task #1148: a refresh compares by event id and version, converts only what changed, runs its heavy
/// part off the caller's thread and raises Changed only when something differs.
/// </summary>
[TestClass]
public class ServerCalendarStoreRefreshTests
{
    private string _dir = null!;
    private FakeSchedulerServer _server = null!;
    private FakeClock _clock = null!;

    private static readonly CalendarDto[] Calendars =
    [
        new(5, "EVENTS", "予定", "DEFAULT", 0, true, null, null, false, "WORK"),
        new(1, "WORKWEEK", "営業日", "DEFAULT", 1, false, ["MO", "TU", "WE", "TH", "FR"], null, false, "WORK"),
    ];

    private static readonly ImportedOccurrenceDto Outlook = new("imported:9:0", 9, "Outlook meeting", "Teams",
        new DateTimeOffset(2026, 11, 5, 5, 0, 0, TimeSpan.Zero), 30, false,
        Reminder: new AlarmDto(true, true, false, false, true));

    [TestInitialize]
    public void Setup()
    {
        _dir = Path.Combine(Path.GetTempPath(), $"nolumia-refresh-{Guid.NewGuid():N}");
        _clock = new FakeClock(new DateTimeOffset(2026, 10, 20, 0, 0, 0, TimeSpan.Zero));
        _server = new FakeSchedulerServer()
            .OnJson(HttpMethod.Get, "/api/calendars", Calendars)
            .OnJson(HttpMethod.Get, "/api/calendar/events", new[] { ServerEvents.Single(1), ServerEvents.Weekly(2) })
            .OnJson(HttpMethod.Get, "/api/calendars/days-off", new[] { new DayOffMarkDto("2026-11-03", "NATIONAL_HOLIDAY", 2, "文化の日", true) })
            .OnJson(HttpMethod.Get, "/api/calendars/imported-occurrences", new[] { Outlook });
    }

    [TestCleanup]
    public void Cleanup()
    {
        if (Directory.Exists(_dir)) Directory.Delete(_dir, recursive: true);
    }

    private ServerCalendarStore NewStore()
        => new(new SchedulerApiClient(new HttpClient(_server), new Uri("https://scheduler.example/"), new FixedToken()),
            Path.Combine(_dir, "server-cache.json"), _clock, "Asia/Tokyo");

    private static ServerRefreshResult Refresh(ServerCalendarStore store)
        => store.RefreshAsync(CancellationToken.None).GetAwaiter().GetResult();

    private static CalendarEvent Event(ServerCalendarStore store, string id)
        => store.Events.Single(e => e.Id.Value == id);

    [TestMethod]
    public void OneEventChanged_OnlyThatEventIsConvertedAgain()
    {
        var store = NewStore();
        Refresh(store);
        var meeting = Event(store, "1");
        var standup = Event(store, "2");
        var raised = 0;
        store.Changed += () => raised++;
        _server.OnJson(HttpMethod.Get, "/api/calendar/events",
            new[] { ServerEvents.Single(1), ServerEvents.Weekly(2, version: 5) with { Title = "Daily" } });

        var result = Refresh(store);

        Assert.AreEqual(1, raised);
        Assert.IsTrue(result.Changed);
        Assert.AreSame(meeting, Event(store, "1"), "Unchanged version: the previous app copy is kept");
        Assert.AreNotSame(standup, Event(store, "2"));
        Assert.AreEqual("Daily", Event(store, "2").Title.Value);
        Assert.AreEqual(1, result.Reused);
        Assert.AreEqual(1, result.Mapped, "Imported occurrences did not change, so they are not converted again");
    }

    [TestMethod]
    public void SameVersions_InAnotherOrder_IsNoChange()
    {
        var store = NewStore();
        Refresh(store);
        var raised = 0;
        store.Changed += () => raised++;
        _server.OnJson(HttpMethod.Get, "/api/calendar/events", new[] { ServerEvents.Weekly(2), ServerEvents.Single(1) });

        var result = Refresh(store);

        Assert.AreEqual(0, raised);
        Assert.IsFalse(result.Changed);
        Assert.AreEqual(0, result.Mapped);
    }

    [TestMethod]
    public void NoChange_StillTakesTheNewFetchTime()
    {
        var store = NewStore();
        Refresh(store);
        _clock.Advance(TimeSpan.FromMinutes(5));

        Refresh(store);

        Assert.AreEqual(_clock.GetUtcNow(), store.FetchedAt);
    }

    [TestMethod]
    public void UpdatedAtAlone_CountsAsAChange()
    {
        var store = NewStore();
        Refresh(store);
        _server.OnJson(HttpMethod.Get, "/api/calendar/events", new[]
        {
            ServerEvents.Single(1, "Renamed") with { UpdatedAt = new DateTimeOffset(2026, 10, 2, 0, 0, 0, TimeSpan.Zero) },
            ServerEvents.Weekly(2),
        });

        Assert.IsTrue(Refresh(store).Changed);
        Assert.AreEqual("Renamed", Event(store, "1").Title.Value);
    }

    [TestMethod]
    public void RemovedEvent_IsAChange_AndLeavesTheCopy()
    {
        var store = NewStore();
        Refresh(store);
        _server.OnJson(HttpMethod.Get, "/api/calendar/events", new[] { ServerEvents.Weekly(2) });

        var result = Refresh(store);

        Assert.IsTrue(result.Changed);
        Assert.AreEqual(1, result.Diff.RemovedEvents);
        Assert.IsNull(store.FindDto("1"));
        Assert.AreEqual(2, new ServerCalendarEventRepository(store).FindAll().Count);
    }

    [TestMethod]
    public void NewDayOff_RebuildsBusinessDays_WithoutConvertingEvents()
    {
        var store = NewStore();
        Refresh(store);
        var meeting = Event(store, "1");
        _server.OnJson(HttpMethod.Get, "/api/calendars/days-off", new[]
        {
            new DayOffMarkDto("2026-11-03", "NATIONAL_HOLIDAY", 2, "文化の日", true),
            new DayOffMarkDto("2026-11-23", "NATIONAL_HOLIDAY", 2, "勤労感謝の日", true),
        });

        var result = Refresh(store);

        Assert.IsTrue(result.Changed);
        Assert.IsTrue(result.Diff.DayOffMarksChanged);
        Assert.IsTrue(store.DaysOff.IsHoliday(new LocalDateValue(2026, 11, 23)));
        Assert.AreSame(meeting, Event(store, "1"));
        Assert.AreEqual(0, result.Mapped);
    }

    [TestMethod]
    public void ImportedOccurrenceMoved_IsAChange()
    {
        var store = NewStore();
        Refresh(store);
        _server.OnJson(HttpMethod.Get, "/api/calendars/imported-occurrences",
            new[] { Outlook with { Start = Outlook.Start.AddHours(1) } });

        var result = Refresh(store);

        Assert.IsTrue(result.Diff.ImportedChanged);
        Assert.AreEqual(Outlook.Start.AddHours(1).UtcDateTime,
            store.ImportedEvents.Single().SingleSchedule!.StartUtc.UtcDateTime);
    }

    [TestMethod]
    public void AppWritesWhileReading_TheReadIsDropped()
    {
        var store = NewStore();
        Refresh(store);
        var outlook = store.ImportedEvents.Single();
        var raised = 0;
        store.Changed += () => raised++;
        // The alarm of the imported occurrence is switched off while the next read is in flight.
        var toggled = false;
        _server.On(HttpMethod.Get, "/api/calendars/imported-occurrences", _ =>
        {
            if (!toggled)
            {
                toggled = true;
                outlook.SetAlarm(new EventAlarm(false, false, false, false, false), _clock.GetUtcNow());
                store.PutImported(outlook);
            }
            return (HttpStatusCode.OK, FakeSchedulerServer.Serialize(new[] { Outlook }));
        });
        _server.OnJson(HttpMethod.Get, "/api/calendar/events", new[] { ServerEvents.Single(1, "Newer", version: 4), ServerEvents.Weekly(2) });

        var result = Refresh(store);

        Assert.IsTrue(result.Discarded);
        Assert.AreEqual(1, raised, "Only the toggle raised Changed");
        Assert.IsFalse(store.ImportedEvents.Single().Alarm!.IsEnabled, "The toggle made meanwhile is kept");
        Assert.IsTrue(Refresh(store).Changed, "The next read catches up");
        Assert.AreEqual("Newer", Event(store, "1").Title.Value);
    }

    [TestMethod]
    public void ImportedAlarmToggle_LastsUntilTheNextRefresh_WithoutARedraw()
    {
        var store = NewStore();
        Refresh(store);
        var outlook = store.ImportedEvents.Single();
        outlook.SetAlarm(new EventAlarm(false, false, false, false, false), _clock.GetUtcNow());
        store.PutImported(outlook);
        var raised = 0;
        store.Changed += () => raised++;

        var result = Refresh(store);

        Assert.IsFalse(result.Changed);
        Assert.AreEqual(0, raised);
        Assert.IsTrue(store.ImportedEvents.Single().Alarm!.IsEnabled, "Converted again from the server's reminder");
    }

    [TestMethod]
    public void HeavyWorkRunsOffTheCallersThread_ChangedComesBackToIt()
    {
        var store = NewStore();
        _server.On(HttpMethod.Get, "/api/calendar/events", _ =>
        {
            FetchThread = Environment.CurrentManagedThreadId;
            return (HttpStatusCode.OK, FakeSchedulerServer.Serialize(new[] { ServerEvents.Single(1), ServerEvents.Weekly(2) }));
        });
        int? changedThread = null;
        store.Changed += () => changedThread = Environment.CurrentManagedThreadId;

        var callerThread = SingleThreadContext.Run(() => store.RefreshAsync(CancellationToken.None));

        Assert.AreNotEqual(callerThread, FetchThread, "The server read ran on the caller's (UI) thread");
        Assert.AreEqual(callerThread, changedThread, "Changed must come back to the caller's (UI) thread");
        Assert.IsTrue(File.Exists(Path.Combine(_dir, "server-cache.json")));
    }

    private int? FetchThread { get; set; }

    [TestMethod]
    public void Diff_ComparesWorkdaysByContent()
    {
        var a = ServerSnapshot.Empty with { Calendars = Calendars };
        var sameContent = ServerSnapshot.Empty with
        {
            Calendars = [Calendars[0], Calendars[1] with { Workdays = ["MO", "TU", "WE", "TH", "FR"] }],
        };
        var fewerDays = ServerSnapshot.Empty with
        {
            Calendars = [Calendars[0], Calendars[1] with { Workdays = ["MO", "TU", "WE", "TH"] }],
        };

        Assert.IsFalse(ServerSnapshotDiff.Between(a, sameContent).Any);
        Assert.IsTrue(ServerSnapshotDiff.Between(a, fewerDays).CalendarsChanged);
    }

    [TestMethod]
    public void Diff_NewEvent_IsListedAsChanged()
    {
        var before = ServerSnapshot.Empty with { Events = [ServerEvents.Single(1)] };
        var after = ServerSnapshot.Empty with { Events = [ServerEvents.Single(1), ServerEvents.Single(3)] };

        var diff = ServerSnapshotDiff.Between(before, after);

        CollectionAssert.AreEquivalent(new long[] { 3 }, diff.ChangedEventIds.ToArray());
        Assert.AreEqual(0, diff.RemovedEvents);
    }

    [TestMethod]
    public void FindByPeriod_UsesTheCopy_IncludingImported()
    {
        var store = NewStore();
        Refresh(store);
        var repo = new ServerCalendarEventRepository(store);

        var found = repo.FindByPeriod(new LocalDateValue(2026, 11, 5), new LocalDateValue(2026, 11, 5));

        Assert.IsTrue(found.Any(e => e.IsReadOnly), "Imported occurrence on that day");
        Assert.IsTrue(found.Any(e => e.Id.Value == "2"), "Weekly event active that day");
        CollectionAssert.IsSubsetOf(found.ToArray(), repo.FindAll().ToArray());
    }

    /// <summary>Runs async work on one dedicated thread with its own SynchronizationContext, like a UI thread.</summary>
    private sealed class SingleThreadContext : SynchronizationContext
    {
        private readonly BlockingCollection<(SendOrPostCallback Callback, object? State)> _queue = [];

        public override void Post(SendOrPostCallback d, object? state) => _queue.Add((d, state));

        public static int Run(Func<Task> work)
        {
            var threadId = 0;
            Exception? failure = null;
            var thread = new Thread(() =>
            {
                var context = new SingleThreadContext();
                SetSynchronizationContext(context);
                threadId = Environment.CurrentManagedThreadId;
                var task = work();
                task.ContinueWith(_ => context._queue.CompleteAdding(), TaskScheduler.Default);
                foreach (var (callback, state) in context._queue.GetConsumingEnumerable())
                    callback(state);
                try { task.GetAwaiter().GetResult(); }
                catch (Exception ex) { failure = ex; }
            });
            thread.Start();
            thread.Join();
            if (failure is not null) throw failure;
            return threadId;
        }
    }
}
