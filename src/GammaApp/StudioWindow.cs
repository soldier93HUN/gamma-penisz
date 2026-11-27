using GammaApp.Core;
using System.ComponentModel;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace GammaApp;

internal sealed class StudioWindow : IDisposable
{
    internal const string AppName = "Gamma Penisz";
    private const string DefaultPresetName = "Default settings";
    private const string DefaultTargetKey = "default";
    private const string NextTargetKey = "next";
    private const uint DispatchMessageId = 0x8042;
    private const nuint PreviewTimerId = 101;
    private const nuint TopologyTimerId = 102;

    private static readonly Guid NextPresetAction = Guid.Empty;
    private static readonly Guid DefaultPresetAction = new("815b02c9-1a5c-42a5-bcbc-adcc5c4ef38f");

    private static StudioWindow? currentInstance;
    private readonly IntPtr moduleInstance = GetModuleHandle(null);
    private readonly string windowClassName = $"GammaApp.StudioWindow.{Environment.ProcessId}";
    private readonly IntPtr backgroundBrush = CreateSolidBrush(0x00130E0B); // #0B0E13 studio obsidian
    private readonly IntPtr hwnd;
    private readonly Win32SynchronizationContext syncContext;
    private readonly SemaphoreSlim displayGate = new(1, 1);
    private readonly DesktopShell shell;
    private readonly DisplayBackend backend = new();
    private readonly DisplayController controller;
    private readonly IdentifyOverlay identifyOverlay = new();
    private readonly WebViewHost webView;
    private readonly JsonFile<Preferences> preferenceFile;
    private readonly JsonFile<RecoveryData> recoveryFile;

    private Preferences preferences = new();
    private IReadOnlyList<DisplayInfo> displays = [];
    private IReadOnlyDictionary<string, ColorSettings> confirmed = new Dictionary<string, ColorSettings>();
    private IReadOnlyDictionary<string, int> currentVibrances = new Dictionary<string, int>();
    private DisplayInfo? selected;
    private ColorChannel channel = ColorChannel.All;
    private string currentPage = "Displays";
    private ColorSettings draft = ColorSettings.Neutral;
    private bool draftPending;
    private ColorSettings? liveColor;
    private Task? liveUpdate;
    private bool HasDraft => draftPending || liveColor is not null || liveUpdate is { IsCompleted: false };
    private long previewDeadline;
    private bool previewTimerRunning;
    private Guid? activePreset;
    private bool ready, busy, closing, topologyQueued, forceTopologyRefresh;
    private bool windowVisible;
    private bool uiReady;
    private string? recordingShortcutTarget;
    private bool manualShortcutOpen;
    private string? preferenceError;
    private bool recoveryUnavailable;
    private bool preferencesWritable = true;
    private UiBannerDto? banner;
    private long bannerSeq;
    private PresetEntry? latestModalPreviewSnapshot;
    private readonly string? verifyUiDirectory;

    public StudioWindow(bool enableDevTools, string? verifyUiDirectory = null)
    {
        this.verifyUiDirectory = verifyUiDirectory;
        currentInstance = this;

        shell = new DesktopShell
        {
            Open = () => PostToUi(ShowWindow),
            HotkeyPressed = id => PostToUi(() => RunShortcut(id)),
            TopologyChanged = force => PostToUi(() => QueueTopologyRefresh(force)),
            SessionEnding = RestoreOnSessionEnd,
            Menu = TrayMenu
        };

        RegisterMainWindowClass();

        // WS_OVERLAPPEDWINDOW | WS_CLIPCHILDREN
        hwnd = CreateWindowEx(0, windowClassName, AppName, 0x00CF0000u | 0x02000000u,
            unchecked((int)0x80000000), unchecked((int)0x80000000), 1120, 760,
            IntPtr.Zero, IntPtr.Zero, moduleInstance, IntPtr.Zero);
        if (hwnd == IntPtr.Zero) throw new Win32Exception();

        syncContext = new Win32SynchronizationContext(hwnd, DispatchMessageId);
        SynchronizationContext.SetSynchronizationContext(syncContext);

        var dataDirectory = ResolveDataDirectory();
        preferenceFile = new(Path.Combine(dataDirectory, "preferences.json"), state => state.IsValid);
        recoveryFile = new(Path.Combine(dataDirectory, "display-recovery.json"), value => value.IsValid);
        controller = new(backend, recoveryFile.Write);

        var html = LoadEmbeddedUiHtml();
        webView = new WebViewHost(
            Path.Combine(dataDirectory, "WebView2"),
            html,
            enableDevTools,
            raw => PostToUi(() => HandleWebMessage(raw)),
            err => PostToUi(() => ShowFatalWebViewError(err)));

        ApplyDwmChrome();
        CenterAndScaleInitialBounds();
    }

