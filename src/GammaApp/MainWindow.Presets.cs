using GammaApp.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.ApplicationModel;

namespace GammaApp;

public sealed partial class MainWindow
{
    private async void NewPreset_Click(object sender, RoutedEventArgs args)
    {
        if (dialogOpen || busy || closing) return;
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
        await EditPreset(null, previewSnapshot);
    }

    private void DrawPresets()
    {
        PresetCards.Children.Clear();
        PresetHint.Text = preferences.Presets.Count > 0
            ? "Presets apply in this order when you use Next preset."
            : "Save your display settings to create a custom preset.";
        for (var i = -1; i < preferences.Presets.Count; i++)
        {
            var isDefault = i == -1;
            var preset = isDefault ? new Preset(DefaultPresetAction, DefaultPresetName, [], preferences.DefaultShortcut) :
                preferences.Presets[i];
            var title = new TextBlock
            {
                Text = preset.Id == activePreset ? preset.Name + " · Selected" : preset.Name,
                FontSize = 18, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap
            };
            var monitorNames = isDefault ? "Restores original color on all displays." : string.Join(", ", preset.Entries.Select(entry =>
                displays.Any(display => SameId(display.Id, entry.MonitorId)) ? entry.MonitorName : entry.MonitorName + " (disconnected)"));
            var detail = new TextBlock { Text = monitorNames, TextWrapping = TextWrapping.Wrap };
            var shortcut = BuildShortcutControls(preset);
            var toolbar = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, VerticalAlignment = VerticalAlignment.Top };
            var apply = new Button { Content = "Apply" };
            AutomationProperties.SetName(apply, $"Apply {preset.Name}");
            apply.Click += async (_, _) =>
            {
                if (isDefault) await RestoreDisplay(null);
                else await ApplyPreset(preset);
            };
            toolbar.Children.Add(apply);
            if (!isDefault)
            {
                var menu = new MenuFlyout();
                AddMenu("Edit preset", async () => await EditPreset(preset));
                AddMenu("Reassign a monitor", async () => await ReassignMonitor(preset));
                AddMenu("Move up", () => MovePreset(preset.Id, -1), i > 0);
                AddMenu("Move down", () => MovePreset(preset.Id, 1), i < preferences.Presets.Count - 1);
                menu.Items.Add(new MenuFlyoutSeparator());
                AddMenu("Delete", async () => await DeletePreset(preset));
                var options = new Button { Content = new FontIcon { Glyph = "\uE712", FontSize = 16 }, Flyout = menu };
                AutomationProperties.SetName(options, $"Options for {preset.Name}");
                toolbar.Children.Add(options);

                void AddMenu(string label, Action action, bool enabled = true)
                {
                    var item = new MenuFlyoutItem { Text = label, IsEnabled = enabled };
                    item.Click += (_, _) => action();
                    menu.Items.Add(item);
                }
            }
            var layout = new Grid { ColumnSpacing = 14 };
            layout.ColumnDefinitions.Add(new ColumnDefinition());
            layout.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            layout.Children.Add(new StackPanel { Spacing = 4, Children = { title, detail, shortcut } });
            Grid.SetColumn(toolbar, 1);
            layout.Children.Add(toolbar);
            var card = new Border
            {
                Style = (Style)Root.Resources["PresetCardStyle"],
                CornerRadius = new CornerRadius(10), Padding = new Thickness(16), Child = layout
            };
            PresetCards.Children.Add(card);

        }
    }

    private async Task EditPreset(Preset? original, PresetEntry? previewSnapshot = null)
    {
        if (dialogOpen || busy || closing) return;
        var name = new TextBox { Header = "Preset name", Text = original?.Name ?? "", MaxLength = 64 };
        var selection = new StackPanel { Spacing = 6 };
        selection.Children.Add(name);
        selection.Children.Add(new TextBlock { Text = "Include these monitors", Margin = new Thickness(0, 8, 0, 0) });
        var candidates = new Dictionary<string, (PresetEntry Entry, CheckBox Check)>(StringComparer.OrdinalIgnoreCase);
        var update = new Dictionary<string, (PresetEntry Entry, CheckBox Check)>(StringComparer.OrdinalIgnoreCase);
        if (original is not null)
            foreach (var entry in original.Entries)
                AddCandidate(entry, true, displays.Any(display => SameId(display.Id, entry.MonitorId)) ? "" : " (disconnected)");
        foreach (var display in displays)
        {
            var color = previewSnapshot is { } live && SameId(live.MonitorId, display.Id) ? live.Color :
                confirmed.GetValueOrDefault(display.Id);
            var include = original is null && (color is not null || SameId(selected?.Id, display.Id));
            if (color is null && original is null && display.CanAdjust) color = ColorSettings.Neutral;
            if (color is null) continue;
            var pending = new PresetEntry(display.Id, display.Name, color);
            if (!candidates.TryGetValue(display.Id, out var existing))
            {
                AddCandidate(pending, include, "", display.Label);
                continue;
            }
            if (existing.Entry.Color != color)
            {
                var check = new CheckBox { Content = $"Use current color for {display.Name}", Margin = new Thickness(22, -6, 0, 0) };
                ToolTipService.SetToolTip(check, Describe(color));
                selection.Children.Add(check);
                update.Add(display.Id, (pending, check));
            }
        }
        if (candidates.Count == 0) return;
        if (original is null && candidates.Values.All(candidate => candidate.Check.IsChecked != true))
            candidates.Values.First().Check.IsChecked = true;
        var dialog = MakeDialog(original is null ? "Save preset" : "Edit preset", selection, "Save");
        void Validate()
        {
            var trimmed = name.Text.Trim();
            dialog.IsPrimaryButtonEnabled = trimmed.Length > 0 &&
                !preferences.Presets.Any(preset => preset.Id != original?.Id && SameId(preset.Name, trimmed)) &&
                candidates.Values.Any(candidate => candidate.Check.IsChecked == true);
        }
        name.TextChanged += (_, _) => Validate();
        foreach (var (_, check) in candidates.Values)
        {
            check.Checked += (_, _) => Validate();
            check.Unchecked += (_, _) => Validate();
        }
        Validate();
        if (await ShowDialog(dialog) != ContentDialogResult.Primary) return;
        var entries = candidates.Values.Where(candidate => candidate.Check.IsChecked == true)
            .Select(candidate => update.TryGetValue(candidate.Entry.MonitorId, out var value) && value.Check.IsChecked == true
                ? value.Entry : candidate.Entry).ToList();
        var saved = new Preset(original?.Id ?? Guid.NewGuid(), name.Text.Trim(), entries, original?.Shortcut);
        if (original is null) preferences.Presets.Add(saved);
        else ReplacePreset(saved);
        SaveAndRefresh();

        void AddCandidate(PresetEntry entry, bool include, string suffix, string? label = null)
        {
            var check = new CheckBox
            {
                Content = new TextBlock { Text = (label ?? entry.MonitorName) + suffix, TextWrapping = TextWrapping.Wrap },
                IsChecked = include
            };
            ToolTipService.SetToolTip(check, Describe(entry.Color));
            candidates.Add(entry.MonitorId, (entry, check));
            selection.Children.Add(check);
        }
    }

    private async Task ReassignMonitor(Preset preset)
    {
        var missing = preset.Entries.Where(entry => !displays.Any(display => SameId(display.Id, entry.MonitorId))).ToArray();
        var available = displays.Where(display => display.CanAdjust &&
            preset.Entries.All(entry => !SameId(display.Id, entry.MonitorId))).ToArray();
        if (missing.Length == 0 || available.Length == 0)
        {
            Report("Reassignment requires a disconnected preset entry and a compatible display outside this preset.");
            return;
        }
        var from = new ComboBox { Header = "Disconnected monitor", HorizontalAlignment = HorizontalAlignment.Stretch, SelectedIndex = -1 };
        foreach (var entry in missing) from.Items.Add(entry.MonitorName);
        from.SelectedIndex = 0;
        var to = new ComboBox { Header = "Connected monitor", HorizontalAlignment = HorizontalAlignment.Stretch };
        foreach (var display in available) to.Items.Add(display.Label);
        to.SelectedIndex = 0;
        var content = new StackPanel { Spacing = 10, Children = { from, to,
            new TextBlock { Text = "Keep the existing color settings and apply them to the selected monitor the next time you use this preset.", TextWrapping = TextWrapping.Wrap } } };
        if (await ShowDialog(MakeDialog("Reassign monitor", content, "Reassign")) != ContentDialogResult.Primary) return;
        var previous = missing[from.SelectedIndex];
        var displayToUse = available[to.SelectedIndex];
        ReplacePreset(preset with { Entries = preset.Entries.Select(entry => SameId(entry.MonitorId, previous.MonitorId)
            ? entry with { MonitorId = displayToUse.Id, MonitorName = displayToUse.Name } : entry).ToList() });
        SaveAndRefresh();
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
        SaveAndRefresh();
    }

    private async Task DeletePreset(Preset preset)
    {
        if (await ShowDialog(MakeDialog($"Delete {preset.Name}?", "This removes the saved preset and its shortcut.", "Delete")) != ContentDialogResult.Primary)
            return;
        shell.Bind(preset.Id, null);
        preferences.Presets.RemoveAll(item => item.Id == preset.Id);
        if (preferences.SignInPreset == preset.Id) preferences.SignInPreset = null;
        if (activePreset == preset.Id) activePreset = null;
        SaveAndRefresh();
    }

    private async void RunShortcut(Guid id)
    {
        if (!ready || closing) return;
        if (dialogOpen || manualShortcutOpen)
        {
            if (recordRegisteredShortcut is { } capture && AssignedShortcut(id) is { } shortcut) capture(shortcut);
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

    private async Task ApplyPreset(Preset preset, bool waitForDisplays = false)
    {
        if (!ready || closing || recoveryUnavailable) return;
        if (HasDraft) { Report("Apply or revert your live adjustment before switching presets."); return; }
        await RunDisplayOperation(async () =>
        {
            if (waitForDisplays)
                for (var attempt = 0; attempt < 3 && preset.Entries.Any(entry => !displays.Any(display => SameId(display.Id, entry.MonitorId))); attempt++)
                {
                    await Task.Delay(500);
                    if (closing) return;
                    await RefreshDisplays();
                }
            var results = await OnDisplayThread(() => controller.Apply(preset));
            activePreset = preset.Id;
            await RefreshDisplays();
            LoadDraft();
            DrawPresets();
            if (results.Count > 0) ShowResults(results, $"Applied {preset.Name}.");
        });
    }

    private void RefreshSettings()
    {
        syncing = true;
        KeepInTray.IsOn = preferences.KeepInTray;
        StartInTray.IsOn = preferences.StartInTray;
        StartWithWindows.IsEnabled = startupTask is not null &&
            startupTask.State is StartupTaskState.Disabled or StartupTaskState.Enabled;
        StartWithWindows.IsOn = startupTask?.State is StartupTaskState.Enabled or StartupTaskState.EnabledByPolicy;
        StartInTray.IsEnabled = StartWithWindows.IsOn;
        StartupPreset.IsEnabled = StartWithWindows.IsOn;
        StartupPreset.Items.Clear();
        StartupPreset.Items.Add("Do not change display color");
        foreach (var preset in preferences.Presets) StartupPreset.Items.Add(preset.Name);
        StartupPreset.SelectedIndex = preferences.Presets.FindIndex(item => item.Id == preferences.SignInPreset) + 1;
        NextShortcutEditor.Content = BuildShortcutControls(null);
        syncing = false;
    }

    private async Task RefreshStartupTask()
    {
        try
        {
            startupTask = await StartupTask.GetAsync(StartupTaskId);
            StartupStatus.Text = startupTask.State switch
            {
                StartupTaskState.DisabledByUser => $"Enable {AppName} in Windows Settings → Apps → Startup to allow it again.",
                StartupTaskState.DisabledByPolicy or StartupTaskState.EnabledByPolicy => "Managed by Windows policy.",
                _ => ""
            };
        }
        catch (Exception error) when (error is InvalidOperationException or System.Runtime.InteropServices.COMException or UnauthorizedAccessException)
        {
            StartupStatus.Text = "Windows startup controls are unavailable for this installation.";
        }
        StartupStatus.Visibility = string.IsNullOrEmpty(StartupStatus.Text) ? Visibility.Collapsed : Visibility.Visible;
        RefreshSettings();
    }

    private async void Startup_Toggled(object sender, RoutedEventArgs args)
    {
        if (syncing || startupTask is null) return;
        StartWithWindows.IsEnabled = false;
        try
        {
            if (StartWithWindows.IsOn) await startupTask.RequestEnableAsync();
            else startupTask.Disable();
        }
        catch (Exception error) when (error is InvalidOperationException or System.Runtime.InteropServices.COMException or UnauthorizedAccessException)
        {
            Report("Windows could not change the startup setting.", InfoBarSeverity.Warning);
        }
        await RefreshStartupTask();
    }

    private void Tray_Toggled(object sender, RoutedEventArgs args)
    {
        if (syncing) return;
        if (!shell.SetTray(KeepInTray.IsOn))
        {
            Report("The system tray icon could not be updated.", InfoBarSeverity.Warning);
            RefreshSettings();
            return;
        }
        preferences.KeepInTray = KeepInTray.IsOn;
        SavePreferences();
    }

    private void StartInTray_Toggled(object sender, RoutedEventArgs args)
    {
        if (syncing) return;
        preferences.StartInTray = StartInTray.IsOn;
        SavePreferences();
    }

    private void StartupPreset_Changed(object sender, SelectionChangedEventArgs args)
    {
        if (syncing || StartupPreset.SelectedIndex < 0) return;
        preferences.SignInPreset = StartupPreset.SelectedIndex == 0 ? null : preferences.Presets[StartupPreset.SelectedIndex - 1].Id;
        SavePreferences();
    }

    private ContentDialog MakeDialog(string title, object content, string action) => new()
    {
        XamlRoot = Root.XamlRoot, Title = title, Content = content, PrimaryButtonText = action,
        CloseButtonText = "Cancel", DefaultButton = ContentDialogButton.Primary
    };

    private async Task<ContentDialogResult> ShowDialog(ContentDialog dialog)
    {
        if (dialogOpen || closing) return ContentDialogResult.None;
        dialogOpen = true;
        try { return await dialog.ShowAsync(); }
        finally { dialogOpen = false; }
    }

    private void SaveAndRefresh()
    {
        SavePreferences();
        RefreshSettings();
        DrawPresets();
        RefreshEditor();
    }

    private void SavePreferences()
    {
        if (!preferencesWritable)
        {
            Report("Saved preferences were unreadable. Changes are available for this session only.", InfoBarSeverity.Warning);
            return;
        }
        try { preferenceFile.Write(preferences); }
        catch (Exception error) when (IsStorageError(error))
        {
            Report("Preferences could not be saved. " + error.Message, InfoBarSeverity.Warning);
        }
    }

    private static bool ValidatePreferences(Preferences state) => state.Version == 1 && state.Presets is not null &&
        state.NextShortcut is not { IsValid: false } && state.DefaultShortcut is not { IsValid: false } &&
        state.Presets.All(preset => preset is not null && preset.Id != Guid.Empty &&
            !string.IsNullOrWhiteSpace(preset.Name) && preset.Shortcut is not { IsValid: false } &&
            preset.Entries is { Count: > 0 } && preset.Entries.All(entry => entry is not null &&
                !string.IsNullOrWhiteSpace(entry.MonitorId) && !string.IsNullOrWhiteSpace(entry.MonitorName) && entry.Color?.IsValid == true) &&
            preset.Entries.Select(entry => entry.MonitorId).Distinct(StringComparer.OrdinalIgnoreCase).Count() == preset.Entries.Count) &&
        state.Presets.Select(preset => preset.Id).Distinct().Count() == state.Presets.Count &&
        state.Presets.Select(preset => preset.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count() == state.Presets.Count;
}
