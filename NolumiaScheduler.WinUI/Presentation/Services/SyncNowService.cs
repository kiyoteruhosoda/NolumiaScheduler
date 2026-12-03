namespace NolumiaScheduler.WinUI.Presentation.Services;

/// <summary>What "Sync now" did.</summary>
public enum SyncNowOutcome
{
    /// <summary>The server copy was read again.</summary>
    Synced,

    /// <summary>The server could not be read (offline, refused or not signed in); the calendar keeps the copy it has.</summary>
    Failed,

    /// <summary>This PC's events are not on the server yet, so there is nothing to sync.</summary>
    Unavailable,
}

/// <summary>
/// "Sync now" from the main window and the tray: sends the Outlook feed (which reads the server again
/// once it is sent) and reads the server copy, without waiting for the next 5-minute round.
/// The sync status window keeps its two separate buttons for looking into one side at a time.
/// </summary>
public sealed class SyncNowService(ExternalCalendarSyncHost outlook, ServerRefreshHost? refresh)
{
    /// <summary>False until this PC's events were moved to the server (no <see cref="ServerRefreshHost"/>).</summary>
    public bool IsAvailable => refresh is not null;

    /// <summary>Call on the UI thread.</summary>
    public async Task<SyncNowOutcome> SyncAsync(string reason)
    {
        if (refresh is null) return SyncNowOutcome.Unavailable;

        // Fire and forget: the send runs in the background and does nothing while sending is disabled.
        outlook.SyncNow();
        return await refresh.RefreshNowAsync(reason) ? SyncNowOutcome.Synced : SyncNowOutcome.Failed;
    }
}