    private static string ResolveDataDirectory()
    {
#if GAMMA_LOCAL_PREVIEW
        return Path.Combine(AppContext.BaseDirectory, "PreviewData");
#else
        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "GammaPenisz");
#endif
    }

    private static string LoadEmbeddedUiHtml()
    {
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("GammaApp.UI.index.html")
            ?? throw new InvalidOperationException("Embedded UI resource missing.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    private void ApplyDwmChrome()
    {
        var dark = 1;
        DwmSetWindowAttribute(hwnd, 20 /* DWMWA_USE_IMMERSIVE_DARK_MODE */, ref dark, sizeof(int));
        var backdrop = 2; // DWMSBT_MAINWINDOW (Mica)
        DwmSetWindowAttribute(hwnd, 38 /* DWMWA_SYSTEMBACKDROP_TYPE */, ref backdrop, sizeof(int));
        var corners = 2; // DWMWCP_ROUND
        DwmSetWindowAttribute(hwnd, 33 /* DWMWA_WINDOW_CORNER_PREFERENCE */, ref corners, sizeof(int));
        var captionColor = 0x00130E0Bu;
        DwmSetWindowAttribute(hwnd, 35 /* DWMWA_CAPTION_COLOR */, ref captionColor, sizeof(uint));
        var margins = new DwmMargins { Left = 0, Right = 0, Top = 1, Bottom = 0 };
        DwmExtendFrameIntoClientArea(hwnd, ref margins);
        SetWindowPos(hwnd, IntPtr.Zero, 0, 0, 0, 0, 0x0020u | 0x0002u | 0x0001u | 0x0004u | 0x0010u);
    }

    private unsafe void RegisterMainWindowClass()
    {
        fixed (char* pClass = windowClassName)
        {
            var wc = new WindowClass
            {
                Size = (uint)sizeof(WindowClass),
                Style = 0x0003,
                Procedure = &StaticWndProc,
                Instance = moduleInstance,
                Icon = shell.BigIcon,
                SmallIcon = shell.SmallIcon,
                Cursor = LoadCursor(IntPtr.Zero, (IntPtr)32512),
                Background = backgroundBrush,
                Name = pClass
            };
            if (RegisterClassEx(ref wc) == 0) throw new Win32Exception();
        }
    }

    private unsafe void CenterAndScaleInitialBounds()
    {
        var monitor = MonitorFromWindow(hwnd, 2 /* MONITOR_DEFAULTTONEAREST */);
        var info = new MonitorInfo { Size = (uint)sizeof(MonitorInfo) };
        if (!GetMonitorInfo(monitor, ref info)) return;

        var dpi = GetDpiForWindow(hwnd);
        var scale = dpi > 0 ? dpi / 96.0 : 1.0;
        var workW = info.Work.Right - info.Work.Left;
        var workH = info.Work.Bottom - info.Work.Top;
        var w = Math.Min(workW - 32, (int)Math.Round(1140 * scale));
        var h = Math.Min(workH - 32, (int)Math.Round(790 * scale));
        var x = info.Work.Left + (workW - w) / 2;
        var y = info.Work.Top + (workH - h) / 2;
        SetWindowPos(hwnd, IntPtr.Zero, x, y, w, h, 0x0004u | 0x0010u);
    }

    private void PostToUi(Action action) => syncContext.Enqueue(action);

    public async void Start(bool startup)
    {
        try { preferences = preferenceFile.Read() ?? new Preferences(); }
        catch (Exception error) when (IsStorageError(error))
        {
            preferenceError = "Saved preferences could not be loaded. This session will use defaults and preserve the saved file.";
            preferencesWritable = false;
        }

        var hide = startup && preferences.StartInTray && verifyUiDirectory is null;
        var trayAvailable = verifyUiDirectory is not null || shell.SetTray(preferences.KeepInTray || hide);
        if (!hide || !trayAvailable) ShowWindow();
        if (!trayAvailable) Report("The system tray icon is unavailable.", "warning");
        if (preferenceError is not null) Report(preferenceError, "warning");

        if (verifyUiDirectory is null)
        {
            var conflicts = new List<string>();
            if (!shell.Bind(NextPresetAction, preferences.NextShortcut)) conflicts.Add("Next preset");
            if (!shell.Bind(DefaultPresetAction, preferences.DefaultShortcut)) conflicts.Add(DefaultPresetName);
            foreach (var preset in preferences.Presets)
                if (!shell.Bind(preset.Id, preset.Shortcut)) conflicts.Add(preset.Name);
            if (conflicts.Count > 0)
                Report("Unavailable shortcuts: " + string.Join(", ", conflicts), "warning");
        }

        var recovered = false;
        if (verifyUiDirectory is null)
        {
            try
            {
                var recovery = recoveryFile.Read();
                if (recovery is { Ramps.Count: > 0 } or { Vibrances.Count: > 0 })
                {
                    recovered = true;
                    ShowResults(await OnDisplayThread(() => controller.Recover(recovery)), "Restored display color.");
                }
            }
            catch (Exception error) when (IsStorageError(error))
            {
                recoveryUnavailable = true;
                Report("The recovery record could not be loaded. Display changes are paused to preserve it.", "error");
            }
        }

        await RefreshDisplays();
        ready = true;
        PushState();

        if (verifyUiDirectory is null && !recovered && !recoveryUnavailable && startup &&
            preferences.Presets.FirstOrDefault(item => item.Id == preferences.SignInPreset) is { } signIn)
        {
            await ApplyPreset(signIn, waitForDisplays: true);
        }
    }

    public void ShowWindow()
    {
        if (closing) return;
        windowVisible = true;
        uiReady = webView.IsReady && uiReady;
        webView.Attach(hwnd);
        if (IsIconic(hwnd))
            ShowWindowNative(hwnd, 9 /* SW_RESTORE */);
        else
            ShowWindowNative(hwnd, 5 /* SW_SHOW */);
        SetForegroundWindow(hwnd);
        UpdateWebViewLayout();
        if (!preferences.KeepInTray && verifyUiDirectory is null) shell.SetTray(false);
        PushState();
    }

    private void HideToTray()
    {
        if (closing) return;
        if (!shell.SetTray(true))
        {
            Report("The system tray icon is unavailable. The window will stay open.", "warning");
            PushState();
            return;
        }
        windowVisible = false;
        uiReady = false;
        recordingShortcutTarget = null;
        manualShortcutOpen = false;
        ShowWindowNative(hwnd, 0 /* SW_HIDE */);
        CancelHiddenPreview();
        // Dispose WebView2 while hidden in the tray so RAM drops down to ~3-5 MB!
        webView.DetachAndReleaseMemory();
        GC.Collect(2, GCCollectionMode.Aggressive, blocking: false, compacting: true);
    }

    private void ShowFatalWebViewError(string message)
    {
        MessageBox(hwnd,
            message + "\n\nGamma Penisz uses the built-in Windows 11 Microsoft Edge WebView2 Runtime.",
            AppName, 0x00000030u);
    }

    private async Task<T> OnDisplayThread<T>(Func<T> action)
    {
        await displayGate.WaitAsync();
        try { return await Task.Run(action); }
        finally { displayGate.Release(); }
    }

    private async Task RefreshDisplays()
    {
        var state = await OnDisplayThread(() => (controller.Discover(), controller.KeptSettings(), controller.CurrentVibrances()));
        var previous = selected?.Id;
        displays = state.Item1;
        confirmed = state.Item2;
        currentVibrances = state.Item3;
        selected = displays.FirstOrDefault(display => SameId(display.Id, previous)) ?? displays.FirstOrDefault();
        if (!SameId(previous, selected?.Id)) LoadDraft();
        PushState();
    }

    private void LoadDraft()
    {
        draft = selected is not null && confirmed.TryGetValue(selected.Id, out var saved) ? saved : ColorSettings.Neutral;
    }

    private int EffectiveVibrance =>
        draft.Vibrance ?? (selected is not null && currentVibrances.TryGetValue(selected.Id, out var activeVib)
            ? activeVib : ColorSettings.DefaultVibrance);

    private bool CanShowLivePreview =>
        !closing && windowVisible && !IsIconic(hwnd) && currentPage == "Displays";

    private void StartPreviewTimer()
    {
        if (previewTimerRunning || closing) return;
        previewTimerRunning = true;
        SetTimer(hwnd, PreviewTimerId, 60, IntPtr.Zero);
    }

    private void StopPreviewTimer()
    {
        if (!previewTimerRunning) return;
        previewTimerRunning = false;
        KillTimer(hwnd, PreviewTimerId);
    }

    private void FinishPreview()
    {
        draftPending = false;
        liveColor = null;
        StopPreviewTimer();
    }

    private void CancelHiddenPreview()
    {
        if (HasDraft) _ = RunDisplayOperation(RevertPreview);
    }

    private async Task RunDisplayOperation(Func<Task> action)
    {
        if (busy || closing) return;
        busy = true;
        PushState();
        try
        {
            if (liveUpdate is { } update) await update;
            await action();
        }
        catch (Exception error) when (IsStorageError(error))
        {
            Report("A local display recovery file could not be updated. " + error.Message, "error");
        }
        finally
        {
            busy = false;
            if (!closing) PushState();
        }
    }

    private void UpdateDraft(ColorSettings color)
    {
        if (draft == color || !ready || busy || closing || recoveryUnavailable || selected is not { CanAdjust: true }) return;
        draft = color;
        draftPending = true;
        StartPreviewTimer();
        PushState();
    }

    private async Task WriteLiveDraft()
    {
        if (selected is not { CanAdjust: true } display || closing) return;
        var candidate = draft;
        draftPending = false;
        try
        {
            var result = await OnDisplayThread(() => controller.Preview(display, candidate));
            if (closing) return;
            if (result.PreviewColor is { } accepted)
            {
                liveColor = accepted;
                if (!draftPending && accepted != candidate)
                {
                    draft = accepted;
                    ShowResults([result with { Success = false }], "");
                }
                previewDeadline = Environment.TickCount64 + 15_000;
                if (!CanShowLivePreview) await RevertPreview();
            }
            else
            {
                FinishPreview();
                var rollback = await OnDisplayThread(controller.Revert);
                await RefreshDisplays();
                LoadDraft();
                ShowResults(rollback is { Success: false } ? [result, rollback] : [result], "");
            }
        }
        catch (Exception error) when (IsStorageError(error))
        {
            FinishPreview();
            try { await OnDisplayThread(controller.Revert); }
            catch (Exception recoveryError) when (IsStorageError(recoveryError))
            {
                System.Diagnostics.Debug.WriteLine(recoveryError);
            }
            await RefreshDisplays();
            LoadDraft();
            Report("A local display recovery file could not be updated. " + error.Message, "error");
        }
    }

    private async Task RevertPreview()
    {
        FinishPreview();
        try
        {
            if (await OnDisplayThread(controller.Revert) is { } result)
                ShowResults([result], "Previous color restored.");
        }
        finally
        {
            if (!closing)
            {
                await RefreshDisplays();
                LoadDraft();
                PushState();
            }
        }
    }

    private async void OnPreviewTimerTick()
    {
        if (busy || closing || liveUpdate is not null) return;
        if (!CanShowLivePreview || (!draftPending && liveColor is not null && Environment.TickCount64 >= previewDeadline))
        {
            await RunDisplayOperation(RevertPreview);
        }
        else if (draftPending)
        {
            liveUpdate = WriteLiveDraft();
            try { await liveUpdate; }
            finally
            {
                liveUpdate = null;
                if (!closing) PushState();
            }
        }
        else if (liveColor is not null)
        {
            PushPreviewTick();
        }
        else
        {
            StopPreviewTimer();
        }
    }

    private void QueueTopologyRefresh(bool force)
    {
        if (closing) return;
        topologyQueued = true;
        forceTopologyRefresh |= force;
        SetTimer(hwnd, TopologyTimerId, 400, IntPtr.Zero);
    }

    private async void OnTopologyTimerTick()
    {
        KillTimer(hwnd, TopologyTimerId);
        if (busy || !ready || closing || !topologyQueued)
        {
            if (topologyQueued && !closing) SetTimer(hwnd, TopologyTimerId, 400, IntPtr.Zero);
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
            if (restore.Count > 0) ShowResults(restore, "Restored display color.");
        });
    }

    private async Task ApplyCurrentDraft()
    {
        if (selected is not { CanAdjust: true } display) return;
        var committingDraft = HasDraft;
        if (!committingDraft && confirmed.ContainsKey(display.Id)) return;
        await RunDisplayOperation(async () =>
        {
            if (!CanShowLivePreview || (liveColor is not null && !draftPending && Environment.TickCount64 >= previewDeadline))
            {
                await RevertPreview();
                return;
            }
            if (draftPending || (!committingDraft && liveColor is null)) await WriteLiveDraft();
            if (liveColor is null) return;
            var result = await OnDisplayThread(controller.Keep);
            FinishPreview();
            if (result is { Success: true }) activePreset = null;
            await RefreshDisplays();
            LoadDraft();
            if (result is not null) ShowResults([result], "Color applied.");
        });
    }

    private Task RestoreDisplay(string? id) => RunDisplayOperation(async () =>
    {
        FinishPreview();
        var results = await OnDisplayThread(() => controller.Restore(id));
        activePreset = id is null ? DefaultPresetAction : null;
        await RefreshDisplays();
        LoadDraft();
        ShowResults(results, "Original color restored.");
    });

    private async Task ApplyPreset(Preset preset, bool waitForDisplays = false)
    {
        if (!ready || closing || recoveryUnavailable) return;
        if (HasDraft)
        {
            Report("Apply or revert your live adjustment before switching presets.", "warning");
            PushState();
            return;
        }
        await RunDisplayOperation(async () =>
        {
            if (waitForDisplays)
            {
                for (var attempt = 0; attempt < 3 && preset.Entries.Any(entry => !displays.Any(display => SameId(display.Id, entry.MonitorId))); attempt++)
                {
                    await Task.Delay(500);
                    if (closing) return;
                    await RefreshDisplays();
                }
            }
            var results = await OnDisplayThread(() => controller.Apply(preset));
            activePreset = preset.Id;
            await RefreshDisplays();
            LoadDraft();
            if (results.Count > 0) ShowResults(results, $"Applied {preset.Name}.");
        });
    }

    private async void RunShortcut(Guid id)
    {
        if (!ready || closing) return;
        if (recordingShortcutTarget is { } captureTarget || manualShortcutOpen)
        {
            if (recordingShortcutTarget is not null && AssignedShortcut(id) is { } existing)
            {
                SendJson(new UiShortcutResultMessage(
                    "shortcutCaptured",
                    recordingShortcutTarget,
                    true,
                    "Save this shortcut or record another.",
                    ToHotkeyDto(existing)), UiJsonContext.Default.UiShortcutResultMessage);
            }
            return;
        }
        if (id == DefaultPresetAction)
        {
            await RestoreDisplay(null);
            return;
        }
        if (HasDraft) return;
        var preset = id == NextPresetAction ? preferences.NextPreset(activePreset) :
            preferences.Presets.FirstOrDefault(item => item.Id == id);
        if (preset is not null) await ApplyPreset(preset);
    }

    private Hotkey? AssignedShortcut(Guid action) =>
        action == NextPresetAction ? preferences.NextShortcut :
        action == DefaultPresetAction ? preferences.DefaultShortcut :
        preferences.Presets.FirstOrDefault(preset => preset.Id == action)?.Shortcut;

    private Guid ParseShortcutTarget(string? targetId) =>
        string.Equals(targetId, NextTargetKey, StringComparison.OrdinalIgnoreCase) ? NextPresetAction :
        string.Equals(targetId, DefaultTargetKey, StringComparison.OrdinalIgnoreCase) ? DefaultPresetAction :
        Guid.TryParse(targetId, out var parsed) ? parsed : NextPresetAction;

    private async void HandleWebMessage(string raw)
    {
        UiCommand? cmd;
        try { cmd = JsonSerializer.Deserialize(raw, UiJsonContext.Default.UiCommand); }
        catch (JsonException) { return; }
        if (cmd is null) return;

        switch (cmd.Action)
        {
            case "ready":
                uiReady = true;
                PushState();
                if (verifyUiDirectory is not null)
                    _ = RunUiVerificationCaptureAsync(verifyUiDirectory);
                break;

            case "window":
                if (cmd.WindowCommand == "minimize")
                    ShowWindowNative(hwnd, 6 /* SW_MINIMIZE */);
                else if (cmd.WindowCommand == "maximize")
                    ShowWindowNative(hwnd, IsZoomed(hwnd) ? 9 /* SW_RESTORE */ : 3 /* SW_MAXIMIZE */);
                else if (cmd.WindowCommand == "close")
                    HideToTray();
                break;

            case "navigate":
                if (cmd.Page is "Displays" or "Presets" or "Settings" && cmd.Page != currentPage)
                {
                    currentPage = cmd.Page;
                    if (currentPage != "Displays") CancelHiddenPreview();
                    PushState();
                }
                break;

            case "selectDisplay":
                if (busy || cmd.MonitorId is null || SameId(selected?.Id, cmd.MonitorId)) break;
                if (displays.FirstOrDefault(d => SameId(d.Id, cmd.MonitorId)) is not { } nextDisplay) break;
                if (HasDraft) await RunDisplayOperation(RevertPreview);
                if (closing || busy) break;
                selected = nextDisplay;
                LoadDraft();
                PushState();
                break;

            case "setChannel":
                if (Enum.TryParse<ColorChannel>(cmd.Channel, ignoreCase: true, out var parsedChannel))
                {
                    channel = parsedChannel;
                    PushState();
                }
                break;

            case "adjust":
                if (cmd.Value is { } val && double.IsFinite(val) &&
                    Enum.TryParse<Adjustment>(cmd.Kind, ignoreCase: true, out var adj))
                {
                    var targetCh = cmd.Channel is not null && Enum.TryParse<ColorChannel>(cmd.Channel, true, out var c) ? c : channel;
                    var rounded = Math.Round(val, adj == Adjustment.Gamma ? 2 : 0);
                    var clamped = adj switch
                    {
                        Adjustment.Brightness => Math.Clamp(rounded, -125, 125),
                        Adjustment.Contrast => Math.Clamp(rounded, -82, 82),
                        _ => Math.Clamp(rounded, 0.5, 6.0)
                    };
                    UpdateDraft(draft.With(targetCh, adj, clamped));
                }
                break;

            case "adjustVibrance":
                if (cmd.IntValue is { } vib && selected is { CanAdjustVibrance: true })
                {
                    UpdateDraft(draft.WithVibrance(Math.Clamp(vib, ColorSettings.MinVibrance, ColorSettings.MaxVibrance)));
                }
                break;

            case "resetDefaults":
                UpdateDraft(ChannelSettingsForReset());
                break;

            case "apply":
                await ApplyCurrentDraft();
                break;

            case "revert":
                if (HasDraft) await RunDisplayOperation(RevertPreview);
                break;

            case "restoreDisplay":
                await RestoreDisplay(cmd.MonitorId);
                break;

            case "identify":
                identifyOverlay.Show(displays);
                break;

            case "preparePresetModal":
                await PreparePresetModalAsync(cmd.PresetId);
                break;

            case "savePreset":
                SavePresetFromModal(cmd);
                break;

            case "applyPreset":
                if (string.Equals(cmd.PresetId, DefaultTargetKey, StringComparison.OrdinalIgnoreCase))
                    await RestoreDisplay(null);
                else if (Guid.TryParse(cmd.PresetId, out var applyId) &&
                         preferences.Presets.FirstOrDefault(p => p.Id == applyId) is { } targetPreset)
                    await ApplyPreset(targetPreset);
                break;

            case "movePreset":
                if (Guid.TryParse(cmd.PresetId, out var moveId) && cmd.Offset is { } offset)
                    MovePreset(moveId, offset);
                break;

            case "deletePreset":
                if (Guid.TryParse(cmd.PresetId, out var delId) &&
                    preferences.Presets.FirstOrDefault(p => p.Id == delId) is { } delPreset)
                {
                    shell.Bind(delPreset.Id, null);
                    preferences.Presets.RemoveAll(item => item.Id == delPreset.Id);
                    if (preferences.SignInPreset == delPreset.Id) preferences.SignInPreset = null;
                    if (activePreset == delPreset.Id) activePreset = null;
                    SavePreferences();
                    PushState();
                }
                break;

            case "prepareReassignModal":
                if (Guid.TryParse(cmd.PresetId, out var reId) &&
                    preferences.Presets.FirstOrDefault(p => p.Id == reId) is { } rePreset)
                {
                    PrepareReassignModal(rePreset);
                }
                break;

            case "reassignMonitor":
                if (Guid.TryParse(cmd.PresetId, out var presetGuid) &&
                    preferences.Presets.FirstOrDefault(p => p.Id == presetGuid) is { } presetToUpdate &&
                    cmd.FromMonitorId is not null && cmd.ToMonitorId is not null &&
                    displays.FirstOrDefault(d => d.CanAdjust && SameId(d.Id, cmd.ToMonitorId)) is { } toDisplay)
                {
                    ReplacePreset(presetToUpdate with
                    {
                        Entries = presetToUpdate.Entries.Select(entry => SameId(entry.MonitorId, cmd.FromMonitorId)
                            ? entry with { MonitorId = toDisplay.Id, MonitorName = toDisplay.Name }
                            : entry).ToList()
                    });
                    SavePreferences();
                    Report($"Reassigned monitor to {toDisplay.Name}.", "success");
                    PushState();
                }
                break;

            case "beginRecordShortcut":
                recordingShortcutTarget = cmd.TargetId;
                break;

            case "endRecordShortcut":
                recordingShortcutTarget = null;
                break;

            case "setManualShortcutOpen":
                manualShortcutOpen = cmd.BoolValue == true;
                break;

            case "setShortcut":
                ApplyShortcutCommand(cmd);
                break;

            case "setKeepInTray":
                if (cmd.BoolValue is { } keepInTray)
                {
                    if (!shell.SetTray(keepInTray))
                    {
                        Report("The system tray icon could not be updated.", "warning");
                        PushState();
                        break;
                    }
                    preferences.KeepInTray = keepInTray;
                    SavePreferences();
                    PushState();
                }
                break;

            case "setStartWithWindows":
                if (cmd.BoolValue is { } startWin)
                {
                    if (!StartupManager.SetEnabled(startWin))
                        Report("Windows could not change the startup setting.", "warning");
                    PushState();
                }
                break;

            case "setStartInTray":
                if (cmd.BoolValue is { } startTray)
                {
                    preferences.StartInTray = startTray;
                    SavePreferences();
                    PushState();
                }
                break;

            case "setSignInPreset":
                preferences.SignInPreset = Guid.TryParse(cmd.PresetId, out var signInGuid) &&
                    preferences.Presets.Any(p => p.Id == signInGuid) ? signInGuid : null;
                SavePreferences();
                PushState();
                break;

            case "dismissBanner":
                banner = null;
                PushState();
                break;
        }
    }

    private async Task PreparePresetModalAsync(string? presetIdText)
    {
        if (busy || closing) return;
        Preset? original = Guid.TryParse(presetIdText, out var editId)
            ? preferences.Presets.FirstOrDefault(p => p.Id == editId)
            : null;

        PresetEntry? previewSnapshot = null;
        if (HasDraft)
        {
            await RunDisplayOperation(async () =>
            {
                if (draftPending) await WriteLiveDraft();
                if (liveColor is { } accepted && selected is { } display)
                    previewSnapshot = new(display.Id, display.Name, accepted);
            });
        }
        latestModalPreviewSnapshot = previewSnapshot;

        var candidates = new List<UiPresetCandidateDto>();
        var seen = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        if (original is not null)
        {
            foreach (var entry in original.Entries)
            {
                var connected = displays.Any(d => SameId(d.Id, entry.MonitorId));
                seen[entry.MonitorId] = candidates.Count;
                candidates.Add(new UiPresetCandidateDto(
                    entry.MonitorId,
                    entry.MonitorName,
                    connected ? entry.MonitorName : entry.MonitorName + " (disconnected)",
                    connected,
                    true,
                    entry.Color,
                    null,
                    Describe(entry.Color),
                    null));
            }
        }

        foreach (var display in displays)
        {
            var color = previewSnapshot is { } live && SameId(live.MonitorId, display.Id)
                ? live.Color
                : confirmed.GetValueOrDefault(display.Id);
            var include = original is null && (color is not null || SameId(selected?.Id, display.Id));
            if (color is null && original is null && display.CanAdjust) color = ColorSettings.Neutral;
            if (color is null) continue;

            if (!seen.TryGetValue(display.Id, out var idx))
            {
                seen[display.Id] = candidates.Count;
                candidates.Add(new UiPresetCandidateDto(
                    display.Id,
                    display.Name,
                    display.Label,
                    true,
                    include,
                    color,
                    null,
                    Describe(color),
                    null));
            }
            else if (candidates[idx].SavedColor != color)
            {
                candidates[idx] = candidates[idx] with
                {
                    Label = display.Label,
                    CurrentColor = color,
                    CurrentDescription = Describe(color)
                };
            }
        }

        if (candidates.Count == 0) return;
        if (original is null && candidates.All(c => !c.Included))
            candidates[0] = candidates[0] with { Included = true };

        SendJson(new UiPresetModalMessage("presetModal", original?.Id.ToString(), original?.Name ?? "", candidates),
            UiJsonContext.Default.UiPresetModalMessage);
    }

    private void SavePresetFromModal(UiCommand cmd)
    {
        var trimmed = (cmd.Name ?? "").Trim();
        if (trimmed.Length == 0 || trimmed.Length > 64 || cmd.Monitors is not { Count: > 0 }) return;

        Preset? original = Guid.TryParse(cmd.PresetId, out var editId)
            ? preferences.Presets.FirstOrDefault(p => p.Id == editId)
            : null;

        if (preferences.Presets.Any(p => p.Id != original?.Id && SameId(p.Name, trimmed)))
        {
            Report("A preset with that name already exists.", "warning");
            PushState();
            return;
        }

        var entries = new List<PresetEntry>();
        foreach (var sel in cmd.Monitors)
        {
            var existingEntry = original?.Entries.FirstOrDefault(e => SameId(e.MonitorId, sel.MonitorId));
            var liveDisplay = displays.FirstOrDefault(d => SameId(d.Id, sel.MonitorId));
            ColorSettings? currentColor = null;
            if (liveDisplay is not null)
            {
                currentColor = latestModalPreviewSnapshot is { } snap && SameId(snap.MonitorId, liveDisplay.Id)
                    ? snap.Color
                    : confirmed.GetValueOrDefault(liveDisplay.Id)
                      ?? (original is null && liveDisplay.CanAdjust ? ColorSettings.Neutral : null);
            }

            if (existingEntry is not null)
            {
                var chosenColor = sel.UseCurrentColor && currentColor is not null ? currentColor : existingEntry.Color;
                entries.Add(new PresetEntry(existingEntry.MonitorId, liveDisplay?.Name ?? existingEntry.MonitorName, chosenColor));
            }
            else if (liveDisplay is not null && currentColor is not null)
            {
                entries.Add(new PresetEntry(liveDisplay.Id, liveDisplay.Name, currentColor));
            }
        }

        if (entries.Count == 0) return;
        var saved = new Preset(original?.Id ?? Guid.NewGuid(), trimmed, entries, original?.Shortcut);
        if (original is null) preferences.Presets.Add(saved);
        else ReplacePreset(saved);
        SavePreferences();
        Report(original is null ? $"Saved preset \"{trimmed}\"." : $"Updated preset \"{trimmed}\".", "success");
        PushState();
    }

    private void PrepareReassignModal(Preset preset)
    {
        var missing = preset.Entries.Where(entry => !displays.Any(display => SameId(display.Id, entry.MonitorId)))
            .Select(e => new UiReassignEndpointDto(e.MonitorId, e.MonitorName, e.MonitorName)).ToList();
        var available = displays.Where(display => display.CanAdjust &&
                preset.Entries.All(entry => !SameId(display.Id, entry.MonitorId)))
            .Select(d => new UiReassignEndpointDto(d.Id, d.Name, d.Label)).ToList();

        if (missing.Count == 0 || available.Count == 0)
        {
            Report("Reassignment requires a disconnected preset entry and a compatible display outside this preset.", "info");
            PushState();
            return;
        }

        SendJson(new UiReassignModalMessage("reassignModal", preset.Id.ToString(), preset.Name, missing, available),
            UiJsonContext.Default.UiReassignModalMessage);
    }

    private void ApplyShortcutCommand(UiCommand cmd)
    {
        var targetId = cmd.TargetId ?? NextTargetKey;
        var actionGuid = ParseShortcutTarget(targetId);
        var key = cmd.Key ?? 0u;
        var modifiers = (HotkeyModifiers)(cmd.Modifiers ?? 0u);
        Hotkey? shortcut = key == 0 ? null : new Hotkey(modifiers, key);

        if (shortcut is { IsValid: false })
        {
            SendJson(new UiShortcutResultMessage("shortcutResult", targetId, false,
                "Use Ctrl or Alt with a letter, number, or F1–F11.", null),
                UiJsonContext.Default.UiShortcutResultMessage);
            return;
        }

        if (!shell.Bind(actionGuid, shortcut))
        {
            SendJson(new UiShortcutResultMessage("shortcutResult", targetId, false,
                "That shortcut is already in use. The previous assignment is still in place.", null),
                UiJsonContext.Default.UiShortcutResultMessage);
            return;
        }

        if (actionGuid == NextPresetAction) preferences.NextShortcut = shortcut;
        else if (actionGuid == DefaultPresetAction) preferences.DefaultShortcut = shortcut;
        else if (preferences.Presets.FirstOrDefault(p => p.Id == actionGuid) is { } preset)
            ReplacePreset(preset with { Shortcut = shortcut });

        recordingShortcutTarget = null;
        manualShortcutOpen = false;
        SavePreferences();
        SendJson(new UiShortcutResultMessage("shortcutResult", targetId, true, "", ToHotkeyDto(shortcut)),
            UiJsonContext.Default.UiShortcutResultMessage);
        PushState();
    }

    private ColorSettings ChannelSettingsForReset()
    {
        if (channel == ColorChannel.All)
        {
            var current = selected is not null && currentVibrances.TryGetValue(selected.Id, out var value)
                ? value : ColorSettings.DefaultVibrance;
            return selected is { CanAdjustVibrance: true } &&
                (draft.Vibrance is not null || current != ColorSettings.DefaultVibrance)
                ? ColorSettings.Neutral.WithVibrance(ColorSettings.DefaultVibrance)
                : ColorSettings.Neutral;
        }
        var color = draft;
        foreach (var adjustment in Enum.GetValues<Adjustment>())
            color = color.With(channel, adjustment, ColorSettings.Neutral.Get(channel, adjustment)!.Value);
        return color;
    }

    private void ReplacePreset(Preset preset)
    {
        var index = preferences.Presets.FindIndex(item => item.Id == preset.Id);
        if (index >= 0) preferences.Presets[index] = preset;
    }

    private void MovePreset(Guid id, int offset)
    {
        var items = preferences.Presets;
        var index = items.FindIndex(item => item.Id == id);
        var target = index + offset;
        if (index < 0 || target < 0 || target >= items.Count) return;
        (items[index], items[target]) = (items[target], items[index]);
        SavePreferences();
        PushState();
    }

    private void SavePreferences()
    {
        if (!preferencesWritable)
        {
            Report("Saved preferences were unreadable. Changes are available for this session only.", "warning");
            return;
        }
        try { preferenceFile.Write(preferences); }
        catch (Exception error) when (IsStorageError(error))
        {
            Report("Preferences could not be saved. " + error.Message, "warning");
        }
    }

    private (int Seconds, double Progress, string Status) ComputeStatusInfo()
    {
        var remainingMs = Math.Max(0, previewDeadline - Environment.TickCount64);
        var seconds = (int)((remainingMs + 999) / 1000);
        var progress = liveColor is not null ? Math.Clamp(remainingMs / 15_000.0, 0, 1) : 0;
        var status = recoveryUnavailable ? "Display recovery is paused." : selected?.Unavailable ??
            (draftPending || liveUpdate is { IsCompleted: false } ? "Updating display…" :
                liveColor is not null ? $"Live preview · Reverts in {seconds}s" :
                selected is not null && confirmed.ContainsKey(selected.Id) ? "SDR · Color applied" : "SDR · Adjustments preview live");
        return (seconds, progress, status);
    }

    private void PushPreviewTick()
    {
        if (!uiReady || !webView.IsReady) return;
        var (seconds, progress, status) = ComputeStatusInfo();
        SendJson(new UiPreviewTickMessage("previewTick", HasDraft, liveColor is not null, seconds, progress, status),
            UiJsonContext.Default.UiPreviewTickMessage);
    }

    private void PushState()
    {
        if (!uiReady || !webView.IsReady) return;
        var (seconds, progress, status) = ComputeStatusInfo();
        var startupInfo = StartupManager.Query();

        var displayDtos = displays.Select((d, i) => new UiDisplayDto(
            i + 1,
            d.Id,
            d.Name,
            d.Source,
            d.Label,
            d.X,
            d.Y,
            d.Width,
            d.Height,
            d.CanAdjust,
            d.CanAdjustVibrance,
            d.Unavailable,
            confirmed.ContainsKey(d.Id),
            currentVibrances.GetValueOrDefault(d.Id, ColorSettings.DefaultVibrance))).ToList();

        var presetDtos = new List<UiPresetDto>
        {
            new(DefaultTargetKey, DefaultPresetName, true, activePreset == DefaultPresetAction,
                ToHotkeyDto(preferences.DefaultShortcut), [])
        };
        foreach (var preset in preferences.Presets)
        {
            presetDtos.Add(new UiPresetDto(
                preset.Id.ToString(),
                preset.Name,
                false,
                activePreset == preset.Id,
                ToHotkeyDto(preset.Shortcut),
                preset.Entries.Select(e => new UiPresetEntryDto(
                    e.MonitorId,
                    e.MonitorName,
                    displays.Any(d => SameId(d.Id, e.MonitorId)),
                    e.Color)).ToList()));
        }

        var settingsDto = new UiSettingsDto(
            preferences.KeepInTray,
            startupInfo.IsEnabled,
            startupInfo.CanToggle,
            startupInfo.StatusMessage,
            preferences.StartInTray,
            preferences.SignInPreset?.ToString());

        var activePresetKey = activePreset == DefaultPresetAction ? DefaultTargetKey : activePreset?.ToString();

        var stateMsg = new UiAppStateMessage(
            "state",
            currentPage,
            ready,
            busy,
            recoveryUnavailable,
            IsZoomed(hwnd),
            displayDtos,
            selected?.Id,
            channel.ToString(),
            draft,
            EffectiveVibrance,
            HasDraft,
            liveColor is not null,
            seconds,
            progress,
            status,
            activePresetKey,
            ToHotkeyDto(preferences.NextShortcut),
            presetDtos,
            settingsDto,
            banner);

        SendJson(stateMsg, UiJsonContext.Default.UiAppStateMessage);
    }

    private void SendJson<T>(T payload, System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> typeInfo)
    {
        if (!webView.IsReady) return;
        webView.PostJson(JsonSerializer.Serialize(payload, typeInfo));
    }

    private static UiHotkeyDto? ToHotkeyDto(Hotkey? hotkey) =>
        hotkey is null ? null : new UiHotkeyDto((uint)hotkey.Modifiers, hotkey.Key, hotkey.ToString());

    private static string Describe(ColorSettings color) =>
        $"Red {DescribeChannel(color.Red)} · Green {DescribeChannel(color.Green)} · Blue {DescribeChannel(color.Blue)}" +
        (color.Vibrance is { } vibrance ? $" · Vibrance {vibrance}%" : "");

    private static string DescribeChannel(ChannelSettings c) =>
        $"B {c.Brightness:+#;-#;0}, C {c.Contrast:+#;-#;0}, γ {c.Gamma:0.##}";

    private void Report(string text, string severity = "info")
    {
        if (string.IsNullOrWhiteSpace(text)) return;
        banner = new UiBannerDto(++bannerSeq, text, severity);
    }

    private void ShowResults(IReadOnlyList<DisplayResult> results, string success)
    {
        var failures = results.Where(result => !result.Success).ToArray();
        var message = failures.Length == 0
            ? success
            : string.Join("  ", results.Select(result => $"{result.MonitorName} · {result.Message}"));
        if (!string.IsNullOrWhiteSpace(message))
            Report(message, failures.Length == 0 ? "success" : "warning");
    }

    private IReadOnlyList<(string Name, bool Checked, bool SeparatorAfter, Action? Action)> TrayMenu()
    {
        var menu = new List<(string, bool, bool, Action?)>
        {
            ($"Open {AppName}", false, true, ShowWindow)
        };
        if (preferences.Presets.Count > 0)
        {
            menu.Add(("Next preset", false, false, () => PostToUi(() => RunShortcut(NextPresetAction))));
            for (var i = 0; i < preferences.Presets.Count; i++)
            {
                var preset = preferences.Presets[i];
                var isLast = i == preferences.Presets.Count - 1;
                menu.Add((preset.Name, preset.Id == activePreset, isLast, () => PostToUi(() => _ = ApplyPreset(preset))));
            }
        }
        menu.Add((DefaultPresetName, activePreset == DefaultPresetAction, true, () => PostToUi(() => _ = RestoreDisplay(null))));
        menu.Add(("Quit", false, false, () => PostToUi(() => _ = QuitAsync())));
        return menu;
    }

    private async Task RunUiVerificationCaptureAsync(string outDir)
    {
        try
        {
            while (!ready) await Task.Delay(50);
            await Task.Delay(400);
            await webView.CapturePreviewPngAsync(Path.Combine(outDir, "01-displays.png"));

            currentPage = "Presets";
            PushState();
            await Task.Delay(250);
            await webView.CapturePreviewPngAsync(Path.Combine(outDir, "02-presets.png"));

            currentPage = "Settings";
            PushState();
            await Task.Delay(250);
            await webView.CapturePreviewPngAsync(Path.Combine(outDir, "03-settings.png"));

            currentPage = "Displays";
            PushState();
            await Task.Delay(200);
            await PreparePresetModalAsync(null);
            await Task.Delay(250);
            await webView.CapturePreviewPngAsync(Path.Combine(outDir, "04-preset-modal.png"));
        }
        finally
        {
            await QuitAsync();
        }
    }

    private async Task QuitAsync()
    {
        if (closing) return;
        closing = true;
        StopPreviewTimer();
        KillTimer(hwnd, TopologyTimerId);
        identifyOverlay.Dispose();

        if (verifyUiDirectory is null)
        {
            try
            {
                await OnDisplayThread(() =>
                {
                    controller.Restore();
                    backend.Dispose();
                    return true;
                });
            }
            catch (Exception error) when (IsStorageError(error))
            {
                System.Diagnostics.Debug.WriteLine(error);
                backend.Dispose();
            }
        }
        else
        {
            backend.Dispose();
        }

        webView.Dispose();
        shell.Dispose();
        DestroyWindow(hwnd);
    }

    private void RestoreOnSessionEnd()
    {
        if (verifyUiDirectory is not null) return;
        try { OnDisplayThread(() => controller.Restore()).Wait(TimeSpan.FromSeconds(2)); }
        catch (AggregateException error) { System.Diagnostics.Debug.WriteLine(error); }
    }

    private void UpdateWebViewLayout()
    {
        if (webView is not { IsReady: true }) return;
        GetClientRect(hwnd, out var client);
        // Leave a 4px top resize edge when unmaximized so top-border Win32 resizing stays effortless
        var topInset = IsZoomed(hwnd) ? 0 : Math.Max(3, (int)Math.Round(4.0 * GetDpiForWindow(hwnd) / 96.0));
        var bounds = new NativeRect
        {
            Left = 0,
            Top = topInset,
            Right = client.Right,
            Bottom = client.Bottom
        };
        // Set bounds directly via controller
        webView.UpdateBoundsWithRect(bounds.Left, bounds.Top, bounds.Right, bounds.Bottom);
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static IntPtr StaticWndProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam) =>
        currentInstance is { } win && win.hwnd == hwnd
            ? win.WndProc(hwnd, msg, wParam, lParam)
            : DefWindowProc(hwnd, msg, wParam, lParam);

    private unsafe IntPtr WndProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        switch (msg)
        {
            case DispatchMessageId:
                syncContext.Drain();
                return IntPtr.Zero;

            case 0x0083 when wParam != IntPtr.Zero: // WM_NCCALCSIZE
            {
                var ncp = (NcCalcSizeParams*)lParam;
                if (IsZoomed(hwnd))
                {
                    var monitor = MonitorFromWindow(hwnd, 2);
                    var info = new MonitorInfo { Size = (uint)sizeof(MonitorInfo) };
                    if (GetMonitorInfo(monitor, ref info))
                        ncp->Rect0 = info.Work;
                    return IntPtr.Zero;
                }
                var top = ncp->Rect0.Top;
                var result = DefWindowProc(hwnd, msg, wParam, lParam);
                ncp->Rect0.Top = top;
                return result;
            }

            case 0x0084: // WM_NCHITTEST
            {
                var baseHit = DefWindowProc(hwnd, msg, wParam, lParam);
                if (baseHit.ToInt64() != 1 /* HTCLIENT */) return baseHit;
                if (!IsZoomed(hwnd))
                {
                    var pt = new NativePoint
                    {
                        X = (short)(lParam.ToInt64() & 0xFFFF),
                        Y = (short)((lParam.ToInt64() >> 16) & 0xFFFF)
                    };
                    ScreenToClient(hwnd, ref pt);
                    var grip = Math.Max(4, (int)Math.Round(6.0 * GetDpiForWindow(hwnd) / 96.0));
                    GetClientRect(hwnd, out var rc);
                    if (pt.Y < grip)
                    {
                        if (pt.X < grip * 2) return new IntPtr(13 /* HTTOPLEFT */);
                        if (pt.X >= rc.Right - grip * 2) return new IntPtr(14 /* HTTOPRIGHT */);
                        return new IntPtr(12 /* HTTOP */);
                    }
                }
                return new IntPtr(1 /* HTCLIENT */);
            }

            case 0x0024: // WM_GETMINMAXINFO
            {
                var mmi = (MinMaxInfo*)lParam;
                var dpi = GetDpiForWindow(hwnd);
                var scale = dpi > 0 ? dpi / 96.0 : 1.0;
                mmi->MinTrackSize.X = (int)Math.Round(780 * scale);
                mmi->MinTrackSize.Y = (int)Math.Round(560 * scale);
                return IntPtr.Zero;
            }

            case 0x0005: // WM_SIZE
            {
                var sizeType = wParam.ToInt64();
                if (sizeType == 1 /* SIZE_MINIMIZED */)
                {
                    if (!closing && preferences.KeepInTray && shell.SetTray(true))
                        HideToTray();
                    else
                        CancelHiddenPreview();
                }
                else
                {
                    UpdateWebViewLayout();
                    if (uiReady && webView.IsReady)
                        SendJson(new UiWindowStateMessage("windowState", sizeType == 2 /* SIZE_MAXIMIZED */),
                            UiJsonContext.Default.UiWindowStateMessage);
                }
                return IntPtr.Zero;
            }

            case 0x0003: // WM_MOVE
                webView?.NotifyPositionChanged();
                return IntPtr.Zero;

            case 0x02E0: // WM_DPICHANGED
            {
                var suggested = (NativeRect*)lParam;
                SetWindowPos(hwnd, IntPtr.Zero, suggested->Left, suggested->Top,
                    suggested->Right - suggested->Left, suggested->Bottom - suggested->Top, 0x0004u | 0x0010u);
                UpdateWebViewLayout();
                return IntPtr.Zero;
            }

            case 0x0113: // WM_TIMER
                if ((nuint)wParam == PreviewTimerId) OnPreviewTimerTick();
                else if ((nuint)wParam == TopologyTimerId) OnTopologyTimerTick();
                return IntPtr.Zero;

            case 0x0010: // WM_CLOSE
                if (!closing)
                {
                    HideToTray();
                    return IntPtr.Zero;
                }
                break;

            case 0x0002: // WM_DESTROY
                PostQuitMessage(0);
                return IntPtr.Zero;
        }

        return DefWindowProc(hwnd, msg, wParam, lParam);
    }

    public void Dispose()
    {
        identifyOverlay.Dispose();
        webView.Dispose();
        shell.Dispose();
        backend.Dispose();
        if (backgroundBrush != IntPtr.Zero) DeleteObject(backgroundBrush);
        UnregisterClass(windowClassName, moduleInstance);
        if (ReferenceEquals(currentInstance, this)) currentInstance = null;
    }

    private static bool IsStorageError(Exception error) => error is IOException or UnauthorizedAccessException or JsonException or InvalidDataException;
    private static bool SameId(string? a, string? b) => StringComparer.OrdinalIgnoreCase.Equals(a, b);

    [StructLayout(LayoutKind.Sequential)]
    private unsafe struct WindowClass
    {
        public uint Size, Style;
        public delegate* unmanaged[Stdcall]<IntPtr, uint, IntPtr, IntPtr, IntPtr> Procedure;
        public int ClassExtra, WindowExtra;
        public IntPtr Instance, Icon, Cursor, Background;
        public char* MenuName;
        public char* Name;
        public IntPtr SmallIcon;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint { public int X, Y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct NcCalcSizeParams
    {
        public NativeRect Rect0, Rect1, Rect2;
        public IntPtr Pos;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MinMaxInfo
    {
        public NativePoint Reserved, MaxSize, MaxPosition, MinTrackSize, MaxTrackSize;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfo
    {
        public uint Size;
        public NativeRect Monitor;
        public NativeRect Work;
        public uint Flags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DwmMargins { public int Left, Right, Top, Bottom; }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr GetModuleHandle(string? module);
    [DllImport("user32.dll", EntryPoint = "RegisterClassExW", SetLastError = true)] private static extern ushort RegisterClassEx(ref WindowClass wc);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern bool UnregisterClass(string name, IntPtr instance);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern IntPtr CreateWindowEx(uint exStyle, string className,
        string title, uint style, int x, int y, int width, int height, IntPtr parent, IntPtr menu, IntPtr instance, IntPtr param);
    [DllImport("user32.dll")] private static extern bool DestroyWindow(IntPtr hwnd);
    [DllImport("user32.dll", EntryPoint = "ShowWindow")] private static extern bool ShowWindowNative(IntPtr hwnd, int cmdShow);
    [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern bool IsZoomed(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr hwnd);
    [DllImport("user32.dll", EntryPoint = "DefWindowProcW")] private static extern IntPtr DefWindowProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll")] private static extern IntPtr LoadCursor(IntPtr instance, IntPtr cursorName);
    [DllImport("user32.dll")] private static extern uint GetDpiForWindow(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern bool GetClientRect(IntPtr hwnd, out NativeRect rect);
    [DllImport("user32.dll")] private static extern bool ScreenToClient(IntPtr hwnd, ref NativePoint pt);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr hwnd, IntPtr after, int x, int y, int cx, int cy, uint flags);
    [DllImport("user32.dll")] private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint flags);
    [DllImport("user32.dll", EntryPoint = "GetMonitorInfoW")] private static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorInfo info);
    [DllImport("user32.dll")] private static extern nuint SetTimer(IntPtr hwnd, nuint id, uint elapse, IntPtr proc);
    [DllImport("user32.dll")] private static extern bool KillTimer(IntPtr hwnd, nuint id);
    [DllImport("user32.dll")] private static extern void PostQuitMessage(int exitCode);
    [DllImport("user32.dll", EntryPoint = "MessageBoxW", CharSet = CharSet.Unicode)] private static extern int MessageBox(IntPtr hwnd, string text, string caption, uint type);
    [DllImport("gdi32.dll")] private static extern IntPtr CreateSolidBrush(uint color);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(IntPtr obj);
    [DllImport("dwmapi.dll")] private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int val, int size);
    [DllImport("dwmapi.dll")] private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref uint val, int size);
    [DllImport("dwmapi.dll")] private static extern int DwmExtendFrameIntoClientArea(IntPtr hwnd, ref DwmMargins margins);
}
