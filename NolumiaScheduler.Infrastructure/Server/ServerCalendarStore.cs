using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using NolumiaScheduler.Domain.Aggregates;
using NolumiaScheduler.Domain.Exceptions;
using NolumiaScheduler.Domain.ValueObjects;
using NolumiaScheduler.Infrastructure.Diagnostics;

namespace NolumiaScheduler.Infrastructure.Server;

/// <summary>Everything the app reads from the server, as the server sent it. Also the shape of <c>server-cache.json</c>.</summary>
public sealed record ServerSnapshot(
    IReadOnlyList<EventDto> Events,
    IReadOnlyList<CalendarDto> Calendars,
    IReadOnlyList<DayOffMarkDto> DayOffMarks,
    IReadOnlyList<ImportedOccurrenceDto> ImportedOccurrences,
    DateTimeOffset? FetchedAt)
{
    public static ServerSnapshot Empty { get; } = new([], [], [], [], null);
}

/// <summary>What one <see cref="ServerCalendarStore.RefreshAsync"/> did and how long each part took.</summary>
/// <param name="Changed">The copy changed and <see cref="ServerCalendarStore.Changed"/> was raised.</param>
/// <param name="Discarded">
/// The app wrote to the copy while this read was in flight, so the read (possibly older than that
/// write) was dropped; the next refresh catches up.
/// </param>
/// <param name="Reused">Events whose previous app copy was kept because their version did not change.</param>
/// <param name="Mapped">Events and imported occurrences converted again.</param>
public sealed record ServerRefreshResult(
    bool Changed,
    bool Discarded,
    ServerSnapshotDiff Diff,
    int Events,
    int Reused,
    int Mapped,
    TimeSpan Fetch,
    TimeSpan Compare,
    TimeSpan Build,
    TimeSpan Apply,
    TimeSpan CacheWrite)
{
    public TimeSpan Total => Fetch + Compare + Build + Apply + CacheWrite;

    /// <summary>One log line: what changed and where the time went.</summary>
    public string Describe() => string.Create(CultureInfo.InvariantCulture,
        $"{(Discarded ? "dropped (the app wrote meanwhile)" : Changed ? "changed" : "no change")}: " +
        $"events {Events} (changed {Diff.ChangedEventIds.Count}, removed {Diff.RemovedEvents}), " +
        $"calendars {(Diff.CalendarsChanged ? "changed" : "same")}, days off {(Diff.DayOffMarksChanged ? "changed" : "same")}, " +
        $"imported {(Diff.ImportedChanged ? "changed" : "same")}; reused {Reused}, mapped {Mapped}. " +
        $"fetch {Fetch.TotalMilliseconds:0} ms, compare {Compare.TotalMilliseconds:0} ms, build {Build.TotalMilliseconds:0} ms " +
        $"(thread pool), apply {Apply.TotalMilliseconds:0} ms (caller), cache {CacheWrite.TotalMilliseconds:0} ms (thread pool).");
}

/// <summary>
/// The local copy of the server (decision 7): kept in memory and in <c>server-cache.json</c>, refreshed
/// at startup, every few minutes and after each write. While the server cannot be reached the copy keeps
/// the calendar and the alarms going. Writes go to the server only when it answers — nothing is queued
/// for later — and the copy takes the server's answer, so it never holds anything the server does not.
/// <para>
/// Threading (task #1148): <see cref="RefreshAsync"/> reads the server, compares the result with the
/// copy and builds the new copy on the thread pool; only swapping the finished copy in and raising
/// <see cref="Changed"/> happen back on the caller's context (the UI thread in the app), and the cache
/// file is written on the thread pool. An unchanged read raises nothing. The copy itself is immutable
/// and swapped as a whole, so readers on any thread always see a consistent one.
/// </para>
/// </summary>
public sealed class ServerCalendarStore
{
    private const int MaxStepsPerSave = 50;

    private readonly SchedulerApiClient _api;
    private readonly string _cacheFile;
    private readonly TimeProvider _clock;
    private readonly string _timeZoneId;
    private readonly BusinessCalendarId _daysOffId = new(ServerDaysOffCalendar.Id);
    private readonly object _gate = new();
    private readonly object _cacheGate = new();
    private readonly Dictionary<string, string> _aliases = [];

