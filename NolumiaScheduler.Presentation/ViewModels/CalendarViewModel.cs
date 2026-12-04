using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Windows.Input;
using NolumiaScheduler.Application.Commands;
using NolumiaScheduler.Application.Services;
using NolumiaScheduler.Domain.Aggregates;
using NolumiaScheduler.Domain.Services;
using NolumiaScheduler.Domain.ValueObjects;
using NolumiaScheduler.Presentation.Services;
using NolumiaScheduler.Presentation.Helpers;
using NolumiaScheduler.Presentation.Resources.Strings;

namespace NolumiaScheduler.Presentation.ViewModels;

public partial class CalendarViewModel : INotifyPropertyChanged
{
    private readonly CalendarEventApplicationService _eventService;
    private readonly BusinessCalendarApplicationService _calendarService;
    private readonly IOccurrenceExpander _expander;
    private readonly IWeekEventLayoutStrategy _weekEventLayoutStrategy;
    private readonly IWeekAllDayLayoutStrategy _weekAllDayLayoutStrategy;
    private readonly TimeProvider _timeProvider;
    private DateTime _today;

    private DateTime _month;
    private CalendarDayCell? _selectedCell;
    private string _monthYearTitle = "";
    private string _selectedDayLabel = "";
    private bool _hasSelectedDay;
    private bool _selectedDayHasNoEvents;
    private bool _selectedDayIsHoliday;
    private string _selectedDayHolidayText = "";
    private CalendarDisplayMode _displayMode = CalendarDisplayMode.Week;
    private DateTime _weekStartDate;

    // Undo/redo stacks for week-view drag-move and resize operations.
    private sealed record DragUndoEntry(
        string EventId,
        OccurrenceLocalKey? MoveKey,
        // True when the occurrence already had a move override before this drag/resize. When false,
        // undoing the operation must *remove* the move entry entirely (not just reposition it).
        bool HadMoveBeforeDrag,
        DateOnly BeforeDate, int BeforeStart, int BeforeEnd,
        DateOnly AfterDate,  int AfterStart,  int AfterEnd);

    private readonly Stack<DragUndoEntry> _undoStack = new();
    private readonly Stack<DragUndoEntry> _redoStack = new();

    public bool CanUndo => _undoStack.Count > 0;
    public bool CanRedo => _redoStack.Count > 0;

    public RelayCommand UndoCommand { get; }
    public RelayCommand RedoCommand { get; }

    public CalendarViewModel(
        CalendarEventApplicationService eventService,
        BusinessCalendarApplicationService calendarService,
        IOccurrenceExpander expander,
        IWeekEventLayoutStrategy weekEventLayoutStrategy,
        IWeekAllDayLayoutStrategy weekAllDayLayoutStrategy,
        TimeProvider timeProvider)
    {
        _eventService = eventService;
        _calendarService = calendarService;
        _expander = expander;
        _weekEventLayoutStrategy = weekEventLayoutStrategy;
        _weekAllDayLayoutStrategy = weekAllDayLayoutStrategy;
        _timeProvider = timeProvider;
        var today = Today;
        _today = today;
        _month = new DateTime(today.Year, today.Month, 1);
        _weekStartDate = today.AddDays(-(int)today.DayOfWeek);

        DayCells = [];
        SelectedDayEvents = [];
        WeekTimeSlots = [];
        WeekHeaderDays = [];
        WeekDayColumns = [];
        WeekAllDayEventBlocks = [];

        PreviousMonthCommand = new RelayCommand(() => Navigate(-1));
        NextMonthCommand = new RelayCommand(() => Navigate(1));
        GoTodayCommand = new RelayCommand(GoToday);
        SwitchToMonthViewCommand = new RelayCommand(() => SetDisplayMode(CalendarDisplayMode.Month));
        SwitchToWeekViewCommand = new RelayCommand(() => SetDisplayMode(CalendarDisplayMode.Week));
        SwitchToWeekdaysViewCommand = new RelayCommand(() => SetDisplayMode(CalendarDisplayMode.Weekdays));
        CloseSelectedDayCommand = new RelayCommand(ClearSelection);
        UndoCommand = new RelayCommand(() => _ = UndoAsync(), () => CanUndo);
        RedoCommand = new RelayCommand(() => _ = RedoAsync(), () => CanRedo);

        BuildWeekScaffold();
        LoadMonth();
        LoadWeek();
    }

    public ObservableCollection<CalendarDayCell> DayCells { get; }
    public ObservableCollection<CalendarEventItem> SelectedDayEvents { get; }
    public ObservableCollection<WeekTimeSlot> WeekTimeSlots { get; }
    public ObservableCollection<string> WeekHeaderDays { get; }
    public ObservableCollection<WeekDayColumn> WeekDayColumns { get; }
    public ObservableCollection<WeekAllDayEventBlock> WeekAllDayEventBlocks { get; }
    public double WeekAllDayLaneHeight => Math.Max(28, (WeekAllDayEventBlocks.Count == 0 ? 1 : WeekAllDayEventBlocks.Max(x => x.Row + 1)) * 24);
    public static double WeekCanvasHeight => 24 * 60;
    public static double WeekDayColumnWidth => 120;
    public DateTime WeekStartDate => _weekStartDate.Date;

