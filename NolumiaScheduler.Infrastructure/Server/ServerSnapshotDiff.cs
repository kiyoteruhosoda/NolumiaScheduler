namespace NolumiaScheduler.Infrastructure.Server;

/// <summary>
/// What changed between two server snapshots, worked out without serializing them (task #1148:
/// the old check turned both whole snapshots into JSON on the UI thread every refresh).
/// <para>
/// Events are matched by id and compared by the server's <see cref="EventDto.Version"/> and
/// <see cref="EventDto.UpdatedAt"/>: the server bumps the version on every write to an event
/// (optimistic locking, <c>expected_version</c>), so equal versions mean the same content.
/// Calendars, day-off marks and imported occurrences carry no version; they are small and
/// compared field by field.
/// </para>
/// </summary>
public sealed record ServerSnapshotDiff(
    IReadOnlySet<long> ChangedEventIds,
    int RemovedEvents,
    bool CalendarsChanged,
    bool DayOffMarksChanged,
    bool ImportedChanged)
{
    /// <summary>True when the app would show anything different.</summary>
    public bool Any =>
        ChangedEventIds.Count > 0 || RemovedEvents > 0 || CalendarsChanged || DayOffMarksChanged || ImportedChanged;

    /// <summary>True when the business-day calendar has to be built again.</summary>
    public bool DaysOffChanged => CalendarsChanged || DayOffMarksChanged;

    public static ServerSnapshotDiff Between(ServerSnapshot previous, ServerSnapshot next)
    {
        var before = new Dictionary<long, EventDto>(previous.Events.Count);
        foreach (var e in previous.Events) before[e.Id] = e;

        var changed = new HashSet<long>();
        var nextIds = new HashSet<long>();
        foreach (var e in next.Events)
        {
            nextIds.Add(e.Id);
            if (!before.TryGetValue(e.Id, out var old) || !SameVersion(old, e)) changed.Add(e.Id);
        }
        var removed = previous.Events.Count(e => !nextIds.Contains(e.Id));

        return new ServerSnapshotDiff(
            changed,
            removed,
            !SameSequence(previous.Calendars, next.Calendars, SameCalendar),
            !SameSequence(previous.DayOffMarks, next.DayOffMarks, (a, b) => a == b),
            !SameSequence(previous.ImportedOccurrences, next.ImportedOccurrences, (a, b) => a == b));
    }

    /// <summary>Only one event changed (or went away): what a write by the app itself amounts to.</summary>
    public static ServerSnapshotDiff OneEvent(long eventId)
        => new(new HashSet<long> { eventId }, 0, false, false, false);

    /// <summary>Whether two copies of one event can be treated as the same content.</summary>
    public static bool SameVersion(EventDto a, EventDto b)
        => a.Id == b.Id && a.Version == b.Version && a.UpdatedAt == b.UpdatedAt;

    private static bool SameSequence<T>(IReadOnlyList<T> a, IReadOnlyList<T> b, Func<T, T, bool> same)
    {
        if (a.Count != b.Count) return false;
        for (var i = 0; i < a.Count; i++)
            if (!same(a[i], b[i])) return false;
        return true;
    }

    // Record equality compares the Workdays list by reference, so compare it by content.
    private static bool SameCalendar(CalendarDto a, CalendarDto b)
        => a with { Workdays = null } == b with { Workdays = null }
           && (a.Workdays ?? []).SequenceEqual(b.Workdays ?? [])
           && (a.Workdays is null) == (b.Workdays is null);
}