    private volatile State _state;

    // Bumped (under _gate) by every change the app itself makes to the copy, so a refresh that
    // started before it can tell its read may be older than that change.
    private long _localChanges;

    // Cache writes are numbered so an older one finishing late never overwrites a newer one.
    private long _cacheRequested;
    private long _cacheWritten;

    public ServerCalendarStore(SchedulerApiClient api, string cacheFile, TimeProvider clock, string timeZoneId)
    {
        _api = api;
        _cacheFile = cacheFile;
        _clock = clock;
        _timeZoneId = timeZoneId;
        _state = Build(LoadCache(), previous: null, diff: null).State;
    }

    /// <summary>
    /// Raised when the copy changed (after a refresh that brought something new, or a write): on the
    /// caller's context for a refresh, on the writing thread for a write.
    /// </summary>
    public event Action? Changed;

    /// <summary>Calendar that new events go to; null = the server's default calendar.</summary>
    public long? NewEventCalendarId { get; set; }

    public ServerSnapshot Snapshot => _state.Snapshot;

    /// <summary>When the copy was last read from the server (null = never; the app shows nothing yet).</summary>
    public DateTimeOffset? FetchedAt => _state.Snapshot.FetchedAt;

    public BusinessCalendar DaysOff => _state.DaysOff;

    public IReadOnlyList<CalendarEvent> Events => _state.Events;

    public IReadOnlyList<CalendarEvent> ImportedEvents => _state.Imported;

    /// <summary>Events and imported occurrences together, built once per copy (read every second by the alarms).</summary>
    public IReadOnlyList<CalendarEvent> AllEvents => _state.All;

    /// <summary>Events and imported occurrences of the copy that could not be read, one line each (not shown in the app).</summary>
    public IReadOnlyList<string> Skipped => [.. _state.SkippedEvents, .. _state.SkippedImported];

    /// <summary>The server's copy of an event (by the app's id, including a not-yet-replaced id of a new event).</summary>
    public EventDto? FindDto(string eventId)
    {
        lock (_gate)
        {
            var id = _aliases.TryGetValue(eventId, out var alias) ? alias : eventId;
            return _state.Dtos.TryGetValue(id, out var dto) ? dto : null;
        }
    }

    /// <summary>A fresh aggregate from the server's copy; callers may change it freely before saving.</summary>
    public CalendarEvent? FindEvent(string eventId)
        => FindDto(eventId) is { } dto ? ServerEventMapper.ToDomain(dto, _daysOffId) : null;

    // ── Reading ──────────────────────────────────────────────────────────

    /// <summary>
    /// Reads everything again. Throws <see cref="ServerException"/> when the server cannot be read; the
    /// previous copy is then kept as it was. <see cref="Changed"/> fires only if something differs, so
    /// a quiet refresh does not reset the alarm state or redraw anything.
    /// </summary>
    public async Task<ServerRefreshResult> RefreshAsync(CancellationToken ct)
    {
        // The heavy part never touches the caller's thread; only Apply comes back to it.
        var prepared = await Task.Run(() => PrepareRefreshAsync(ct), ct).ConfigureAwait(true);
        var applied = Apply(prepared, raiseEvenIfSame: false);
        var cacheWrite = await Task.Run(() => WriteCache(applied.CacheTicket), CancellationToken.None).ConfigureAwait(true);
        return prepared.Result(applied, cacheWrite);
    }

    private sealed record PreparedRefresh(
        ServerSnapshot Snapshot,
        ServerSnapshotDiff Diff,
        BuildResult? Built,
        long LocalChangesBefore,
        TimeSpan Fetch,
        TimeSpan Compare,
        TimeSpan Build)
    {
        public ServerRefreshResult Result(Applied applied, TimeSpan cacheWrite) => new(
            applied.Raised, applied.Discarded, Diff, Snapshot.Events.Count,
            Built?.Reused ?? Snapshot.Events.Count, Built?.Mapped ?? 0,
            Fetch, Compare, Build, applied.Elapsed, cacheWrite);
    }

    private sealed record Applied(bool Raised, bool Discarded, long CacheTicket, TimeSpan Elapsed);

