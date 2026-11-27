using GammaApp.Core;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using System.Runtime.InteropServices;
using System.Text.Json;
using Windows.ApplicationModel;
using Windows.Storage;

namespace GammaApp;

public sealed partial class MainWindow : Window
{
    internal const string AppName = "Gamma Penisz";
    private const string StartupTaskId = "GammaAppStartup";
    private const string DefaultPresetName = "Default settings";
    private static readonly Guid NextPresetAction = Guid.Empty;
    private static readonly Guid DefaultPresetAction = new("815b02c9-1a5c-42a5-bcbc-adcc5c4ef38f");
    private readonly SemaphoreSlim displayGate = new(1, 1);
    private readonly DesktopShell shell;
    private readonly DisplayController controller;
    private readonly JsonFile<Preferences> preferenceFile;
    private readonly JsonFile<RecoveryData> recoveryFile;
    private readonly DispatcherQueueTimer previewTimer;
    private readonly DispatcherQueueTimer topologyTimer;
    private Preferences preferences = new();
    private IReadOnlyList<DisplayInfo> displays = [];
    private IReadOnlyDictionary<string, ColorSettings> confirmed = new Dictionary<string, ColorSettings>();
    private DisplayInfo? selected;
    private ColorSettings draft = ColorSettings.Neutral;
    private bool draftPending;
    private ColorSettings? liveColor;
    private Task? liveUpdate;
    private bool HasDraft => draftPending || liveColor is not null || liveUpdate is { IsCompleted: false };
    private long previewDeadline;
    private Guid? activePreset;
    private bool ready, busy, closing, syncing, dialogOpen, topologyQueued, forceTopologyRefresh;
    private bool startInTrayOnly;
    private StartupTask? startupTask;
    private string? preferenceError;
    private bool recoveryUnavailable;
    private bool preferencesWritable = true;