    private double _dayCellHeight = 88;
    public double DayCellHeight
    {
        get => _dayCellHeight;
        set
        {
            if (Math.Abs(_dayCellHeight - value) < 0.5) return;
            _dayCellHeight = value;
            OnPropertyChanged();
            UpdateDayCellChipCount();
        }
    }

    private void UpdateDayCellChipCount()
    {
        // Header (day-number circle + margins + grid padding) ~= 36px; each chip row is
        // 14px tall with 2px spacing => 16px. Max chips that fit without the "+N" label.
        var chipCount = Math.Max(1, (int)((_dayCellHeight - 36) / 16));
        foreach (var cell in DayCells)
        {
            cell.AvailableChipCount = chipCount;
            cell.CellHeight = _dayCellHeight;
        }
    }
    // Wall-clock readers go through the injected TimeProvider so the calendar's notion of "now"
    // and "today" can be controlled deterministically in tests.
    private DateTime Now => _timeProvider.GetLocalNow().DateTime;
    private DateTime Today => _timeProvider.GetLocalNow().Date;

    public bool IsCurrentWeek => WeekContains(Today);

    // True when the given date falls inside the currently displayed week window. Weeks run
    // Sun..Sat internally (and the weekdays view's _weekStartDate is the Monday of that same
    // week), so a seven-day window from _weekStartDate covers both view modes.
    private bool WeekContains(DateTime date) =>
        _weekStartDate.Date <= date.Date && date.Date <= _weekStartDate.Date.AddDays(6);
    public double CurrentTimeLineTop => (Now.Hour * 60) + Now.Minute;

    public string MonthYearTitle
    {
        get => _monthYearTitle;
        private set { _monthYearTitle = value; OnPropertyChanged(); }
    }

    public string SelectedDayLabel
    {
        get => _selectedDayLabel;
        private set { _selectedDayLabel = value; OnPropertyChanged(); }
    }

    public bool HasSelectedDay
    {
        get => _hasSelectedDay;
        private set { _hasSelectedDay = value; OnPropertyChanged(); OnPropertyChanged(nameof(IsMonthModeAndHasSelectedDay)); }
    }

    public bool SelectedDayHasNoEvents
    {
        get => _selectedDayHasNoEvents;
        private set { _selectedDayHasNoEvents = value; OnPropertyChanged(); }
    }

    public bool SelectedDayIsHoliday
    {
        get => _selectedDayIsHoliday;
        private set { _selectedDayIsHoliday = value; OnPropertyChanged(); }
    }

    public string SelectedDayHolidayText
    {
        get => _selectedDayHolidayText;
        private set { _selectedDayHolidayText = value; OnPropertyChanged(); }
    }

    public DateOnly? SelectedDate => _selectedCell?.Date.ToDateOnly();

    public ICommand PreviousMonthCommand { get; }
    public ICommand NextMonthCommand { get; }
    public ICommand GoTodayCommand { get; }
    public ICommand SwitchToMonthViewCommand { get; }
    public ICommand SwitchToWeekViewCommand { get; }
    public ICommand SwitchToWeekdaysViewCommand { get; }
    public ICommand CloseSelectedDayCommand { get; }