    private async Task<PreparedRefresh> PrepareRefreshAsync(CancellationToken ct)
    {
        var localChangesBefore = Interlocked.Read(ref _localChanges);

        var started = Stopwatch.GetTimestamp();
        var snapshot = await FetchAsync(ct).ConfigureAwait(false);
        var fetch = Stopwatch.GetElapsedTime(started);

        var previous = _state;
        started = Stopwatch.GetTimestamp();
        ServerSnapshotDiff diff;
        using (OperationTrace.Current.Begin("server.refresh.compare"))
            diff = ServerSnapshotDiff.Between(previous.Snapshot, snapshot);
        var compare = Stopwatch.GetElapsedTime(started);

        started = Stopwatch.GetTimestamp();
        BuildResult? built = null;
        // A toggled imported alarm also needs a fresh conversion: the toggle changed the shared copy in place.
        if (diff.Any || previous.ImportedTouched)
        {
            using (OperationTrace.Current.Begin("server.refresh.build"))
                built = Build(snapshot, previous, diff);
        }
        var build = Stopwatch.GetElapsedTime(started);

        return new PreparedRefresh(snapshot, diff, built, localChangesBefore, fetch, compare, build);
    }

    // Runs on the caller's context: swap the finished copy in and tell the listeners.
    private Applied Apply(PreparedRefresh prepared, bool raiseEvenIfSame)
    {
        var started = Stopwatch.GetTimestamp();
        bool discarded, raise;
        lock (_gate)
        {
            discarded = Interlocked.Read(ref _localChanges) != prepared.LocalChangesBefore;
            if (discarded)
            {
                raise = false;
            }
            else if (prepared.Built is { } built)
            {
                // Alarm toggles of imported occurrences last until the next refresh, as before; dropping
                // them alone is not worth a redraw.
                _state = built.State;
                raise = prepared.Diff.Any || raiseEvenIfSame;
            }
            else
            {
                // Same content: keep the built copy and only take the new fetch time. Nothing to redraw.
                _state = _state with { Snapshot = prepared.Snapshot };
                raise = raiseEvenIfSame;
            }
        }
        var ticket = discarded ? 0 : Interlocked.Increment(ref _cacheRequested);
        if (raise) RaiseChanged();
        return new Applied(raise, discarded, ticket, Stopwatch.GetElapsedTime(started));
    }

    private async Task<ServerSnapshot> FetchAsync(CancellationToken ct)
    {
        var today = DateOnly.FromDateTime(_clock.GetUtcNow().UtcDateTime);
        var calendars = await _api.ListCalendarsAsync(ct).ConfigureAwait(false);
        // Events: every event (the server pre-filters by period, so ask for all of it).
        var events = await _api.ListEventsAsync(new DateOnly(1970, 1, 1), new DateOnly(9999, 1, 1), ct).ConfigureAwait(false);
        // Day-off marks and imported occurrences are limited to 800 days per request on the server.
        var marks = await _api.ListDayOffMarksAsync(today.AddDays(-365), today.AddDays(365), ct).ConfigureAwait(false);
        var imported = await _api.ListImportedOccurrencesAsync(today.AddDays(-60), today.AddDays(400), ct).ConfigureAwait(false);
        return new ServerSnapshot(events, calendars, marks, imported, _clock.GetUtcNow());
    }

    // ── Writing ──────────────────────────────────────────────────────────
    // The repository contract is synchronous (decision 7 keeps it), so writes block the caller until
    // the server answers; the network part runs on the thread pool. The copy is updated on the calling
    // thread (cheaply: only the written event is mapped again) and the cache file written in the background.

