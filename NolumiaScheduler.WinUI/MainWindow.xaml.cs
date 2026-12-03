using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;
using NolumiaScheduler.Application.Services;
using NolumiaScheduler.Domain.Repositories;
using NolumiaScheduler.Domain.Services;
using NolumiaScheduler.Presentation.Resources.Strings;
using NolumiaScheduler.Presentation.Services;
using NolumiaScheduler.WinUI.Helpers;
using NolumiaScheduler.WinUI.Presentation.Pages;
using NolumiaScheduler.WinUI.Presentation.Services;
using System.ComponentModel;

namespace NolumiaScheduler.WinUI;

public sealed partial class MainWindow : Window, INotifyPropertyChanged
{
    private bool _canGoBack;
    public bool CanGoBack
    {
        get => _canGoBack;
        private set
        {
            _canGoBack = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(CanGoBack)));
        }
    }

    private bool _suppressNavChange;

    public event PropertyChangedEventHandler? PropertyChanged;

    public MainWindow()
    {
        InitializeComponent();

        // Apply the Mica backdrop from code-behind. Setting Window.SystemBackdrop
        // via XAML throws a generic XamlParseException at InitializeComponent in
        // self-contained / unpackaged Release builds, so configure it here where
        // the type is activated through the normal CLR path. Guarded so machines
        // without Mica support simply keep the default window background.
        if (Microsoft.UI.Composition.SystemBackdrops.MicaController.IsSupported())
        {
            SystemBackdrop = new Microsoft.UI.Xaml.Media.MicaBackdrop();
        }

        // Localized nav item labels
        MonthNavItem.Content        = AppResources.MonthViewLabel;
        WeekNavItem.Content         = AppResources.WeekViewLabel;
        WeekdaysNavItem.Content     = AppResources.WeekdaysViewLabel;
        SyncStatusNavItem.Content   = AppResources.SyncStatusTitle;
        SyncNowNavItem.Content      = AppResources.SyncNowLabel;
        SyncNowNavItem.Visibility   = App.Services.GetRequiredService<SyncNowService>().IsAvailable
            ? Visibility.Visible
            : Visibility.Collapsed;
        SignInInfoBar.Title         = AppResources.SignInExpiredBannerTitle;
        SignInInfoBar.Message       = AppResources.SignInExpiredBannerMessage;

        NavigationService.Instance.Initialize(ContentFrame);

        ContentFrame.Navigated += OnFrameNavigated;

        // Open the view chosen in Settings (Month / Week / Weekdays); Week is the default.
        var startupView = App.Services.GetRequiredService<IAppSettingsRepository>().GetStartupView();
        var (startupNavItem, startupParam) = startupView switch
        {
            "Month"    => (MonthNavItem, "Month"),
            "Weekdays" => (WeekdaysNavItem, "Weekdays"),
            _          => (WeekNavItem, "Week"),
        };
        NavView.SelectedItem = startupNavItem;
        ContentFrame.Navigate(typeof(CalendarPage), startupParam);

        // Intercept close to minimize to tray instead
        AppWindow.Closing += OnAppWindowClosing;

        // Intercept minimize to hide to tray
        ((Microsoft.UI.Windowing.OverlappedPresenter)AppWindow.Presenter).IsMinimizable = true;
        AppWindow.Changed += OnAppWindowChanged;
    }

    private bool _wasMinimized;

    private void OnAppWindowChanged(Microsoft.UI.Windowing.AppWindow sender, Microsoft.UI.Windowing.AppWindowChangedEventArgs args)
    {
        if (!args.DidPresenterChange && !args.DidSizeChange) return;

        var presenter = (Microsoft.UI.Windowing.OverlappedPresenter)sender.Presenter;
        if (presenter.State == Microsoft.UI.Windowing.OverlappedPresenterState.Minimized && !_wasMinimized)
        {
            _wasMinimized = true;
            sender.Hide();
            MinimizedToTray?.Invoke(this, EventArgs.Empty);
        }
        else if (presenter.State != Microsoft.UI.Windowing.OverlappedPresenterState.Minimized)
        {
            _wasMinimized = false;
        }
    }

    private bool _forceClose;

    public void ForceClose()
    {
        _forceClose = true;
        Close();
    }

    private void OnAppWindowClosing(Microsoft.UI.Windowing.AppWindow sender, Microsoft.UI.Windowing.AppWindowClosingEventArgs args)
    {
        if (_forceClose) return;
        args.Cancel = true;
        this.AppWindow.Hide();
        MinimizedToTray?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Raised when the window is hidden to tray (close or minimize).</summary>
    public event EventHandler? MinimizedToTray;

    private void OnFrameNavigated(object sender, NavigationEventArgs e)
    {
        CanGoBack = ContentFrame.CanGoBack;

        _suppressNavChange = true;
        if (e.SourcePageType == typeof(CalendarPage))
            NavView.SelectedItem = (e.Parameter as string) switch
            {
                "Month"    => MonthNavItem,
                "Weekdays" => WeekdaysNavItem,
                _          => WeekNavItem,
            };
        _suppressNavChange = false;
    }

    private void OnNavItemInvoked(NavigationView sender, NavigationViewItemInvokedEventArgs args)
    {
        if (_suppressNavChange) return;

        if (args.IsSettingsInvoked)
        {
            ContentFrame.Navigate(typeof(SettingsPage));
            return;
        }

        if (args.InvokedItemContainer is NavigationViewItem item)
        {
            switch (item.Tag as string)
            {
                case "Month":
                    ContentFrame.Navigate(typeof(CalendarPage), "Month");
                    break;
                case "Week":
                    ContentFrame.Navigate(typeof(CalendarPage), "Week");
                    break;
                case "Weekdays":
                    ContentFrame.Navigate(typeof(CalendarPage), "Weekdays");
                    break;
                case "SyncStatus":
                    OpenSyncStatusWindow();
                    break;
                case "SyncNow":
                    _ = SyncNowAsync();
                    break;
            }
        }
    }

    private SignInAlertHost? _signInAlert;

    /// <summary>Shows the lost-sign-in banner and keeps it in step with the sign-in (called once by App).</summary>
    public void StartSignInAlert(SignInAlertHost alert)
    {
        _signInAlert = alert;
        alert.Changed += (_, _) => ApplySignInState();
        ApplySignInState();
    }

    private void ApplySignInState()
    {
        if (_signInAlert is not { } alert) return;
        var needed = alert.NeedsSignIn;
        SignInInfoBar.IsOpen = needed;
        SignInInfoBarButton.Content = alert.IsSigningIn ? AppResources.SettingsSigningIn : AppResources.SignInExpiredSignInButton;
        SignInInfoBarButton.IsEnabled = !alert.IsSigningIn;
        // The title bar and the taskbar button say it too, so it shows even with another app in front.
        Title = needed
            ? string.Format(AppResources.FormatCulture, AppResources.MainWindowTitleSignInNeeded, "NolumiaScheduler")
            : "NolumiaScheduler";
        if (needed && SyncInfoBar.IsOpen && SyncInfoBar.Severity == InfoBarSeverity.Success)
            SyncInfoBar.IsOpen = false;
    }

    private void OnSignInInfoBarClick(object sender, RoutedEventArgs e) => _ = SignInAsync();

    /// <summary>Signs in through the browser (banner, tray, toast) and says so if it fails. Call on the UI thread.</summary>
    public async Task SignInAsync()
    {
        if (_signInAlert is not { } alert) return;
        var error = await alert.SignInAsync();
        if (error is not null)
            ShowSyncResult(InfoBarSeverity.Error, string.Format(AppResources.FormatCulture, AppResources.SettingsServerError, error));
    }

    private bool _syncing;

    /// <summary>"Sync now" from the menu or the tray. Asks to sign in first when the sign-in was lost. Call on the UI thread.</summary>
    public async Task SyncNowAsync()
    {
        if (_syncing) return;
        if (_signInAlert?.NeedsSignIn == true)
        {
            // Nothing can sync without it; signing in syncs right after.
            await SignInAsync();
            return;
        }

        _syncing = true;
        SyncNowNavItem.IsEnabled = false;
        ShowSyncResult(InfoBarSeverity.Informational, AppResources.SyncNowRunning, closable: false);
        try
        {
            var outcome = await App.Services.GetRequiredService<SyncNowService>().SyncAsync("sync now");
            switch (outcome)
            {
                case SyncNowOutcome.Synced:
                    ShowSyncResult(InfoBarSeverity.Success, string.Format(AppResources.FormatCulture,
                        AppResources.SyncNowDone, DateTime.Now.ToString("t", AppResources.FormatCulture)));
                    break;
                case SyncNowOutcome.Failed when _signInAlert?.NeedsSignIn == true:
                    // The sign-in ran out during this sync: the banner says what to do.
                    SyncInfoBar.IsOpen = false;
                    break;
                case SyncNowOutcome.Failed:
                    ShowSyncResult(InfoBarSeverity.Error, AppResources.SyncNowFailed);
                    break;
                default:
                    SyncInfoBar.IsOpen = false;
                    break;
            }
        }
        finally
        {
            _syncing = false;
            SyncNowNavItem.IsEnabled = true;
        }
    }

    private void ShowSyncResult(InfoBarSeverity severity, string message, bool closable = true)
    {
        SyncInfoBar.Severity = severity;
        SyncInfoBar.Message = message;
        SyncInfoBar.IsClosable = closable;
        SyncInfoBar.IsOpen = true;
    }

    private SyncStatusWindow? _syncStatusWindow;

    private void OpenSyncStatusWindow()
    {
        if (_syncStatusWindow is null)
        {
            _syncStatusWindow = new SyncStatusWindow(App.Services);
            _syncStatusWindow.Closed += (_, _) => _syncStatusWindow = null;
        }
        _syncStatusWindow.Activate();
    }

    private void OnBackRequested(NavigationView sender, NavigationViewBackRequestedEventArgs args)
        => NavigationService.Instance.GoBack();

    private void OnNavigationFailed(object sender, NavigationFailedEventArgs e)
        => throw e.Exception;

}
