namespace NolumiaScheduler.Presentation.Services;

/// <summary>
/// Lets view models time their redraws without depending on Infrastructure: the app points
/// <see cref="Install"/> at its operation trace at startup, so a UI stall log can say which redraw
/// was running (task #1148). Until then it does nothing.
/// </summary>
public static class ViewTiming
{
    private sealed class NoTiming : IDisposable
    {
        public static readonly NoTiming Instance = new();
        public void Dispose() { }
    }

    private static Func<string, IDisposable> _begin = _ => NoTiming.Instance;

    /// <summary>Starts timing a named piece of view work; dispose the result when it ends.</summary>
    public static IDisposable Start(string name) => Volatile.Read(ref _begin)(name);

    /// <summary>Installs the timer. Called once by the app at startup.</summary>
    public static void Install(Func<string, IDisposable> begin) => Volatile.Write(ref _begin, begin);
}