    /// <summary>
    /// Makes the server hold <paramref name="desired"/>, one server call at a time
    /// (<see cref="ServerEventWritePlanner"/>). Throws <see cref="ServerException"/> when the server
    /// refuses or cannot be reached; on a 409 the copy is read again first, so the next attempt starts
    /// from the server's current version.
    /// </summary>
    public void Save(CalendarEvent desired)
    {
        var originalId = desired.Id.Value;
        var server = FindDto(originalId);
        var calendarId = NewEventCalendarId;
        (EventDto? latest, ServerException? error) result;
        using (OperationTrace.Current.Begin("server.save (waits for the server)"))
            result = Task.Run(() => PushAsync(server, desired, calendarId, CancellationToken.None)).GetAwaiter().GetResult();
        var (latest, error) = result;

        // Whatever the server holds now — even after a failure half-way — is what the copy shows.
        if (latest is not null) Put(latest, originalId);
        else RaiseChanged();

        if (error is null) return;
        if (error.IsConflict)
        {
            TryRefreshBlocking();
            throw new ServerException(
                "This event was changed elsewhere. The latest version was loaded; please make the change again.",
                error.StatusCode, error.Reason, error);
        }
        throw error;
    }

    public void Delete(string eventId)
    {
        if (FindDto(eventId) is not { } dto) return;
        ServerException? error;
        using (OperationTrace.Current.Begin("server.delete (waits for the server)"))
            error = Task.Run<ServerException?>(async () =>
            {
                try
                {
                    await _api.DeleteEventAsync(dto.Id, CancellationToken.None).ConfigureAwait(false);
                    return null;
                }
                catch (ServerException ex) when (ex.StatusCode == System.Net.HttpStatusCode.NotFound)
                {
                    return null; // already gone on the server
                }
                catch (ServerException ex)
                {
                    return ex;
                }
            }).GetAwaiter().GetResult();

        if (error is not null)
        {
            RaiseChanged();
            throw error;
        }

        lock (_gate)
        {
            var snapshot = _state.Snapshot with { Events = [.. _state.Snapshot.Events.Where(e => e.Id != dto.Id)] };
            SwapLocked(Build(snapshot, _state, ServerSnapshotDiff.OneEvent(dto.Id)).State);
        }
        ScheduleCacheWrite();
        RaiseChanged();
    }

    private async Task<(EventDto? Latest, ServerException? Error)> PushAsync(
        EventDto? server, CalendarEvent desired, long? calendarIdForNew, CancellationToken ct)
    {
        var start = server;
        string? previous = null;
        try
        {
            for (var steps = 0; steps < MaxStepsPerSave; steps++)
            {
                var step = ServerEventWritePlanner.NextStep(server, desired, calendarIdForNew);
                if (step is null) break;
                // A step that repeats would loop forever (the server normalized something the planner
                // did not expect); what the server holds is then the best we can do.
                var fingerprint = step.GetType().Name + JsonSerializer.Serialize(step, step.GetType(), ServerJson.Options);
                if (fingerprint == previous) break;
                server = await ApplyAsync(server, step, ct).ConfigureAwait(false);
                previous = fingerprint;
            }
            return (server, null);
        }
        catch (ServerException ex)
        {
            return (ReferenceEquals(server, start) ? null : server, ex);
        }
    }

    private async Task<EventDto> ApplyAsync(EventDto? server, ServerEventStep step, CancellationToken ct)
    {
        var id = server?.Id ?? 0;
        return step switch
        {
            ServerEventStep.Create s => await _api.CreateEventAsync(s.Body, ct).ConfigureAwait(false),
            ServerEventStep.UpdateSingle s => await _api.UpdateEventAsync(id, s.Body, ct).ConfigureAwait(false),
            ServerEventStep.UpdateSeries s => await _api.UpdateSeriesAsync(id, s.Body, ct).ConfigureAwait(false),
            ServerEventStep.Skip s => await _api.SkipOccurrenceAsync(id, s.Body, ct).ConfigureAwait(false),
            ServerEventStep.Restore s => await _api.RestoreOccurrenceAsync(id, s.Body, ct).ConfigureAwait(false),
            ServerEventStep.Move s => await _api.MoveOccurrenceAsync(id, s.Body, ct).ConfigureAwait(false),
            ServerEventStep.CancelMove s => await _api.CancelMoveOccurrenceAsync(id, s.Body, ct).ConfigureAwait(false),
            _ => throw new InvalidOperationException($"Unknown step {step}"),
        };
    }

