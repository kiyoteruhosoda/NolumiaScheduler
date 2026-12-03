using System.Diagnostics;
using Microsoft.UI.Dispatching;
using Microsoft.Windows.AppNotifications;
using NolumiaScheduler.Infrastructure.Diagnostics;
using NolumiaScheduler.Infrastructure.Server;
using NolumiaScheduler.Presentation.Resources.Strings;

namespace NolumiaScheduler.WinUI.Presentation.Services;

/// <summary>
/// Makes a lost server sign-in hard to miss. Once this PC's events live on the server, an expired sign-in
/// means nothing is read, saved or sent any more, and it used to show only in Settings and in the sync
/// status window. This host tells the main window and the tray (through <see cref="Changed"/>) and, when
/// the sign-in service refuses the stored sign-in while the app runs, shows a toast that stays until
/// dismissed. Signing in from any of those places goes through <see cref="SignInAsync"/>, which syncs
/// right after.
/// </summary>
public sealed class SignInAlertHost(ServerConnection server, SyncNowService syncNow) : IDisposable
{
    /// <summary>Argument of the toast and its button; App routes it back to <see cref="SignInAsync"/>.</summary>
    public const string SignInArgument = "action=signin";

    private DispatcherQueue? _dispatcher;

    /// <summary>The sign-in state or <see cref="IsSigningIn"/> changed. Raised on the UI thread.</summary>
    public event EventHandler? Changed;

    /// <summary>
    /// The app works from the server and holds no sign-in, so nothing syncs. False before this PC's
    /// events were moved to the server: the app then works without signing in.
    /// </summary>
    public bool NeedsSignIn => !server.SignIn.IsSignedIn && ServerEventMigrator.IsMigrated(server.DataDirectory);

    /// <summary>A sign-in started here is waiting for the browser.</summary>
    public bool IsSigningIn { get; private set; }

    /// <summary>Call on the UI thread once, at launch.</summary>
    public void Start()
    {
        _dispatcher = DispatcherQueue.GetForCurrentThread();
        server.SignIn.Changed += OnSignInChanged;
        server.SignIn.Expired += OnSignInExpired;
        if (NeedsSignIn)
        {
            AppLog.Current.Warning(AppLogCategories.Server,
                "Not signed in to the Scheduler server at startup; showing the sign-in banner.");
        }
    }

    /// <summary>
    /// Signs in through the browser, then syncs at once. Returns null on success, otherwise the reason in
    /// the app language. Call on the UI thread.
    /// </summary>
    public async Task<string?> SignInAsync()
    {
        if (IsSigningIn) return null;
        IsSigningIn = true;
        Changed?.Invoke(this, EventArgs.Empty);
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(5));
            await server.SignIn.SignInAsync(
                uri => Process.Start(new ProcessStartInfo { FileName = uri.AbsoluteUri, UseShellExecute = true }),
                timeout.Token,
                SignInTexts.Page());
            AppLog.Current.Info(AppLogCategories.Server, "Signed in to the Scheduler server; syncing now.");
            _ = syncNow.SyncAsync("signed in");
            return null;
        }
        catch (Exception ex)
        {
            AppLog.Current.Warning(AppLogCategories.Server, "Signing in to the Scheduler server failed.", ex);
            return SignInTexts.Describe(ex);
        }
        finally
        {
            IsSigningIn = false;
            Changed?.Invoke(this, EventArgs.Empty);
        }
    }

    // SignInSession raises its events on whichever thread asked for a token (often a background send).
    private void OnSignInChanged(object? sender, EventArgs e)
        => _dispatcher?.TryEnqueue(() => Changed?.Invoke(this, EventArgs.Empty));

    private void OnSignInExpired(object? sender, EventArgs e)
    {
        AppLog.Current.Warning(AppLogCategories.Server,
            "The Scheduler server sign-in expired (the stored sign-in was refused); asking the user to sign in again.");
        _dispatcher?.TryEnqueue(ShowExpiredToast);
    }

    private void ShowExpiredToast()
    {
        if (!NeedsSignIn) return;
        try
        {
            // scenario="reminder" keeps the toast on screen until the user acts on it, instead of
            // sliding into the notification centre after a few seconds unseen.
            var xml =
                $"<toast scenario=\"reminder\" launch=\"{SignInArgument}\">" +
                "<visual><binding template=\"ToastGeneric\">" +
                $"<text>{XmlEscape(AppResources.SignInExpiredToastTitle)}</text>" +
                $"<text>{XmlEscape(AppResources.SignInExpiredToastBody)}</text>" +
                "</binding></visual>" +
                "<actions>" +
                $"<action content=\"{XmlEscape(AppResources.SignInExpiredSignInButton)}\" arguments=\"{SignInArgument}\" activationType=\"foreground\"/>" +
                $"<action content=\"{XmlEscape(AppResources.SignInExpiredToastLater)}\" arguments=\"dismiss\" activationType=\"system\"/>" +
                "</actions>" +
                "<audio src=\"ms-winsoundevent:Notification.Reminder\"/></toast>";
            AppNotificationManager.Default.Show(new AppNotification(xml));
        }
        catch (Exception ex)
        {
            AppLog.Current.Warning(AppLogCategories.Server, "The sign-in expired toast could not be shown.", ex);
        }
    }

    private static string XmlEscape(string value)
        => value.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;")
                .Replace("\"", "&quot;").Replace("'", "&apos;");

    public void Dispose()
    {
        server.SignIn.Changed -= OnSignInChanged;
        server.SignIn.Expired -= OnSignInExpired;
    }
}
