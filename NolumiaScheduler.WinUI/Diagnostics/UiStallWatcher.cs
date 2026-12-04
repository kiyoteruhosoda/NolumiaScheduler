using Microsoft.UI.Dispatching;
using NolumiaScheduler.Infrastructure.Diagnostics;

namespace NolumiaScheduler.WinUI.Diagnostics;

/// <summary>
/// Logs every time the UI thread is blocked for longer than <see cref="UiStallDetector.DefaultThreshold"/>,
/// with how long and what the app was running on it (task #1148: "the window freezes for a while
/// when I bring it to the front"). <see cref="AppHealthMonitor"/> only reports hangs over 30 seconds.
/// </summary>
internal sealed class UiStallWatcher : IDisposable
{
    private static readonly TimeSpan SampleInterval = TimeSpan.FromMilliseconds(100);

    /// <summary>Stalls at least this long also reach the Windows event log (Warning).</summary>
    private static readonly TimeSpan WarningThreshold = TimeSpan.FromSeconds(2);

    private readonly IAppLog _log;
    private readonly OperationTrace _trace;
    private readonly UiStallDetector _detector;
    private readonly Timer _timer;

    /// <param name="dispatcherQueue">The UI dispatcher whose responsiveness is watched.</param>
    public UiStallWatcher(IAppLog log, OperationTrace trace, DispatcherQueue dispatcherQueue)
    {
        _log = log;
        _trace = trace;
        _detector = new UiStallDetector(
            ping => dispatcherQueue.TryEnqueue(() => ping()),
            OnStall,
            tickSource: () => trace.Now);
        _timer = new Timer(_ => Sample(), null, SampleInterval, SampleInterval);
    }

    private void Sample()
    {
        try
        {
            _detector.Sample();
        }
        catch (Exception ex)
        {
            // A throwing timer callback would take the process down.
            _log.Error(AppLogCategories.Performance, "UI stall sampling failed.", ex);
        }
    }

    // Runs on the UI thread right after the stall; the description and the file write go to the
    // thread pool so reporting a stall does not add to it.
    private void OnStall(UiStall stall)
    {
        var endedAt = DateTimeOffset.Now;
        ThreadPool.QueueUserWorkItem(_ =>
        {
            try
            {
                var message = UiStallDetector.Describe(stall, _trace, endedAt);
                if (stall.Duration >= WarningThreshold) _log.Warning(AppLogCategories.Performance, message);
                else _log.Info(AppLogCategories.Performance, message);
            }
            catch (Exception ex)
            {
                _log.Error(AppLogCategories.Performance, "Could not report a UI stall.", ex);
            }
        });
    }

    public void Dispose() => _timer.Dispose();
}