    private void TryRefreshBlocking()
    {
        try
        {
            PreparedRefresh prepared;
            using (OperationTrace.Current.Begin("server.refresh after conflict (waits for the server)"))
                prepared = Task.Run(() => PrepareRefreshAsync(CancellationToken.None)).GetAwaiter().GetResult();
            var applied = Apply(prepared, raiseEvenIfSame: true);
            ScheduleCacheWrite(applied.CacheTicket);
        }
        catch (ServerException)
        {
            // The conflict error below still tells the user; the next periodic refresh catches up.
        }
    }

    /// <summary>Keeps the read-only imported event changed in the app (alarm toggles) until the next refresh.</summary>
    public void PutImported(CalendarEvent imported)
    {
        lock (_gate)
        {
            var list = _state.Imported.Select(e => e.Id.Value == imported.Id.Value ? imported : e).ToList();
            SwapLocked(_state with { Imported = list, All = [.. _state.Events, .. list], ImportedTouched = true });
        }
        RaiseChanged();
    }

    private void Put(EventDto saved, string savedAs)
    {
        lock (_gate)
        {
            var key = saved.Id.ToString(CultureInfo.InvariantCulture);
            if (savedAs != key) _aliases[savedAs] = key;
            var snapshot = _state.Snapshot with
            {
                Events = [.. _state.Snapshot.Events.Where(e => e.Id != saved.Id), saved],
            };
            SwapLocked(Build(snapshot, _state, ServerSnapshotDiff.OneEvent(saved.Id)).State);
        }
        ScheduleCacheWrite();
        RaiseChanged();
    }

    // ── State ────────────────────────────────────────────────────────────

    /// <param name="EventsById">The app copy of each readable event, by server id; reused while its version stays.</param>
    /// <param name="ImportedAsRead">Imported occurrences as converted from the server.</param>
    /// <param name="Imported">What the app shows: <paramref name="ImportedAsRead"/> plus alarm toggles.</param>
    /// <param name="All">Events then imported occurrences, kept in step with both.</param>
    /// <param name="ImportedTouched">
    /// An imported occurrence's alarm was toggled. The toggle changes the shared instance in place, so
    /// the next build converts the imported occurrences again instead of reusing them.
    /// </param>
    private sealed record State(
        ServerSnapshot Snapshot,
        IReadOnlyDictionary<string, EventDto> Dtos,
        IReadOnlyDictionary<long, CalendarEvent> EventsById,
        IReadOnlyList<CalendarEvent> Events,
        IReadOnlyList<CalendarEvent> ImportedAsRead,
        IReadOnlyList<CalendarEvent> Imported,
        IReadOnlyList<CalendarEvent> All,
        BusinessCalendar DaysOff,
        IReadOnlyList<string> SkippedEvents,
        IReadOnlyList<string> SkippedImported,
        bool ImportedTouched = false);

    private sealed record BuildResult(State State, int Reused, int Mapped);

    /// <summary>A change the app made itself (a write or a toggle). Call under <see cref="_gate"/>.</summary>
    private void SwapLocked(State next)
    {
        Interlocked.Increment(ref _localChanges);
        _state = next;
    }

    private void RaiseChanged()
    {
        using var _ = OperationTrace.Current.Begin("server.changed handlers");
        Changed?.Invoke();
    }