    public MainWindow()
    {
        InitializeComponent();
        Title = AppName;
        ExtendsContentIntoTitleBar = true;
        SetTitleBar(TitleArea);
        AppWindow.SetIcon(Path.Combine(AppContext.BaseDirectory, "Assets", "Gamma.ico"));
        var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
        var scale = GetDpiForWindow(hwnd) / 96.0;
        if (scale <= 0) scale = 1;
        var workArea = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Primary).WorkArea;
        AppWindow.Resize(new Windows.Graphics.SizeInt32(
            Math.Min(workArea.Width, (int)Math.Round(1100 * scale)),
            Math.Min(workArea.Height, (int)Math.Round(780 * scale))));
        AppWindow.Closing += Window_Closing;
        Root.SizeChanged += Root_SizeChanged;

#if GAMMA_LOCAL_PREVIEW
        var dataDirectory = Path.Combine(AppContext.BaseDirectory, "PreviewData");
#else
        var dataDirectory = ApplicationData.Current.LocalFolder.Path;
#endif
        preferenceFile = new(Path.Combine(dataDirectory, "preferences.json"), ValidatePreferences);
        recoveryFile = new(Path.Combine(dataDirectory, "display-recovery.json"), value => value.IsValid);
        controller = new(new DisplayBackend(), recoveryFile.Write);
        shell = new DesktopShell
        {
            Open = () => DispatcherQueue.TryEnqueue(ShowWindow),
            HotkeyPressed = id => DispatcherQueue.TryEnqueue(() => RunShortcut(id)),
            TopologyChanged = force => DispatcherQueue.TryEnqueue(() => QueueTopologyRefresh(force)),
            SessionEnding = RestoreOnSessionEnd,
            Menu = TrayMenu
        };
        shell.WatchMinimize(hwnd, () => DispatcherQueue.TryEnqueue(WindowMinimized));
        previewTimer = DispatcherQueue.CreateTimer();
        previewTimer.Interval = TimeSpan.FromMilliseconds(60);
        previewTimer.Tick += PreviewTimer_Tick;
        topologyTimer = DispatcherQueue.CreateTimer();
        topologyTimer.IsRepeating = false;
        topologyTimer.Interval = TimeSpan.FromMilliseconds(400);
        topologyTimer.Tick += TopologyTimer_Tick;
        BuildEditor();
        Navigation.SelectedItem = DisplayNav;
    }

    internal async void Start(bool startup)
    {
        try { preferences = preferenceFile.Read() ?? new Preferences(); }
        catch (Exception error) when (IsStorageError(error))
        {
            preferenceError = "Saved preferences could not be loaded. This session will use defaults and preserve the saved file.";
            preferencesWritable = false;
        }

        var hide = startup && preferences.StartInTray;
        startInTrayOnly = hide && !preferences.KeepInTray;
        var trayAvailable = shell.SetTray(preferences.KeepInTray || hide);
        if (!hide || !trayAvailable) ShowWindow();
        if (!trayAvailable) Report("The system tray icon is unavailable.", InfoBarSeverity.Warning);
        if (preferenceError is not null) Report(preferenceError, InfoBarSeverity.Warning);
        RefreshSettings();
        var conflicts = new List<string>();
        if (!shell.Bind(NextPresetAction, preferences.NextShortcut)) conflicts.Add("Next preset");
        if (!shell.Bind(DefaultPresetAction, preferences.DefaultShortcut)) conflicts.Add(DefaultPresetName);
        foreach (var preset in preferences.Presets)
            if (!shell.Bind(preset.Id, preset.Shortcut)) conflicts.Add(preset.Name);
        if (conflicts.Count > 0)
            Report("Unavailable shortcuts: " + string.Join(", ", conflicts), InfoBarSeverity.Warning);

        var recovered = false;
        try
        {
            var recovery = recoveryFile.Read();
            if (recovery is { Ramps.Count: > 0 })
            {
                recovered = true;
                ShowResults(await OnDisplayThread(() => controller.Recover(recovery)), "Restored display color");
            }
        }
        catch (Exception error) when (IsStorageError(error))
        {
            recoveryUnavailable = true;
            Report("The recovery record could not be loaded. Display changes are paused to preserve it.", InfoBarSeverity.Error);
        }

        await RefreshDisplays();
        ready = true;
        RefreshEditor();
        if (!recovered && !recoveryUnavailable && startup &&
            preferences.Presets.FirstOrDefault(item => item.Id == preferences.SignInPreset) is { } signIn)
            await ApplyPreset(signIn, waitForDisplays: true);
        await RefreshStartupTask();
    }

    internal void ShowWindow()
    {
        if (closing) return;
        AppWindow.Show();
        if (AppWindow.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Minimized } presenter)
            presenter.Restore();
        Activate();
        if (startInTrayOnly)
        {
            startInTrayOnly = false;
            shell.SetTray(preferences.KeepInTray);
        }
    }

    private async Task<T> OnDisplayThread<T>(Func<T> action)
    {
        await displayGate.WaitAsync().ConfigureAwait(false);
        try { return await Task.Run(action).ConfigureAwait(false); }
        finally { displayGate.Release(); }
    }

    private async Task RefreshDisplays()
    {
        var state = await OnDisplayThread(() => (controller.Discover(), controller.KeptSettings()));
        var previous = selected?.Id;
        displays = state.Item1;
        confirmed = state.Item2;
        selected = displays.FirstOrDefault(display => SameId(display.Id, previous)) ?? displays.FirstOrDefault();
        if (!SameId(previous, selected?.Id)) LoadDraft();
        RefreshEditor();
        DrawDisplayMap();
    }

    private void QueueTopologyRefresh(bool force)
    {
        if (closing) return;
        topologyQueued = true;
        forceTopologyRefresh |= force;
        topologyTimer.Stop();
        topologyTimer.Start();
    }

    private async void TopologyTimer_Tick(DispatcherQueueTimer sender, object args)
    {
        if (busy || !ready || closing || !topologyQueued)
        {
            if (topologyQueued && !closing) sender.Start();
            return;
        }
        topologyQueued = false;
        var force = forceTopologyRefresh;
        forceTopologyRefresh = false;
        await RunDisplayOperation(async () =>
        {
            var current = await OnDisplayThread(controller.Discover);
            if (!force && current.SequenceEqual(displays)) return;
            if (HasDraft) await RevertPreview();
            var restore = await OnDisplayThread(() =>
            {
                var results = controller.RetryRestoration();
                controller.DetectChanges();
                return results;
            });
            await RefreshDisplays();
            LoadDraft();
            if (restore.Count > 0) ShowResults(restore, "Restored display color");
        });
    }

    private async Task RunDisplayOperation(Func<Task> action)
    {
        if (busy || closing) return;
        busy = true;
        RefreshEditor();
        try
        {
            if (liveUpdate is { } update) await update;
            await action();
        }
        catch (Exception error) when (IsStorageError(error))
        {
            Report("A local display recovery file could not be updated. " + error.Message, InfoBarSeverity.Error);
        }
        finally
        {
            busy = false;
            RefreshEditor();
        }
    }

    private void Window_Closing(AppWindow sender, AppWindowClosingEventArgs args)
    {
        args.Cancel = true;
        if (closing) return;
        if (preferences.KeepInTray && shell.SetTray(true))
        {
            sender.Hide();
            CancelHiddenPreview();
        }
        else
        {
            _ = Quit();
        }
    }

    private void WindowMinimized()
    {
        if (closing || AppWindow.Presenter is not OverlappedPresenter { State: OverlappedPresenterState.Minimized }) return;
        if (preferences.KeepInTray && shell.SetTray(true)) AppWindow.Hide();
        CancelHiddenPreview();
    }

    private async Task Quit()
    {
        if (closing) return;
        closing = true;
        previewTimer.Stop();
        topologyTimer.Stop();
        try { await OnDisplayThread(() => controller.Restore()); }
        catch (Exception error) when (IsStorageError(error)) { System.Diagnostics.Debug.WriteLine(error); }
        shell.Dispose();
        AppWindow.Closing -= Window_Closing;
        Close();
    }

    private void RestoreOnSessionEnd()
    {
        try { OnDisplayThread(() => controller.Restore()).Wait(TimeSpan.FromSeconds(2)); }
        catch (AggregateException error) { System.Diagnostics.Debug.WriteLine(error); }
    }

    private IReadOnlyList<(string Name, Action Action)> TrayMenu()
    {
        var menu = new List<(string, Action)> { ($"Open {AppName}", ShowWindow) };
        if (preferences.Presets.Count > 0)
        {
            menu.Add(("Next preset", () => RunShortcut(NextPresetAction)));
            foreach (var preset in preferences.Presets)
                menu.Add((preset.Id == activePreset ? "✓  " + preset.Name : preset.Name, () => _ = ApplyPreset(preset)));
        }
        menu.Add((DefaultPresetName, () => _ = RestoreDisplay(null)));
        menu.Add(("Quit", () => _ = Quit()));
        return menu;
    }

    private void Navigate(NavigationView sender, NavigationViewSelectionChangedEventArgs args)
    {
        var page = (args.SelectedItem as NavigationViewItem)?.Tag as string ?? "Displays";
        DisplaysPage.Visibility = page == "Displays" ? Visibility.Visible : Visibility.Collapsed;
        PresetsPage.Visibility = page == "Presets" ? Visibility.Visible : Visibility.Collapsed;
        SettingsPage.Visibility = page == "Settings" ? Visibility.Visible : Visibility.Collapsed;
        if (page != "Displays") CancelHiddenPreview();
        if (page == "Presets") DrawPresets();
    }

    private void Root_SizeChanged(object sender, SizeChangedEventArgs args)
    {
        var narrow = args.NewSize.Width < 940;
        Navigation.PaneDisplayMode = narrow ? NavigationViewPaneDisplayMode.LeftMinimal : NavigationViewPaneDisplayMode.Left;
        CurveColumn.Width = new GridLength(narrow ? 0 : 1, GridUnitType.Star);
        Grid.SetColumn(CurveCard, narrow ? 0 : 1);
        Grid.SetRow(CurveCard, narrow ? 1 : 0);
        CurveCard.Margin = narrow ? new Thickness(0, 12, 0, 0) : new Thickness(12, 0, 0, 0);
    }

    private void Report(string text, InfoBarSeverity severity = InfoBarSeverity.Informational)
    {
        StatusBar.Message = text;
        StatusBar.Severity = severity;
        StatusBar.IsOpen = true;
    }

    private void ShowResults(IReadOnlyList<DisplayResult> results, string success)
    {
        var failures = results.Where(result => !result.Success).ToArray();
        Report(failures.Length == 0 ? success : string.Join("  ", results.Select(result => $"{result.MonitorName} · {result.Message}")),
            failures.Length == 0 ? InfoBarSeverity.Success : InfoBarSeverity.Warning);
    }

    private static bool IsStorageError(Exception error) => error is IOException or UnauthorizedAccessException or JsonException;
    private static bool SameId(string? a, string? b) => StringComparer.OrdinalIgnoreCase.Equals(a, b);

    [DllImport("user32.dll")] private static extern uint GetDpiForWindow(IntPtr window);
}
