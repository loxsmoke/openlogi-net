using System;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform;
using Avalonia.Threading;
using OpenLogi.App.Tray;
using OpenLogi.App.ViewModels;
using OpenLogi.Core.Actions;
using OpenLogi.Core.Localization;

namespace OpenLogi.App.Views;

public partial class MainWindow : Window
{
    private TrayIcon? _tray;
    private NativeMenuItem? _trayOpenItem;
    private NativeMenuItem? _trayQuitItem;
    // Per-device battery icons. While any are showing they also carry the Open/Quit
    // menu and click-to-restore, so the plain app icon stays hidden; it comes back
    // the moment they go (device unplugged while the window is hidden).
    private TrayBatteryIcons? _batteryTray;
    // An update offer pins the plain icon (with its tooltip) until the window is restored.
    private bool _updateOfferPending;
    // True between HideToTray and RestoreFromTray (Window.IsVisible is also false
    // before the first Show, which must not put an icon in the tray).
    private bool _hiddenToTray;
    // Set once the user confirmed quitting (or quit from the tray menu), so the
    // resumed close isn't intercepted again.
    private bool _exitConfirmed;
    // Guards against stacking dialogs when the close button is clicked repeatedly.
    private bool _exitPromptOpen;
    private bool _startHiddenApplied;
    // Once the user has dragged the window to a size, it is no longer fitted to the Buttons tab.
    private bool _userSized;
    private string? _lastTrayUpdateVersion;
    private MainWindowViewModel? _subscribedViewModel;
    private readonly string? _appVersion;

    public bool StartHiddenToTray { get; init; }

    public MainWindow()
    {
        InitializeComponent();
        _appVersion = System.Reflection.Assembly.GetExecutingAssembly().GetName().Version?.ToString(3);
        UpdateTitle();
        Loc.Current.PropertyChanged += OnCultureChanged;
        InitTray();
        DataContextChanged += OnDataContextChanged;
        Opened += OnOpened;

        Resized += (_, e) => _userSized |= e.Reason == WindowResizeReason.User;
        if (this.FindControl<ScrollViewer>("ButtonsScroller") is { } scroller)
            scroller.PropertyChanged += (_, e) =>
            {
                if (e.Property == ScrollViewer.ExtentProperty || e.Property == ScrollViewer.ViewportProperty)
                    Dispatcher.UIThread.Post(() => FitToButtonsTab(scroller), DispatcherPriority.Background);
            };
    }

    /// <summary>
    /// How much bigger a window must get for content of size <paramref name="extent"/>
    /// to show in a <paramref name="viewport"/> without scrolling, when the window is
    /// <paramref name="window"/> now and may be at most <paramref name="max"/>.
    /// Never negative: the window is only ever grown.
    /// </summary>
    public static Size GrowthToFit(Size extent, Size viewport, Size window, Size max)
    {
        static double Grow(double extent, double viewport, double window, double max)
        {
            var missing = extent - viewport;
            return missing < 0.5 ? 0 : Math.Max(0, Math.Min(Math.Ceiling(missing), max - window));
        }
        return new Size(Grow(extent.Width, viewport.Width, window.Width, max.Width),
            Grow(extent.Height, viewport.Height, window.Height, max.Height));
    }

    /// <summary>
    /// Grow the window until the Buttons tab — the mouse diagram with the button panel
    /// beside it — shows without scrollbars. What that takes depends on the device's
    /// picture, on whether its gesture rows are showing and on the language, so it is
    /// measured from the laid-out tab rather than guessed up front. The window never
    /// shrinks, never outgrows its screen's working area, and is left alone once the
    /// user has resized it themselves.
    /// </summary>
    private void FitToButtonsTab(ScrollViewer scroller)
    {
        if (_userSized || WindowState != WindowState.Normal || !IsVisible || !scroller.IsEffectivelyVisible) return;
        if (Screens.ScreenFromWindow(this) is not { } screen) return;

        var area = screen.WorkingArea;
        var scale = screen.Scaling;
        var frame = FrameSize ?? ClientSize;
        var chrome = new Size(Math.Max(0, frame.Width - ClientSize.Width), Math.Max(0, frame.Height - ClientSize.Height));
        var max = new Size(area.Width / scale - chrome.Width, area.Height / scale - chrome.Height);
        var growth = GrowthToFit(scroller.Extent, scroller.Viewport, ClientSize, max);
        if (growth.Width <= 0 && growth.Height <= 0) return;

        Width = ClientSize.Width + growth.Width;
        Height = ClientSize.Height + growth.Height;

        // Keep the grown window on its screen.
        var right = Position.X + (int)Math.Ceiling((Width + chrome.Width) * scale);
        var bottom = Position.Y + (int)Math.Ceiling((Height + chrome.Height) * scale);
        var x = right > area.Right ? Math.Max(area.X, Position.X - (right - area.Right)) : Position.X;
        var y = bottom > area.Bottom ? Math.Max(area.Y, Position.Y - (bottom - area.Bottom)) : Position.Y;
        if (x != Position.X || y != Position.Y) Position = new PixelPoint(x, y);
    }