    /// <summary>
    /// The app copy of <paramref name="snapshot"/>. With <paramref name="previous"/> and
    /// <paramref name="diff"/>, only what the diff names is converted again; every unchanged event
    /// keeps its previous <see cref="CalendarEvent"/>, and the imported occurrences and the business-day
    /// calendar are kept when their parts did not change.
    /// </summary>
    private BuildResult Build(ServerSnapshot snapshot, State? previous, ServerSnapshotDiff? diff)
    {
        var reused = 0;
        var mapped = 0;

        var dtos = new Dictionary<string, EventDto>(snapshot.Events.Count);
        var byId = new Dictionary<long, CalendarEvent>(snapshot.Events.Count);
        var events = new List<CalendarEvent>(snapshot.Events.Count);
        var skippedEvents = new List<string>();
        foreach (var dto in snapshot.Events)
        {
            if (previous is not null && diff is not null && !diff.ChangedEventIds.Contains(dto.Id)
                && previous.EventsById.TryGetValue(dto.Id, out var kept))
            {
                Add(dto, kept);
                reused++;
                continue;
            }

            // One unreadable event must not hide the rest of the calendar.
            try
            {
                Add(dto, ServerEventMapper.ToDomain(dto, _daysOffId));
                mapped++;
            }
            catch (Exception ex) when (ex is FormatException or ArgumentException or TimeZoneNotFoundException or DomainException)
            {
                skippedEvents.Add($"event {dto.Id} \"{dto.Title}\": {ex.GetType().Name}: {ex.Message}");
            }
        }

        IReadOnlyList<CalendarEvent> imported;
        IReadOnlyList<string> skippedImported;
        if (previous is not null && !previous.ImportedTouched && diff is { ImportedChanged: false })
        {
            imported = previous.ImportedAsRead;
            skippedImported = previous.SkippedImported;
        }
        else
        {
            var list = new List<CalendarEvent>(snapshot.ImportedOccurrences.Count);
            var skipped = new List<string>();
            foreach (var dto in snapshot.ImportedOccurrences)
            {
                try
                {
                    list.Add(ServerEventMapper.ToDomain(dto, _timeZoneId));
                    mapped++;
                }
                catch (Exception ex) when (ex is FormatException or ArgumentException or DomainException)
                {
                    skipped.Add($"imported {dto.Id} \"{dto.Title}\" {dto.Start:O}: {ex.GetType().Name}: {ex.Message}");
                }
            }
            imported = list;
            skippedImported = skipped;
        }

        var daysOff = previous is not null && diff is { DaysOffChanged: false }
            ? previous.DaysOff
            : ServerDaysOffCalendar.Build(snapshot.Calendars, snapshot.DayOffMarks, _timeZoneId);

        var state = new State(snapshot, dtos, byId, events, imported, imported, [.. events, .. imported],
            daysOff, skippedEvents, skippedImported);
        return new BuildResult(state, reused, mapped);

        void Add(EventDto dto, CalendarEvent ev)
        {
            events.Add(ev);
            byId[dto.Id] = ev;
            dtos[dto.Id.ToString(CultureInfo.InvariantCulture)] = dto;
        }
    }

    // ── Cache file ───────────────────────────────────────────────────────

    private ServerSnapshot LoadCache()
    {
        try
        {
            if (!File.Exists(_cacheFile)) return ServerSnapshot.Empty;
            return JsonSerializer.Deserialize<ServerSnapshot>(File.ReadAllText(_cacheFile), ServerJson.Options)
                ?? ServerSnapshot.Empty;
        }
        catch (Exception ex) when (ex is JsonException or IOException or NotSupportedException)
        {
            // A broken copy only costs a refresh.
            return ServerSnapshot.Empty;
        }
    }

    /// <summary>Writes the cache on the thread pool; the caller does not wait.</summary>
    private void ScheduleCacheWrite(long? ticket = null)
    {
        var number = ticket ?? Interlocked.Increment(ref _cacheRequested);
        if (number == 0) return;
        _ = Task.Run(() => WriteCache(number));
    }

    /// <summary>
    /// Writes the copy as it is now, unless a later request already wrote it. Never throws: the
    /// in-memory copy is still right; the file is only for the next start without network.
    /// </summary>
    private TimeSpan WriteCache(long ticket)
    {
        if (ticket == 0) return TimeSpan.Zero;
        var started = Stopwatch.GetTimestamp();
        using var timing = OperationTrace.Current.Begin("server.cache-write");
        lock (_cacheGate)
        {
            if (ticket <= _cacheWritten) return TimeSpan.Zero;
            try
            {
                var directory = Path.GetDirectoryName(Path.GetFullPath(_cacheFile));
                if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
                var temporary = _cacheFile + ".tmp";
                File.WriteAllText(temporary, JsonSerializer.Serialize(_state.Snapshot, ServerJson.Options));
                File.Move(temporary, _cacheFile, overwrite: true);
                // Everything requested so far is covered by this write of the current copy.
                _cacheWritten = Interlocked.Read(ref _cacheRequested);
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
            catch (Exception ex)
            {
                // Runs unobserved on the thread pool; make sure an unexpected failure is at least logged.
                AppLog.Current.Error(AppLogCategories.Server, "Could not write the server cache file.", ex);
            }
        }
        return Stopwatch.GetElapsedTime(started);
    }
}