    public CalendarDisplayMode DisplayMode
    {
        get => _displayMode;
        private set
        {
            if (_displayMode == value) return;
            _displayMode = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(IsMonthMode));
            OnPropertyChanged(nameof(IsWeekMode));
            OnPropertyChanged(nameof(IsWeekdaysMode));
            OnPropertyChanged(nameof(IsMonthModeAndHasSelectedDay));
        }
    }

    public bool IsMonthMode => DisplayMode == CalendarDisplayMode.Month;
    public bool IsWeekMode => DisplayMode == CalendarDisplayMode.Week;
    public bool IsWeekdaysMode => DisplayMode == CalendarDisplayMode.Weekdays;
    public bool IsMonthModeAndHasSelectedDay => IsMonthMode && HasSelectedDay;

    public void SelectDay(CalendarDayCell cell)
    {
        _selectedCell?.IsSelected = false;

        _selectedCell = cell;
        cell.IsSelected = true;

        var date = cell.Date.ToDateOnly();
        SelectedDayLabel = date.ToString(AppResources.SelectedDayFormat, AppResources.FormatCulture);
        HasSelectedDay = true;
        OnPropertyChanged(nameof(SelectedDate));

        SelectedDayEvents.Clear();
        foreach (var occ in cell.Events)
            SelectedDayEvents.Add(new CalendarEventItem(occ, IsEventRecurring(occ.EventId.Value)));
        SelectedDayHasNoEvents = SelectedDayEvents.Count == 0;

        // Collect holiday info for the selected day across all enabled business calendars
        if (cell.IsHoliday)
        {
            var parts = new List<string>();
            foreach (var cal in _calendarService.FindAll().Where(c => c.IsEnabled))
            {
                var h = cal.Holidays.FirstOrDefault(h => h.Date.Equals(cell.Date));
                if (h != null)
                {
                    var entry = string.IsNullOrEmpty(h.Name) ? cal.Name : $"{cal.Name}：{h.Name}";
                    parts.Add(entry);
                }
            }
            SelectedDayIsHoliday = true;
            SelectedDayHolidayText = string.Join("  /  ", parts);
        }
        else
        {
            SelectedDayIsHoliday = false;
            SelectedDayHolidayText = "";
        }
    }

    public void ReloadCurrentMonth() => RefreshAfterChange();

    /// <summary>
    /// Re-evaluates wall-clock-dependent state so the view keeps up while the app is left
    /// running. The "now" line moves every minute; on a midnight rollover the "today"
    /// highlight has to move to the new day and the current-week test re-run. Driven by a
    /// periodic timer in the hosting page (no clock ticks on its own here).
    /// </summary>
    public void RefreshCurrentTime()
    {
        // The "now" line position depends on the current time of day.
        OnPropertyChanged(nameof(CurrentTimeLineTop));

        var today = Today;
        if (_today == today) return;

        // The date changed (e.g. the app stayed open past midnight).
        var previousToday = _today;
        _today = today;

        // In the week / weekdays view, when the display is still following the current week, a
        // midnight rollover that crosses into a new week should advance the view to the new
        // week so "today" stays visible. If the user has navigated to some other week we leave
        // their position alone and only refresh the "today" markers below.
        if ((IsWeekMode || IsWeekdaysMode) && WeekContains(previousToday))
        {
            var newWeekStart = IsWeekdaysMode
                ? AlignToMonday(today)
                : today.AddDays(-(int)today.DayOfWeek);
            if (newWeekStart.Date != _weekStartDate.Date)
            {
                ClearSelection();
                _weekStartDate = newWeekStart;
                _month = new DateTime(_weekStartDate.Year, _weekStartDate.Month, 1);
                LoadMonth();
                LoadWeek();
                MonthYearTitle = IsWeekdaysMode
                    ? FormatWeekdaysRangeTitle(_weekStartDate)
                    : FormatWeekRangeTitle(_weekStartDate);
                return;
            }
        }

        // The date changed but the displayed week did not (or we're in month mode): rebuild so
        // the "today" highlight lands on the new day. This keeps the current view in place — it
        // only refreshes which cell/column is marked as today, not where the user navigated to.
        RefreshAfterChange();
    }

    public bool IsEventRecurring(string eventId) =>
        _eventService.FindById(eventId)?.IsRecurring() ?? false;

    public string? GetEventJson(string eventId)
    {
        var ev = _eventService.FindById(eventId);
        if (ev == null) return null;

        object? BuildRecurrenceRule(Domain.ValueObjects.RecurrenceRule rule)
        {
            object? monthly = rule.Monthly switch
            {
                Domain.ValueObjects.DayOfMonthMonthlyRule m => new { type = "DayOfMonth", day = m.Day },
                Domain.ValueObjects.LastDayOfMonthMonthlyRule => new { type = "LastDay" },
                Domain.ValueObjects.NthWeekdayMonthlyRule m => new { type = "NthWeekday", weekIndex = m.WeekIndex, weekday = m.Weekday.ToString() },
                _ => null
            };
            object? yearly = rule.Yearly switch
            {
                Domain.ValueObjects.DayOfMonthYearlyRule y => new { type = "DayOfMonth", month = y.Month, day = y.Day },
                Domain.ValueObjects.NthWeekdayYearlyRule y => new { type = "NthWeekday", month = y.Month, weekIndex = y.WeekIndex, weekday = y.Weekday.ToString() },
                _ => null
            };
            object? adjustment = rule.Adjustment == null ? null : new
            {
                condition = rule.Adjustment.Condition.ToString(),
                shiftUnit = rule.Adjustment.ShiftUnit.ToString(),
                shiftAmount = rule.Adjustment.ShiftAmount,
                calendarId = rule.Adjustment.CalendarId?.Value
            };
            return new
            {
                ruleType = rule.RuleType.ToString(),
                interval = rule.Interval,
                endDate = rule.EndDate.ToString(),
                weekdays = rule.Weekly?.Weekdays.Select(w => w.ToString()).ToList(),
                monthly,
                yearly,
                adjustment
            };
        }

        var obj = new
        {
            id = ev.Id.Value,
            kind = ev.Kind.ToString(),
            title = ev.Title.Value,
            location = ev.Location?.Value,
            visibility = ev.Visibility.ToString(),
            eventType = ev.EventType?.Value,
            description = ev.Description?.Value,
            timeZoneId = ev.TimeZoneId.Value,
            singleSchedule = ev.SingleSchedule == null ? null : (object)new
            {
                startUtc = ev.SingleSchedule.StartUtc.ToString("O"),
                durationMinutes = ev.SingleSchedule.DurationMinutes
            },
            recurringSchedule = ev.RecurringSchedule == null ? null : (object)new
            {
                anchorUtc = ev.RecurringSchedule.AnchorUtc.ToString("O"),
                durationMinutes = ev.RecurringSchedule.DurationMinutes,
                rule = BuildRecurrenceRule(ev.RecurringSchedule.RecurrenceRule)
            },
            exceptions = ev.Exceptions.Select(e => new
            {
                date = e.OccurrenceKey.Date.ToString(),
                time = e.OccurrenceKey.Time?.ToString(),
                type = e.Type.ToString(),
                @override = e.Override == null ? null : (object)new
                {
                    title = e.Override.Title?.Value,
                    location = e.Override.Location?.Value,
                    visibility = e.Override.Visibility?.ToString(),
                    startTime = e.Override.StartTime?.ToString(),
                    durationMinutes = e.Override.DurationMinutes,
                    alarmEnabled = e.Override.AlarmEnabled
                }
            }).ToList(),
            moves = ev.Moves.Select(m => new
            {
                date = m.OccurrenceKey.Date.ToString(),
                time = m.OccurrenceKey.Time?.ToString(),
                newDate = m.NewDate.ToString(),
                newStartTime = m.NewStartTime?.ToString(),
                newDurationMinutes = m.NewDurationMinutes,
                title = m.Title?.Value,
                location = m.Location?.Value,
                visibility = m.Visibility?.ToString()
            }).ToList(),
            alarm = ev.Alarm == null ? null : (object)new
            {
                isEnabled = ev.Alarm.IsEnabled,
                notify15Min = ev.Alarm.Notify15Min,
                notify5Min = ev.Alarm.Notify5Min,
                notify1Min = ev.Alarm.Notify1Min,
                notifyAtStart = ev.Alarm.NotifyAtStart
            },
            color = ev.ColorKey == Domain.ValueObjects.EventColorKey.Default ? null : ev.ColorKey.ToString(),
            version = ev.Version.Value,
            createdAt = ev.CreatedAt.ToString("O"),
            updatedAt = ev.UpdatedAt.ToString("O")
        };

        return System.Text.Json.JsonSerializer.Serialize(obj,
            new System.Text.Json.JsonSerializerOptions { WriteIndented = true });
    }

    /// <summary>
    /// A delete, move or undo that the server refused or could not take. Raised on the UI thread; the
    /// page tells the user (it used to escape the async click handler and end the app).
    /// </summary>
    public event Action<Exception>? WriteFailed;

    public async Task DeleteEntireEventAsync(string eventId)
    {
        if (_eventService.FindById(eventId)?.IsReadOnly == true) return;
        if (await TryWriteAsync(() => _eventService.DeleteEvent(eventId), reportFailure: true))
            RefreshAfterChange();
    }

    public async Task DeleteOccurrenceAsync(string eventId, OccurrenceLocalKey key)
    {
        if (await TryWriteAsync(() => _eventService.DeleteOccurrence(new SkipOccurrenceCommand(eventId, key)), reportFailure: true))
            RefreshAfterChange();
    }

    // One write at a time, on the thread pool: the repository contract is synchronous
    // (docs/decisions/ADR-0011), so a write waits for the server on a pool thread instead of the UI
    // thread (task #1148). Serialized so two quick drags of one event do not race each other's version.
    private readonly SemaphoreSlim _writeGate = new(1, 1);

    private async Task<bool> TryWriteAsync(Action write, bool reportFailure)
    {
        await _writeGate.WaitAsync();
        try
        {
            await Task.Run(write);
            return true;
        }
        catch (Exception ex)
        {
            if (reportFailure) WriteFailed?.Invoke(ex);
            return false;
        }
        finally
        {
            _writeGate.Release();
        }
    }

    // Confirms a week-view drag (move): keeps the event duration and applies the new
    // day + start time directly. Recurring events detach only the dragged occurrence.
    public async Task MoveEventOccurrenceAsync(
        string eventId, OccurrenceLocalKey? occurrenceKey,
        DateOnly newDate, int newStartMinute, int durationMinutes,
        DateOnly originalDate, int originalStartMinute, int originalEndMinute)
    {
        var duration = Math.Clamp(durationMinutes, 15, MinutesPerDay - 15);
        var startMinute = Math.Clamp(newStartMinute, 0, MinutesPerDay - 15);
        var endMinute = Math.Min(startMinute + duration, MinutesPerDay - 1);
        var hadMove = occurrenceKey != null && HasExistingMove(eventId, occurrenceKey);
        var entry = new DragUndoEntry(
            eventId, occurrenceKey, hadMove,
            originalDate, originalStartMinute, originalEndMinute,
            newDate, startMinute, endMinute);
        if (await ApplyOccurrenceRescheduleAsync(eventId, occurrenceKey, newDate, startMinute, endMinute))
            PushUndo(entry);
    }

    // Confirms a week-view resize: applies the new start/end time directly on the same day.
    public async Task ResizeEventOccurrenceAsync(
        string eventId, OccurrenceLocalKey? occurrenceKey,
        DateOnly date, int startMinute, int endMinute,
        int originalStartMinute, int originalEndMinute)
    {
        var start = Math.Clamp(startMinute, 0, MinutesPerDay - 15);
        var end = Math.Clamp(endMinute, start + 15, MinutesPerDay - 1);
        var hadMove = occurrenceKey != null && HasExistingMove(eventId, occurrenceKey);
        var entry = new DragUndoEntry(
            eventId, occurrenceKey, hadMove,
            date, originalStartMinute, originalEndMinute,
            date, start, end);
        if (await ApplyOccurrenceRescheduleAsync(eventId, occurrenceKey, date, start, end))
            PushUndo(entry);
    }

    // Returns true when the given recurring event already has a move override for the occurrence key.
    private bool HasExistingMove(string eventId, OccurrenceLocalKey occurrenceKey)
    {
        var ev = _eventService.FindById(eventId);
        return ev != null && ev.Moves.Any(m => m.OccurrenceKey.Equals(occurrenceKey));
    }

    public async Task UndoAsync()
    {
        if (!_undoStack.TryPop(out var entry)) return;
        bool success;
        // When the occurrence was not previously moved, undo must remove the move entry entirely
        // to restore it back into the series (not just reposition it at the original date/time).
        if (!entry.HadMoveBeforeDrag && entry.MoveKey != null)
            success = await CancelOccurrenceMoveAsync(entry.EventId, entry.MoveKey);
        else
            success = await ApplyOccurrenceRescheduleAsync(entry.EventId, entry.MoveKey, entry.BeforeDate, entry.BeforeStart, entry.BeforeEnd);
        if (success)
            _redoStack.Push(entry);
        NotifyUndoRedoChanged();
    }

    public async Task RedoAsync()
    {
        if (!_redoStack.TryPop(out var entry)) return;
        if (await ApplyOccurrenceRescheduleAsync(entry.EventId, entry.MoveKey, entry.AfterDate, entry.AfterStart, entry.AfterEnd))
            _undoStack.Push(entry);
        NotifyUndoRedoChanged();
    }

    private void PushUndo(DragUndoEntry entry)
    {
        _undoStack.Push(entry);
        _redoStack.Clear();
        NotifyUndoRedoChanged();
    }

    private void NotifyUndoRedoChanged()
    {
        OnPropertyChanged(nameof(CanUndo));
        OnPropertyChanged(nameof(CanRedo));
        UndoCommand.RaiseCanExecuteChanged();
        RedoCommand.RaiseCanExecuteChanged();
    }

    private const int MinutesPerDay = 24 * 60;

    // Returns true if the reschedule was applied successfully. An invalid reschedule (e.g. dragging an
    // already-overridden occurrence) or a refused one leaves the event unchanged, so the chip snaps
    // back to its original position.
    private async Task<bool> ApplyOccurrenceRescheduleAsync(
        string eventId, OccurrenceLocalKey? occurrenceKey,
        DateOnly date, int startMinute, int endMinute)
    {
        var ev = _eventService.FindById(eventId);
        if (ev == null) return false;
        if (ev.IsRecurring() && occurrenceKey == null) return false;

        var applied = await TryWriteAsync(() =>
        {
            if (ev.IsRecurring())
            {
                _eventService.MoveOccurrence(new MoveOccurrenceCommand(
                    eventId,
                    occurrenceKey!,
                    LocalDateValue.FromDateOnly(date),
                    ToLocalTime(startMinute),
                    ToLocalTime(endMinute),
                    null, null, null));
            }
            else
            {
                _eventService.RescheduleSingleEvent(new RescheduleSingleEventCommand(
                    eventId,
                    false,
                    date,
                    TimeSpan.FromMinutes(startMinute),
                    TimeSpan.FromMinutes(endMinute)));
            }
        }, reportFailure: false);
        if (applied) RefreshAfterChange();
        return applied;
    }

    // Removes the move override for an occurrence, restoring it to its canonical series position.
    // Returns true if the cancellation was applied successfully.
    private async Task<bool> CancelOccurrenceMoveAsync(string eventId, OccurrenceLocalKey occurrenceKey)
    {
        var applied = await TryWriteAsync(
            () => _eventService.CancelMoveOccurrence(new CancelMoveOccurrenceCommand(eventId, occurrenceKey)),
            reportFailure: false);
        if (applied) RefreshAfterChange();
        return applied;
    }

    private static LocalTimeValue ToLocalTime(int minuteOfDay)
        => new(minuteOfDay / 60, minuteOfDay % 60, 0);

    // Projects a canonical occurrence (event-timezone wall-clock) into the device's local
    // timezone for display, preserving the canonical key for editing/moving (docs/time-model.md §4).
    private static EventOccurrence ProjectForDisplay(CalendarEvent ev, EventOccurrence occ)
        => OccurrenceDisplayProjection.ToDisplayTimeZone(occ, ev.TimeZoneId.ToTimeZoneInfo(), TimeZoneInfo.Local);

    private void RefreshAfterChange()
    {
        var previousDate = _selectedCell?.Date;
        LoadMonth();
        LoadWeek();
        // LoadMonth always writes the month-format title; restore the range title for the
        // week-based views (the month view keeps the month title).
        if (IsWeekMode)
            MonthYearTitle = FormatWeekRangeTitle(_weekStartDate);
        else if (IsWeekdaysMode)
            MonthYearTitle = FormatWeekdaysRangeTitle(_weekStartDate);
        if (previousDate != null)
        {
            var newCell = DayCells.FirstOrDefault(c => c.Date.Equals(previousDate));
            if (newCell != null)
                SelectDay(newCell);
        }
    }

    private void Navigate(int step)
    {
        ClearSelection();

        if (IsWeekMode)
        {
            _weekStartDate = _weekStartDate.AddDays(step * 7);
            _month = new DateTime(_weekStartDate.Year, _weekStartDate.Month, 1);
            LoadWeek();
            MonthYearTitle = FormatWeekRangeTitle(_weekStartDate);
            return;
        }

        if (IsWeekdaysMode)
        {
            _weekStartDate = _weekStartDate.AddDays(step * 7);
            _month = new DateTime(_weekStartDate.Year, _weekStartDate.Month, 1);
            LoadWeek();
            MonthYearTitle = FormatWeekdaysRangeTitle(_weekStartDate);
            return;
        }

        _month = _month.AddMonths(step);
        _weekStartDate = _month.AddDays(-(int)_month.DayOfWeek);
        LoadMonth();
        LoadWeek();
    }

    private void GoToday()
    {
        ClearSelection();
        var today = Today;
        _month = new DateTime(today.Year, today.Month, 1);
        _weekStartDate = IsWeekdaysMode
            ? AlignToMonday(today)
            : today.AddDays(-(int)today.DayOfWeek);
        LoadMonth();
        LoadWeek();
        if (IsWeekMode)
            MonthYearTitle = FormatWeekRangeTitle(_weekStartDate);
        else if (IsWeekdaysMode)
            MonthYearTitle = FormatWeekdaysRangeTitle(_weekStartDate);
    }

    private void ClearSelection()
    {
        _selectedCell?.IsSelected = false;
        _selectedCell = null;
        HasSelectedDay = false;
        OnPropertyChanged(nameof(SelectedDate));
        SelectedDayHasNoEvents = false;
        SelectedDayIsHoliday = false;
        SelectedDayHolidayText = "";
        SelectedDayEvents.Clear();
    }

    private void SetDisplayMode(CalendarDisplayMode mode)
    {
        if (mode == CalendarDisplayMode.Weekdays && _displayMode != CalendarDisplayMode.Weekdays)
        {
            _weekStartDate = AlignToMonday(_weekStartDate);
        }
        DisplayMode = mode;
        if (mode == CalendarDisplayMode.Month)
        {
            MonthYearTitle = _month.ToString(AppResources.MonthYearFormat, AppResources.FormatCulture);
        }
        else if (mode == CalendarDisplayMode.Weekdays)
        {
            LoadWeek();
            MonthYearTitle = FormatWeekdaysRangeTitle(_weekStartDate);
            return;
        }
        else
        {
            MonthYearTitle = FormatWeekRangeTitle(_weekStartDate);
        }
    }

    private void BuildWeekScaffold()
    {
        WeekTimeSlots.Clear();
        for (var h = 0; h < 24; h++) WeekTimeSlots.Add(new WeekTimeSlot(h));
    }

    private void LoadWeek()
    {
        using var timing = ViewTiming.Start("view.load-week");
        WeekHeaderDays.Clear();
        WeekDayColumns.Clear();
        WeekAllDayEventBlocks.Clear();

        var dayCount = IsWeekdaysMode ? 5 : 7;
        var from = LocalDateValue.FromDateOnly(DateOnly.FromDateTime(_weekStartDate));
        var to = LocalDateValue.FromDateOnly(DateOnly.FromDateTime(_weekStartDate.AddDays(dayCount - 1)));

        var weekly = new Dictionary<int, List<CalendarEventItem>>();
        for (var i = 0; i < dayCount; i++) weekly[i] = [];

        var calendarCache = new Dictionary<string, BusinessCalendar>();
        BusinessCalendar? GetCalendar(string? id)
        {
            if (id == null) return null;
            if (!calendarCache.TryGetValue(id, out var cal))
            {
                var found = _calendarService.FindById(id);
                if (found != null) calendarCache[id] = cal = found;
            }
            return cal;
        }

        foreach (var ev in _eventService.FindByPeriod(from, to))
        {
            var calId = ev.RecurringSchedule?.RecurrenceRule.Adjustment?.CalendarId?.Value;
            var calendar = GetCalendar(calId);
            // Pad the expansion by a day on each side: after projecting to the viewer timezone a
            // boundary occurrence can land on a different local day, and a cross-midnight event can
            // spill into (or out of) the visible range. Each segment is then bucketed only if its
            // own day is in view.
            foreach (var canonical in _expander.Expand(ev, from.AddDays(-1), to.AddDays(1), calendar))
            {
                // Render in the viewer's (device) timezone while keeping the canonical key for
                // editing/moving (docs/time-model.md §4). Bucketing and the 24:00 split are done
                // in viewer-local coordinates.
                var occ = ProjectForDisplay(ev, canonical);
                var dayIdx = (int)(occ.Date.ToDateOnly().ToDateTime(TimeOnly.MinValue).Date - _weekStartDate.Date).TotalDays;
                var isRecurringEvent = ev.IsRecurring();
                var item = new CalendarEventItem(occ, isRecurringEvent);
                if (!item.IsAllDay && item.CrossesMidnight)
                {
                    // Split at the local 24:00 boundary: the first day runs start → 24:00, the
                    // remainder spills onto the next day from 00:00 (docs/time-model.md). Render
                    // whichever segment falls inside the view.
                    const int minutesPerDay = 24 * 60;
                    var firstDuration = minutesPerDay - occ.StartMinuteOfDay;
                    var secondDuration = occ.StartMinuteOfDay + occ.DurationMinutes - minutesPerDay;

                    if (dayIdx >= 0 && dayIdx < dayCount)
                    {
                        var firstOccurrence = new EventOccurrence(
                            occ.EventId, occ.Date, occ.StartTime, firstDuration,
                            occ.Title, occ.Location, occ.Visibility,
                            occ.IsMoved, occ.IsOverridden, occ.SeriesKey, occ.ColorKey, occ.AlarmEnabled, occ.Origin);
                        weekly[dayIdx].Add(new CalendarEventItem(firstOccurrence, isRecurringEvent));
                    }

                    if (dayIdx + 1 >= 0 && dayIdx + 1 < dayCount)
                    {
                        var secondOccurrence = new EventOccurrence(
                            occ.EventId,
                            LocalDateValue.FromDateOnly(occ.Date.ToDateOnly().AddDays(1)),
                            new LocalTimeValue(0, 0, 0), secondDuration,
                            occ.Title, occ.Location, occ.Visibility,
                            occ.IsMoved, occ.IsOverridden, occ.SeriesKey, occ.ColorKey, occ.AlarmEnabled, occ.Origin);
                        weekly[dayIdx + 1].Add(new CalendarEventItem(secondOccurrence, isRecurringEvent));
                    }
                }
                else if (dayIdx >= 0 && dayIdx < dayCount)
                {
                    weekly[dayIdx].Add(item);
                }
            }
        }

        var allDayInput = weekly.SelectMany(x => x.Value).Where(x => x.IsAllDay).ToList();
        foreach (var block in _weekAllDayLayoutStrategy.Layout(allDayInput, _weekStartDate))
            WeekAllDayEventBlocks.Add(block);

        // Add holiday blocks from enabled business calendars to the all-day lane.
        // Holidays occupy row 0; regular all-day event rows are shifted up by one when holidays exist.
        var enabledCalendars = _calendarService.FindAll().Where(c => c.IsEnabled).ToList();
        var holidayByDate = new Dictionary<string, string?>();
        foreach (var cal in enabledCalendars)
        {
            foreach (var h in cal.Holidays)
            {
                var key = h.Date.ToString();
                if (!holidayByDate.ContainsKey(key))
                    holidayByDate[key] = h.Name;
            }
        }

        var isDark = Helpers.ThemeHelper.IsDark;
        var holidayColor = isDark ? WinColors.GCalRedDark : WinColors.GCalRed;

        // Check whether any holiday falls within the displayed week.
        var hasHolidayThisWeek = Enumerable.Range(0, dayCount)
            .Select(i => LocalDateValue.FromDateOnly(DateOnly.FromDateTime(_weekStartDate.AddDays(i))).ToString())
            .Any(k => holidayByDate.ContainsKey(k));

        if (hasHolidayThisWeek)
        {
            // Shift existing all-day event blocks down by one row so holiday chips occupy row 0.
            var shifted = WeekAllDayEventBlocks.Select(b => new WeekAllDayEventBlock
            {
                EventId = b.EventId,
                OccurrenceKey = b.OccurrenceKey,
                StartDate = b.StartDate,
                EndDate = b.EndDate,
                LeftColumn = b.LeftColumn,
                WidthColumns = b.WidthColumns,
                Row = b.Row + 1,
                Title = b.Title,
                BackgroundColor = b.BackgroundColor,
                LeftRatio = b.LeftRatio,
                WidthRatio = b.WidthRatio,
                IsHoliday = b.IsHoliday,
                IsRecurring = b.IsRecurring,
                Origin = b.Origin,
                IsModifiedOccurrence = b.IsModifiedOccurrence,
            }).ToList();
            WeekAllDayEventBlocks.Clear();
            foreach (var b in shifted) WeekAllDayEventBlocks.Add(b);
        }

        for (var i = 0; i < dayCount; i++)
        {
            var date = _weekStartDate.AddDays(i);
            var dateVal = LocalDateValue.FromDateOnly(DateOnly.FromDateTime(date));
            if (!holidayByDate.TryGetValue(dateVal.ToString(), out var holidayName)) continue;

            WeekAllDayEventBlocks.Add(new WeekAllDayEventBlock
            {
                EventId = $"$holiday:{dateVal}",
                OccurrenceKey = null,
                StartDate = date,
                EndDate = date,
                LeftColumn = i,
                WidthColumns = 1,
                Row = 0,
                Title = holidayName ?? "",
                BackgroundColor = holidayColor,
                LeftRatio = i / (double)dayCount,
                WidthRatio = 1.0 / dayCount,
                IsHoliday = true,
            });
        }

        var holidayDates = holidayByDate.Keys.ToHashSet();

        for (var i = 0; i < dayCount; i++)
        {
            var date = _weekStartDate.AddDays(i);
            var header = date.ToString("ddd M/d", AppResources.FormatCulture);
            WeekHeaderDays.Add(header);
            var isHoliday = holidayDates.Contains(
                LocalDateValue.FromDateOnly(DateOnly.FromDateTime(date)).ToString());

            var isToday = date.Date == _today;
            var col = new WeekDayColumn(
                header, date, isHoliday, isToday, isPast: date.Date < _today);
            for (var h = 0; h < 24; h++)
            {
                col.GuideLines.Add(new HourGuideLine(h));
                col.GuideLines.Add(new HalfHourGuideLine(h));
            }
            foreach (var b in _weekEventLayoutStrategy.Layout(weekly[i])) col.EventBlocks.Add(b);
            WeekDayColumns.Add(col);
        }

        OnPropertyChanged(nameof(WeekCanvasHeight));
        OnPropertyChanged(nameof(IsCurrentWeek));
        OnPropertyChanged(nameof(WeekStartDate));
        OnPropertyChanged(nameof(WeekAllDayLaneHeight));
    }

    // Weeks run Sun..Sat internally; the weekdays view shows the Mon..Fri inside that
    // same week, so a Sunday start moves FORWARD one day (not back to last week's Monday).
    private static DateTime AlignToMonday(DateTime date) =>
        date.DayOfWeek == DayOfWeek.Sunday
            ? date.AddDays(1)
            : date.AddDays(-(((int)date.DayOfWeek + 6) % 7));

    private static string FormatWeekdaysRangeTitle(DateTime weekStartDate)
    {
        var weekEndDate = weekStartDate.AddDays(4);
        return $"{weekStartDate:yyyy/MM/dd (ddd)} - {weekEndDate:yyyy/MM/dd (ddd)}";
    }

    private static string FormatWeekRangeTitle(DateTime weekStartDate)
    {
        var weekEndDate = weekStartDate.AddDays(6);
        return $"{weekStartDate:yyyy/MM/dd (ddd)} - {weekEndDate:yyyy/MM/dd (ddd)}";
    }

    private void LoadMonth()
    {
        using var timing = ViewTiming.Start("view.load-month");
        MonthYearTitle = _month.ToString(AppResources.MonthYearFormat, AppResources.FormatCulture);

        var today = LocalDateValue.FromDateOnly(DateOnly.FromDateTime(Today));
        var monthFrom = LocalDateValue.FromDateOnly(DateOnly.FromDateTime(_month));
        var monthTo = LocalDateValue.FromDateOnly(
            DateOnly.FromDateTime(_month.AddMonths(1).AddDays(-1)));

        var byDate = new Dictionary<string, List<EventOccurrence>>();

        var calendarCache = new Dictionary<string, BusinessCalendar>();
        BusinessCalendar? GetCalendar(string? id)
        {
            if (id == null) return null;
            if (!calendarCache.TryGetValue(id, out var cal))
            {
                var found = _calendarService.FindById(id);
                if (found != null) calendarCache[id] = cal = found;
            }
            return cal;
        }

        foreach (var ev in _eventService.FindByPeriod(monthFrom, monthTo))
        {
            var calId = ev.RecurringSchedule?.RecurrenceRule.Adjustment?.CalendarId?.Value;
            var calendar = GetCalendar(calId);

            // Pad by a day on each side: projecting to the viewer timezone can move a boundary
            // occurrence onto an adjacent local day (only the visible cells are read afterwards).
            foreach (var canonical in _expander.Expand(ev, monthFrom.AddDays(-1), monthTo.AddDays(1), calendar))
            {
                var occ = ProjectForDisplay(ev, canonical);
                var key = occ.Date.ToString();
                if (!byDate.TryGetValue(key, out var list))
                    byDate[key] = list = [];
                list.Add(occ);
            }
        }

        // Sort: all-day first (00:00 + 24h), then by start time
        static bool IsAllDay(EventOccurrence o) => o.StartMinuteOfDay == 0 && o.DurationMinutes == 24 * 60;
        foreach (var list in byDate.Values)
        {
            list.Sort((a, b) =>
            {
                var aAllDay = IsAllDay(a);
                var bAllDay = IsAllDay(b);
                if (aAllDay != bAllDay) return aAllDay ? -1 : 1;
                return a.StartTime.CompareTo(b.StartTime);
            });
        }

        // Collect holidays from enabled business calendars for display
        var holidayByDate = new Dictionary<string, string?>();
        foreach (var cal in _calendarService.FindAll().Where(c => c.IsEnabled))
        {
            foreach (var h in cal.Holidays)
            {
                var key = h.Date.ToString();
                if (!holidayByDate.ContainsKey(key))
                    holidayByDate[key] = h.Name;
            }
        }

        DayCells.Clear();

        // Grid starts from the Sunday of the week containing the 1st of the month
        var gridStart = _month.AddDays(-(int)_month.DayOfWeek);

        for (var i = 0; i < 42; i++)
        {
            var date = gridStart.AddDays(i);
            var dateVal = LocalDateValue.FromDateOnly(DateOnly.FromDateTime(date));
            byDate.TryGetValue(dateVal.ToString(), out var evts);
            holidayByDate.TryGetValue(dateVal.ToString(), out var holidayName);
            var isHoliday = holidayByDate.ContainsKey(dateVal.ToString());

            DayCells.Add(new CalendarDayCell
            {
                Date = dateVal,
                IsToday = dateVal.Equals(today),
                IsPast = dateVal < today,
                IsCurrentMonth = date.Month == _month.Month,
                Events = (IReadOnlyList<EventOccurrence>?)evts ?? [],
                IsHoliday = isHoliday,
                HolidayName = holidayName,
            });
        }

        UpdateDayCellChipCount();
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    private void OnPropertyChanged([CallerMemberName] string? name = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
