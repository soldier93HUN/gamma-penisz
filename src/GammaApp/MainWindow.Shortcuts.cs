using GammaApp.Core;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Windows.System;
using Windows.UI.Core;

namespace GammaApp;

public sealed partial class MainWindow
{
    private const string ShortcutGuidance = "Use Ctrl or Alt with a letter, number, or F1–F11.";
    private static readonly uint[] ManualShortcutKeys = new uint[] { 0 }
        .Concat(Enumerable.Range(0x41, 26).Select(key => (uint)key))
        .Concat(Enumerable.Range(0x30, 10).Select(key => (uint)key))
        .Concat(Enumerable.Range(0x70, 11).Select(key => (uint)key)).ToArray();
    private Action<Hotkey>? recordRegisteredShortcut;
    private bool manualShortcutOpen;

    private Hotkey? AssignedShortcut(Guid action) =>
        action == NextPresetAction ? preferences.NextShortcut :
        action == DefaultPresetAction ? preferences.DefaultShortcut :
        preferences.Presets.FirstOrDefault(preset => preset.Id == action)?.Shortcut;

    private StackPanel BuildShortcutControls(Preset? preset)
    {
        var action = preset?.Id ?? NextPresetAction;
        var label = preset?.Name ?? "Next preset";
        var record = new Button { Content = "Record shortcut" };
        AutomationProperties.SetName(record, $"Record shortcut for {label}");
        record.Click += async (_, _) => await RecordShortcut(action, label);

        var manual = new Button
        {
            Content = new FontIcon { Glyph = "\uE70D", FontSize = 11 },
            Padding = new Thickness(9, 5, 9, 5),
            VerticalAlignment = VerticalAlignment.Stretch,
            Flyout = BuildManualShortcutFlyout(action)
        };
        AutomationProperties.SetName(manual, $"Select shortcut manually for {label}");
        ToolTipService.SetToolTip(manual, "Select shortcut manually");
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, Children = { record, manual } };
        var controls = new StackPanel { Spacing = 4, Children = { row } };
        if (AssignedShortcut(action) is { } current)
        {
            AutomationProperties.SetHelpText(record, $"Current shortcut: {current}");
            controls.Children.Add(new TextBlock { Text = current.ToString() });
        }
        return controls;
    }

    private async Task RecordShortcut(Guid action, string label)
    {
        if (closing || dialogOpen || manualShortcutOpen) return;
        var display = new TextBlock { Text = "Press your shortcut", FontSize = 20, TextWrapping = TextWrapping.Wrap };
        AutomationProperties.SetLiveSetting(display, AutomationLiveSetting.Polite);
        var guidance = new TextBlock { Text = ShortcutGuidance, TextWrapping = TextWrapping.Wrap };
        var again = new Button { Content = "Record again", IsEnabled = false };
        var content = new StackPanel { Spacing = 10, Children = { display, guidance, again } };
        var dialog = MakeDialog($"Shortcut for {label}", content, "Save");
        dialog.IsPrimaryButtonEnabled = false;
        Hotkey? recorded = null;

        void Capture(Hotkey shortcut)
        {
            if (recorded is not null) return;
            if (!shortcut.IsValid)
            {
                guidance.Text = "That combination can’t be used here. " + ShortcutGuidance;
                return;
            }
            recorded = shortcut;
            display.Text = shortcut.ToString();
            FrameworkElementAutomationPeer.FromElement(display)?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
            guidance.Text = "Save this shortcut or record another.";
            dialog.IsPrimaryButtonEnabled = true;
            again.IsEnabled = true;
        }

        void KeyDown(object sender, KeyRoutedEventArgs args)
        {
            var key = args.OriginalKey;
            if (recorded is not null || key is VirtualKey.Escape or VirtualKey.Tab or VirtualKey.Enter or VirtualKey.Space ||
                key is >= VirtualKey.LeftShift and <= VirtualKey.RightMenu ||
                key is VirtualKey.Control or VirtualKey.Shift or VirtualKey.Menu or VirtualKey.LeftWindows or VirtualKey.RightWindows)
                return;
            args.Handled = true;
            bool IsDown(VirtualKey modifier) =>
                (InputKeyboardSource.GetKeyStateForCurrentThread(modifier) & CoreVirtualKeyStates.Down) != 0;
            if (IsDown(VirtualKey.LeftWindows) || IsDown(VirtualKey.RightWindows)) return;
            var modifiers = (IsDown(VirtualKey.Control) ? HotkeyModifiers.Control : 0) |
                (IsDown(VirtualKey.Menu) || args.KeyStatus.IsMenuKeyDown ? HotkeyModifiers.Alt : 0) |
                (IsDown(VirtualKey.Shift) ? HotkeyModifiers.Shift : 0);
            Capture(new Hotkey(modifiers, (uint)key));
        }

        again.Click += (_, _) =>
        {
            recorded = null;
            display.Text = "Press your shortcut";
            guidance.Text = ShortcutGuidance;
            dialog.IsPrimaryButtonEnabled = false;
            again.IsEnabled = false;
        };
        dialog.PrimaryButtonClick += (_, args) =>
        {
            if (recorded is not { } shortcut || !TryBindShortcut(action, shortcut, guidance)) args.Cancel = true;
        };

        var keyHandler = new KeyEventHandler(KeyDown);
        content.AddHandler(UIElement.KeyDownEvent, keyHandler, handledEventsToo: true);
        dialog.AddHandler(UIElement.KeyDownEvent, keyHandler, handledEventsToo: true);
        recordRegisteredShortcut = Capture;
        try
        {
            if (await ShowDialog(dialog) == ContentDialogResult.Primary) SaveShortcut(action, recorded);
        }
        finally
        {
            recordRegisteredShortcut = null;
            content.RemoveHandler(UIElement.KeyDownEvent, keyHandler);
            dialog.RemoveHandler(UIElement.KeyDownEvent, keyHandler);
        }
    }

    private Flyout BuildManualShortcutFlyout(Guid action)
    {
        var key = new ComboBox { Header = "Key", HorizontalAlignment = HorizontalAlignment.Stretch };
        foreach (var choice in ManualShortcutKeys)
            key.Items.Add(choice == 0 ? "Unassigned" : choice >= 0x70 ? $"F{choice - 0x6F}" : ((char)choice).ToString());
        var ctrl = new CheckBox { Content = "Ctrl", MinWidth = 0 };
        var alt = new CheckBox { Content = "Alt", MinWidth = 0 };
        var shift = new CheckBox { Content = "Shift", MinWidth = 0 };
        var modifiers = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10, Children = { ctrl, alt, shift } };
        var guidance = new TextBlock { TextWrapping = TextWrapping.Wrap };
        var save = new Button { Content = "Save", Style = ApplyButton.Style };
        var flyout = new Flyout
        {
            Placement = FlyoutPlacementMode.BottomEdgeAlignedLeft,
            Content = new StackPanel { Spacing = 8, Width = 240, Children = { key, modifiers, guidance, save } }
        };
        flyout.Opening += (_, _) =>
        {
            manualShortcutOpen = true;
            var previous = AssignedShortcut(action);
            key.SelectedIndex = Math.Max(0, Array.IndexOf(ManualShortcutKeys, previous?.Key ?? 0));
            ctrl.IsChecked = previous?.Modifiers.HasFlag(HotkeyModifiers.Control) ?? true;
            alt.IsChecked = previous?.Modifiers.HasFlag(HotkeyModifiers.Alt) ?? true;
            shift.IsChecked = previous?.Modifiers.HasFlag(HotkeyModifiers.Shift) ?? false;
            guidance.Text = ShortcutGuidance;
        };
        flyout.Closed += (_, _) => manualShortcutOpen = false;
        save.Click += (_, _) =>
        {
            if (key.SelectedIndex < 0) return;
            var chosen = ManualShortcutKeys[key.SelectedIndex];
            var shortcut = chosen == 0 ? null : new Hotkey(
                (ctrl.IsChecked == true ? HotkeyModifiers.Control : 0) |
                (alt.IsChecked == true ? HotkeyModifiers.Alt : 0) |
                (shift.IsChecked == true ? HotkeyModifiers.Shift : 0), chosen);
            if (!TryBindShortcut(action, shortcut, guidance)) return;
            flyout.Hide();
            SaveShortcut(action, shortcut);
        };
        return flyout;
    }

    private bool TryBindShortcut(Guid action, Hotkey? shortcut, TextBlock guidance)
    {
        if (shortcut is { IsValid: false })
        {
            guidance.Text = ShortcutGuidance;
            return false;
        }
        if (shell.Bind(action, shortcut)) return true;
        guidance.Text = "That shortcut is in use. The previous assignment is still in place.";
        return false;
    }

    private void SaveShortcut(Guid action, Hotkey? shortcut)
    {
        if (action == NextPresetAction) preferences.NextShortcut = shortcut;
        else if (action == DefaultPresetAction) preferences.DefaultShortcut = shortcut;
        else if (preferences.Presets.FirstOrDefault(preset => preset.Id == action) is { } preset)
            ReplacePreset(preset with { Shortcut = shortcut });
        SaveAndRefresh();
    }
}