    public static string AppTitle(string appName, string? version) =>
        string.IsNullOrWhiteSpace(version) ? appName : $"{appName} {version}";

    private void UpdateTitle() => Title = AppTitle(Loc.Current["Main_OpenlogiNet"], _appVersion);

    private void OnCultureChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(Loc.Culture) or "Item[]")
        {
            UpdateTitle();
            UpdateTrayText();
        }
    }

    private void OnDataContextChanged(object? sender, EventArgs e)
    {
        if (_subscribedViewModel is not null)
            _subscribedViewModel.UpdateOfferShown -= OnUpdateOfferShown;
        _batteryTray?.Dispose();
        _batteryTray = null;

        _subscribedViewModel = DataContext as MainWindowViewModel;
        if (_subscribedViewModel is not null)
        {
            _subscribedViewModel.UpdateOfferShown += OnUpdateOfferShown;
            _subscribedViewModel.ShortcutRecorder = RecordShortcutAsync;
            _subscribedViewModel.CameraValuePrompt = PromptCameraValueAsync;
            _subscribedViewModel.AppPicker = PickAppAsync;
            _subscribedViewModel.ProfilesEditor = editor => new ProfilesWindow(editor).ShowDialog(this);
            var vm = _subscribedViewModel;
            _batteryTray = new TrayBatteryIcons(vm,
                enabled: () => vm.Configuration.AppSettings.ShowBatteryInTray,
                scaling: () => Screens.Primary?.Scaling ?? RenderScaling,
                open: RestoreFromTray,
                quit: QuitFromTray);
            _batteryTray.VisibilityChanged += SyncAppTrayIcon;
        }
        SyncAppTrayIcon();
    }

    /// <summary>
    /// The plain app icon fills in whenever no battery icon is standing in for it:
    /// with "Show battery in tray" on, the tray always holds something — the device
    /// icons, or the app icon when no device reports a battery. With the setting off
    /// the app icon keeps its old minimize-only behaviour. An update offer pins it on.
    /// </summary>
    private void SyncAppTrayIcon()
    {
        if (_tray is null) return;
        var batteryIconsShowing = _batteryTray?.HasVisibleIcons ?? false;
        var alwaysInTray = DataContext is MainWindowViewModel vm && vm.Configuration.AppSettings.ShowBatteryInTray;
        _tray.IsVisible = _updateOfferPending || (!batteryIconsShowing && (alwaysInTray || _hiddenToTray));
    }

    private void QuitFromTray()
    {
        // Quit from the tray menu is already an explicit choice (and the window
        // may be hidden, so there's nothing to own a dialog) — skip the prompt.
        _exitConfirmed = true;
        (Application.Current?.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)?.Shutdown();
    }

    /// <summary>
    /// The chord recorder behind a Keyboard Shortcut pick: a modal over this window.
    /// Yields first so the dialog never opens inside the picker's selection/popup-close
    /// handling. Returns null when cancelled, an empty combo when cleared.
    /// </summary>
    private async Task<KeyCombo?> RecordShortcutAsync(KeyCombo current)
    {
        await Task.Yield();
        return await new ShortcutRecorderWindow(current).ShowDialog<KeyCombo?>(this);
    }

    /// <summary>
    /// "Add application" for the profile strip: the apps without a profile yet, or an exe browsed to.
    /// The app list is scanned once and kept; the dialog's Rescan button refreshes it.
    /// </summary>
    private Task<Services.InstalledApp?> PickAppAsync(IReadOnlyCollection<string> existingKeys) =>
        new AppPickerWindow(new AppPickerViewModel(existingKeys, Services.InstalledApps.ScanAsync))
            .ShowDialog<Services.InstalledApp?>(this);

    private Task<int?> PromptCameraValueAsync(CameraValuePromptRequest request) =>
        new CameraValueWindow(request).ShowDialog<int?>(this);

    /// <summary>Double-click a camera-control line to reset that control to its device default.</summary>
    private void OnCameraRowDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (sender is Control { DataContext: CameraControlRowViewModel row })
        {
            row.ResetCommand.Execute(null);
            e.Handled = true;
        }
    }

    // Launch/open update check. The setting defaults on for new configs and can be
    // changed in Settings; the check itself is silent on failure.
    private async void OnOpened(object? sender, EventArgs e)
    {
        if (DataContext is not MainWindowViewModel vm) return;
        if (StartHiddenToTray && !_startHiddenApplied)
        {
            _startHiddenApplied = true;
            HideToTray();
            if (vm.Configuration.AppSettings.CheckForUpdates)
                await vm.CheckForUpdatesAsync();
            return;
        }

        await vm.CheckForUpdatesAsync();
    }

    // System-tray icon (hidden until the window is minimized to tray).
    private void InitTray()
    {
        _trayOpenItem = new NativeMenuItem { Header = Loc.Current["Tray_Open"] };
        _trayOpenItem.Click += (_, _) => Dispatcher.UIThread.Post(RestoreFromTray);

        _trayQuitItem = new NativeMenuItem { Header = Loc.Current["Tray_Quit"] };
        _trayQuitItem.Click += (_, _) => Dispatcher.UIThread.Post(QuitFromTray);

        var menu = new NativeMenu
        {
            Items =
            {
                _trayOpenItem,
                _trayQuitItem,
            },
        };

        _tray = new TrayIcon
        {
            Icon = AppIcon(),
            ToolTipText = "OpenLogi.net",
            IsVisible = false,
            Menu = menu,
        };
        _tray.Clicked += (_, _) => Dispatcher.UIThread.Post(RestoreFromTray);
    }

    private void UpdateTrayText()
    {
        if (_trayOpenItem is not null) _trayOpenItem.Header = Loc.Current["Tray_Open"];
        if (_trayQuitItem is not null) _trayQuitItem.Header = Loc.Current["Tray_Quit"];
    }

    private bool MinimizeToTrayEnabled() =>
        DataContext is MainWindowViewModel vm && vm.Configuration.AppSettings.MinimizeToTray;

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == WindowStateProperty && WindowState == WindowState.Minimized && MinimizeToTrayEnabled())
            HideToTray();
        // The camera preview runs only while the window is actually on screen.
        if ((change.Property == WindowStateProperty || change.Property == IsVisibleProperty)
            && DataContext is MainWindowViewModel vm)
            vm.WindowOnScreen = IsVisible && WindowState != WindowState.Minimized;
    }

    /// <summary>
    /// F5 refreshes the device list — but only on the home gallery. While a device
    /// page is open its live HID++ session must not be torn down by a stray keypress,
    /// so F5 is ignored there (the "← Devices" back button returns home first).
    /// </summary>
    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (e.Key == Key.F5 && DataContext is MainWindowViewModel { ShowingDevice: false } vm)
        {
            if (vm.RefreshCommand.CanExecute(null)) vm.RefreshCommand.Execute(null);
            e.Handled = true;
        }
        base.OnKeyDown(e);
    }

    private void HideToTray()
    {
        ShowInTaskbar = false; // hide from the taskbar; a tray icon restores it
        Hide();
        _hiddenToTray = true;
        SyncAppTrayIcon();
    }

    /// <summary>
    /// Intercept a user-initiated close: quitting silently kills the app's live
    /// functionality (remaps, gestures, smooth scrolling), so confirm first and
    /// offer minimizing to the tray instead. Programmatic/OS shutdowns (and the
    /// close resumed after the user confirmed) pass through untouched.
    /// </summary>
    protected override void OnClosing(WindowClosingEventArgs e)
    {
        if (!_exitConfirmed && e.CloseReason == WindowCloseReason.WindowClosing)
        {
            e.Cancel = true;
            if (!_exitPromptOpen) _ = ConfirmExitAsync();
        }
        base.OnClosing(e);
    }

    private async System.Threading.Tasks.Task ConfirmExitAsync()
    {
        _exitPromptOpen = true;
        try
        {
            switch (await new ExitConfirmWindow().ShowDialog<ExitChoice>(this))
            {
                case ExitChoice.Exit:
                    _exitConfirmed = true;
                    if (Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime lifetime)
                        lifetime.Shutdown();
                    else
                        Close();
                    break;
                case ExitChoice.MinimizeToTray:
                    HideToTray();
                    break;
                // Cancel (or dialog dismissed): stay open, nothing to do.
            }
        }
        finally { _exitPromptOpen = false; }
    }

    private void RestoreFromTray()
    {
        Show();
        WindowState = WindowState.Normal;
        ShowInTaskbar = true;
        Activate();
        _hiddenToTray = false;
        _updateOfferPending = false;
        if (_tray is not null) _tray.ToolTipText = "OpenLogi.net";
        SyncAppTrayIcon();
    }

    private void OnUpdateOfferShown(string version)
    {
        if (_tray is null || _lastTrayUpdateVersion == version || IsVisible) return;

        _lastTrayUpdateVersion = version;
        _tray.ToolTipText = $"{Loc.Current["Notify_UpdateTitle"]}{Environment.NewLine}{Loc.Current.Format("Notify_UpdateBody", version)}";
        _updateOfferPending = true;
        SyncAppTrayIcon();
    }

    private static WindowIcon AppIcon() =>
        new(AssetLoader.Open(new Uri("avares://OpenLogi.App/Assets/icon.png")));

    protected override void OnClosed(EventArgs e)
    {
        Loc.Current.PropertyChanged -= OnCultureChanged;
        if (_subscribedViewModel is not null)
            _subscribedViewModel.UpdateOfferShown -= OnUpdateOfferShown;
        _batteryTray?.Dispose();
        _tray?.Dispose();
        base.OnClosed(e);
    }

    // Opens the per-key color editor (keyboards with PerKeyLighting 0x8081).
    private void OnOpenPerKeyEditor(object? sender, RoutedEventArgs e)
    {
        if (DataContext is MainWindowViewModel vm && vm.CreatePerKeyEditor() is { } editor)
        {
            var window = new PerKeyColorWindow(editor);
            // Pause the lighting keepalive while the editor is open so it can't overwrite
            // the user's live painting; resume when the window closes.
            vm.PerKeyEditorOpen = true;
            window.Closed += (_, _) => vm.PerKeyEditorOpen = false;
            window.Show(this);
        }
    }

    private async void OnSettings(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not MainWindowViewModel vm) return;
        await new SettingsWindow(vm.Configuration).ShowDialog(this);
        // "Show battery in tray" applies on close; the config object is not observable.
        _batteryTray?.Refresh();
        SyncAppTrayIcon();
    }

    private void OnAbout(object? sender, RoutedEventArgs e) => new AboutWindow().ShowDialog(this);

    private async void OnForgetHost(object? sender, RoutedEventArgs e)
    {
        if (sender is not Control { DataContext: HostSlotViewModel slot }) return;
        if (DataContext is not MainWindowViewModel vm) return;

        var (title, message) = slot.IsCurrent
            ? (Loc.Current.Format("ForgetHost_CurrentTitle", slot.Number),
               Loc.Current.Format("ForgetHost_CurrentBody", slot.Number))
            : (Loc.Current.Format("ForgetHost_Title", slot.Number),
               Loc.Current["ForgetHost_Body"]);

        var confirmed = await new ConfirmWindow(title, message, Loc.Current["ForgetHost_Confirm"]).ShowDialog<bool>(this);
        if (confirmed) await vm.ForgetHostAsync(slot);
    }

    /// <summary>
    /// Clicking a button's diagram label or hotspot marker selects that button in
    /// the panel beside the diagram (the marker additionally opens its quick-edit
    /// flyout; the label opens nothing — the panel is its editor).
    /// </summary>
    private void OnAnnotationClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Control { DataContext: DiagramAnnotationViewModel annotation }
            && DataContext is MainWindowViewModel vm)
            vm.SelectGestureOwnerFor(annotation.Binding.Button);
    }

    private async void OnPickGKey(object? sender, RoutedEventArgs e)
    {
        if (sender is not Control { DataContext: GKeyViewModel gkey }) return;
        var picker = new KeyPickerWindow(gkey.Usage, gkey.Modifier);
        await picker.ShowDialog(this);
        if (picker.Confirmed && picker.Result.Usage != 0)
            gkey.Apply(picker.Result.Usage, picker.Result.Modifier);
    }
}
