using Microsoft.UI.Dispatching;
using NolumiaScheduler.Infrastructure.Diagnostics;
using NolumiaScheduler.Infrastructure.Server;

namespace NolumiaScheduler.WinUI.Presentation.Services;

/// <summary>
/// Reads the server copy again at startup and every <see cref="Interval"/> (server ADR-0054 decision 7;
/// writes refresh their own event). Started on the UI thread: the store reads, compares and rebuilds on
/// the thread pool and comes back to the UI thread only to swap the copy in and raise its change notification. A failed read only means the copy stays as it is.
/// Each round is noted in <see cref="SyncActivity"/> for the sync status window.
/// </summary>
public sealed class ServerRefreshHost(ServerCalendarStore store, SyncActivity activity) : IDisposable
{
    public static readonly TimeSpan Interval = TimeSpan.FromMinutes(5);

    private readonly ServerCalendarStore _store = store;
    private readonly SyncActivity _activity = activity;
    private DispatcherQueueTimer? _timer;
    private Task<bool>? _current;

    public void Start()
    {
        _timer = DispatcherQueue.GetForCurrentThread().CreateTimer();
        _timer.Interval = Interval;
        _timer.Tick += (_, _) => _ = RefreshAsync("timer");
        _timer.Start();
        _ = RefreshAsync("startup");
    }

    /// <summary>Reads now (after an Outlook send, or the sync status window's button). Call on the UI thread.</summary>
    public void RefreshNow(string reason) => _ = RefreshAsync(reason);

    /// <summary>
    /// Reads now and says whether it worked (the "Sync now" command). If a read is already running, waits
    /// for that one instead of starting another. Call on the UI thread.
    /// </summary>
    public Task<bool> RefreshNowAsync(string reason) => RefreshAsync(reason);

    // Runs on the UI thread only, so checking and setting _current needs no lock. A finished task is
    // never reused: RunAsync may complete synchronously, before the assignment below.
    private Task<bool> RefreshAsync(string reason)
    {
        if (_current is { IsCompleted: false } running) return running;
        _current = RunAsync(reason);
        return _current;
    }

    private async Task<bool> RunAsync(string reason)
    {
        try
        {
            var failuresBefore = _activity.ServerReadFailures;
            var failingSince = _activity.ServerReadFailingSince;
            var result = await _store.RefreshAsync(CancellationToken.None);
            _activity.ServerRead(reason, true);
            LogTimings(reason, result);
            if (failuresBefore > 0)
            {
                AppLog.Current.Info(AppLogCategories.Server,
                    $"Read the Scheduler server again ({reason}) after {failuresBefore} failed read(s) in a row since {Utc(failingSince)}.");
            }
            return true;
        }
        catch (ServerException ex)
        {
            Failed(reason, ex, error: false);
            return false;
        }
        catch (Exception ex)
        {
            Failed(reason, ex, error: true);
            return false;
        }
    }

    // Where a refresh spent its time (task #1148). A quiet round is only worth a debug line; a change
    // or a slow round is kept.
    private static void LogTimings(string reason, ServerRefreshResult result)
    {
        var message = $"Refresh ({reason}) {result.Describe()}";
        if (result.Changed || result.Discarded || result.Total >= SlowRefresh)
            AppLog.Current.Info(AppLogCategories.Performance, message);
        else
            AppLog.Current.Debug(AppLogCategories.Performance, message);
    }

    private static readonly TimeSpan SlowRefresh = TimeSpan.FromSeconds(3);

    // Says which call failed and what came back (SyncActivity.Describe), how long the copy has not been
    // refreshed and how many rounds in a row have failed, so one log line explains a stale calendar.
    private void Failed(string reason, Exception ex, bool error)
    {
        var description = SyncActivity.Describe(ex);
        _activity.ServerRead(reason, false, description);
        var message =
            $"Could not read the Scheduler server ({reason}); showing the local copy. {description}. " +
            $"Failed {_activity.ServerReadFailures} time(s) in a row since {Utc(_activity.ServerReadFailingSince)}; " +
            $"last successful read {Utc(_store.FetchedAt)}.";
        if (error) AppLog.Current.Error(AppLogCategories.Server, message, ex);
        else AppLog.Current.Warning(AppLogCategories.Server, message, ex);
    }

    private static string Utc(DateTimeOffset? moment)
        => moment is { } m ? m.UtcDateTime.ToString("yyyy-MM-dd HH:mm:ss 'UTC'", System.Globalization.CultureInfo.InvariantCulture) : "never";

    public void Dispose() => _timer?.Stop();
}
