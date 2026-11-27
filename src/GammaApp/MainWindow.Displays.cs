using GammaApp.Core;
using Microsoft.UI;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Windows.Foundation;
using Windows.Graphics;
using Windows.UI;

namespace GammaApp;

public sealed partial class MainWindow
{
    private readonly List<(Adjustment Kind, Slider Slider, NumberBox Value)> adjustmentControls = [];
    private bool identifyActive;
    private ColorChannel Channel => (ColorChannel)Math.Clamp(ChannelPicker.SelectedIndex, 0, 3);

    private void BuildEditor()
    {
        ChannelPicker.SelectedIndex = 0;
        AddAdjustment(Adjustment.Brightness, -125, 125, 1, 0);
        AddAdjustment(Adjustment.Contrast, -82, 82, 1, 0);
        AddAdjustment(Adjustment.Gamma, 0.5, 6, 0.05, 1);
        FillSwatches(GraySwatches, Enumerable.Range(0, 12).Select(index =>
        {
            var value = (byte)Math.Round(index * 255.0 / 11);
            return Color.FromArgb(255, value, value, value);
        }));
        FillSwatches(ColorSwatches, [Colors.DarkRed, Colors.Red, Colors.Orange, Colors.Yellow, Colors.LimeGreen,
            Colors.Teal, Colors.Cyan, Colors.RoyalBlue, Colors.Blue, Colors.DarkViolet, Colors.Magenta, Colors.LightPink]);
        RefreshEditor();
    }

    private void AddAdjustment(Adjustment kind, double min, double max, double step, double neutral)
    {
        var title = kind.ToString();
        var row = new Grid { ColumnSpacing = 10 };
        row.ColumnDefinitions.Add(new ColumnDefinition());
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var slider = new Slider
        {
            Header = title, Minimum = min, Maximum = max, StepFrequency = step,
            SmallChange = step, LargeChange = step * 5, Value = neutral,
            IsThumbToolTipEnabled = false
        };
        var number = new NumberBox
        {
            Width = 80, Minimum = min, Maximum = max, SmallChange = step, LargeChange = step * 5,
            PlaceholderText = "Mixed", Value = neutral, VerticalAlignment = VerticalAlignment.Bottom,
            ValidationMode = NumberBoxValidationMode.InvalidInputOverwritten
        };
        AutomationProperties.SetName(slider, title);
        AutomationProperties.SetName(number, title + " value");
        Grid.SetColumn(number, 1);
        row.Children.Add(slider);
        row.Children.Add(number);
        Adjustments.Children.Add(row);
        adjustmentControls.Add((kind, slider, number));
        slider.ValueChanged += (_, args) => ChangeAdjustment(kind, args.NewValue);
        number.ValueChanged += (_, args) => ChangeAdjustment(kind, args.NewValue);
    }

    private void ChangeAdjustment(Adjustment kind, double value)
    {
        if (syncingEditor || !double.IsFinite(value)) return;
        value = Math.Round(value, kind == Adjustment.Gamma ? 2 : 0);
        UpdateDraft(draft.With(Channel, kind, value));
    }

    private void UpdateDraft(ColorSettings color)
    {
        if (draft == color || !ready || busy || closing || recoveryUnavailable || selected is not { CanAdjust: true }) return;
        draft = color;
        SyncControls();
        DrawChart();
        draftPending = true;
        if (!previewTimer.IsRunning) previewTimer.Start();
        RefreshEditor();
    }

    private bool syncingEditor;

    private void SyncControls()
    {
        syncingEditor = true;
        foreach (var (kind, slider, value) in adjustmentControls)
        {
            var current = draft.Get(Channel, kind);
            slider.Value = current ?? draft.Get(ColorChannel.Red, kind)!.Value;
            value.Value = current ?? double.NaN;
            AutomationProperties.SetHelpText(slider, current is null ? "Channels have different values. Changes apply to all channels." : "");
        }
        syncingEditor = false;
    }

    private void LoadDraft()
    {
        ShowDraft(selected is not null && confirmed.TryGetValue(selected.Id, out var saved) ? saved : ColorSettings.Neutral);
    }

    private void ShowDraft(ColorSettings color)
    {
        draft = color;
        SyncControls();
        DrawChart();
    }

    private void RefreshEditor()
    {
        var available = selected is { CanAdjust: true } && !recoveryUnavailable;
        var editable = available && ready && !busy && !closing;
        MonitorCard.Visibility = displays.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        NoDisplays.Visibility = displays.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        Editor.Visibility = selected is null ? Visibility.Collapsed : Visibility.Visible;
        IdentifyButton.IsEnabled = displays.Any(display => display.Width > 0 && display.Height > 0);
        DisplayTitle.Text = selected?.Name ?? "Display color";
        UpdateDisplayStatus();
        ChannelPicker.IsEnabled = editable;
        ApplyButton.IsEnabled = editable;
        ResetDraft.IsEnabled = editable;
        RestoreButton.IsEnabled = editable && selected is not null && confirmed.ContainsKey(selected.Id);
        foreach (var (_, slider, value) in adjustmentControls)
        {
            slider.IsEnabled = editable;
            value.IsEnabled = editable;
        }
        SavePresetButton.IsEnabled = NewPresetButton.IsEnabled = ready && !busy && !closing && !recoveryUnavailable &&
            displays.Any(display => display.CanAdjust);
        RevertButton.IsEnabled = editable && HasDraft;
    }

    private void UpdateDisplayStatus()
    {
        var seconds = Math.Max(0, previewDeadline - Environment.TickCount64 + 999) / 1000;
        var status = recoveryUnavailable ? "Display recovery is paused." : selected?.Unavailable ??
            (draftPending || liveUpdate is { IsCompleted: false } ? "Updating display…" :
                liveColor is not null ? $"Live preview · Reverts in {seconds}s" :
                selected is not null && confirmed.ContainsKey(selected.Id) ? "SDR · Color applied" : "SDR · Adjustments preview live");
        if (DisplayStatus.Text != status) DisplayStatus.Text = status;
    }

    private void DrawDisplayMap()
    {
        MonitorMap.Children.Clear();
        if (displays.Count == 0 || MonitorMap.ActualWidth <= 0) return;
        var width = MonitorMap.ActualWidth;
        var height = MonitorMap.Height;
        var minX = displays.Min(display => display.X);
        var minY = displays.Min(display => display.Y);
        var maxX = displays.Max(display => display.X + Math.Max(640, display.Width));
        var maxY = displays.Max(display => display.Y + Math.Max(480, display.Height));
        var scale = Math.Min((width - 16) / (maxX - minX), (height - 10) / (maxY - minY));
        if (scale <= 0) return;
        var startX = (width - (maxX - minX) * scale) / 2;
        var startY = (height - (maxY - minY) * scale) / 2;
        var overlaps = new Dictionary<(int X, int Y), int>();
        for (var index = 0; index < displays.Count; index++)
        {
            var display = displays[index];
            var number = index + 1;
            var position = (display.X, display.Y);
            var offset = overlaps.GetValueOrDefault(position);
            overlaps[position] = offset + 1;
            var buttonWidth = Math.Min(width, Math.Max(42, Math.Max(640, display.Width) * scale - 4 - 16 * offset));
            var buttonHeight = Math.Max(34, Math.Max(480, display.Height) * scale - 4 - 10 * offset);
            var current = SameId(selected?.Id, display.Id);
            var name = new TextBlock { Text = display.Name, TextTrimming = TextTrimming.CharacterEllipsis, FontSize = 12, MaxWidth = Math.Max(1, buttonWidth - 14), HorizontalAlignment = HorizontalAlignment.Center };
            var content = new StackPanel
            {
                HorizontalAlignment = HorizontalAlignment.Center,
                Children =
                {
                    new TextBlock { Text = number.ToString(), FontSize = buttonHeight < 60 ? 16 : 26, HorizontalAlignment = HorizontalAlignment.Center },
                    name
                }
            };
            name.Visibility = buttonWidth >= 88 && buttonHeight >= 58 ? Visibility.Visible : Visibility.Collapsed;
            var button = new Button
            {
                Width = buttonWidth, Height = buttonHeight, Padding = new Thickness(0),
                CornerRadius = new CornerRadius(8), Content = content,
                HorizontalContentAlignment = HorizontalAlignment.Center
            };
            if (current) button.Style = (Style)Root.Resources["SelectedMonitorButtonStyle"];
            button.Tag = display;
            button.Click += SelectDisplay_Click;
            AutomationProperties.SetName(button, $"Display {number}, {display.Label}{(current ? ", selected" : "")}");
            ToolTipService.SetToolTip(button, $"{display.Label} · {display.Unavailable ?? "SDR"}");
            Canvas.SetLeft(button, Math.Clamp(startX + (display.X - minX) * scale + offset * 16, 0, width - buttonWidth));
            Canvas.SetTop(button, Math.Clamp(startY + (display.Y - minY) * scale + offset * 10, 0, height - buttonHeight));
            MonitorMap.Children.Add(button);
        }
    }

    private async void SelectDisplay_Click(object sender, RoutedEventArgs args)
    {
        if (busy || EqualSelection(sender) || sender is not Button { Tag: DisplayInfo next }) return;
        if (HasDraft) await RunDisplayOperation(RevertPreview);
        if (closing || busy) return;
        selected = next;
        LoadDraft();
        RefreshEditor();
        DrawDisplayMap();
        if (MonitorMap.Children.OfType<Button>().FirstOrDefault(button => ReferenceEquals(button.Tag, next)) is { } focus)
            focus.Focus(FocusState.Programmatic);
    }

    private bool EqualSelection(object sender) => sender is Button { Tag: DisplayInfo display } && SameId(selected?.Id, display.Id);
    private void MonitorMap_SizeChanged(object sender, SizeChangedEventArgs args) => DrawDisplayMap();
    private void Chart_SizeChanged(object sender, SizeChangedEventArgs args) => DrawChart();
    private void Channel_Changed(object sender, SelectionChangedEventArgs args) { SyncControls(); DrawChart(); }
    private void Defaults_Click(object sender, RoutedEventArgs args)
    {
        UpdateDraft(ChannelSettingsForReset());
    }

    private ColorSettings ChannelSettingsForReset()
    {
        if (Channel == ColorChannel.All) return ColorSettings.Neutral;
        var color = draft;
        foreach (var adjustment in Enum.GetValues<Adjustment>())
            color = color.With(Channel, adjustment, ColorSettings.Neutral.Get(Channel, adjustment)!.Value);
        return color;
    }

    private void DrawChart()
    {
        var width = Chart.ActualWidth;
        var height = Chart.ActualHeight;
        if (width <= 0 || height <= 0) return;
        Chart.Children.Clear();
        var gridBrush = MonitorCard.BorderBrush;
        var neutralBrush = (Brush)Chart.Tag;
        for (var i = 0; i <= 4; i++)
        {
            var x = width * i / 4;
            var y = height * i / 4;
            AddLine(x, 0, x, height, gridBrush);
            AddLine(0, y, width, y, gridBrush);
        }
        AddLine(0, height, width, 0, neutralBrush, true);
        if (Channel == ColorChannel.All && draft.Red == draft.Green && draft.Red == draft.Blue)
            Plot(draft.Red, TitleGlyph.Foreground);
        else
        {
            if (Channel is ColorChannel.All or ColorChannel.Red) Plot(draft.Red, new SolidColorBrush(Color.FromArgb(255, 246, 90, 104)));
            if (Channel is ColorChannel.All or ColorChannel.Green) Plot(draft.Green, new SolidColorBrush(Color.FromArgb(255, 38, 169, 112)));
            if (Channel is ColorChannel.All or ColorChannel.Blue) Plot(draft.Blue, new SolidColorBrush(Color.FromArgb(255, 75, 136, 248)));
        }
        AutomationProperties.SetHelpText(Chart, Describe(draft));

        void AddLine(double x1, double y1, double x2, double y2, Brush stroke, bool dashed = false)
        {
            var line = new Line { X1 = x1, X2 = x2, Y1 = y1, Y2 = y2, Stroke = stroke, StrokeThickness = 1 };
            if (dashed) line.StrokeDashArray = [4, 3];
            Chart.Children.Add(line);
        }

        void Plot(ChannelSettings settings, Brush stroke)
        {
            var line = new Polyline { Stroke = stroke, StrokeThickness = 2.2 };
            for (var i = 0; i <= 100; i++)
                line.Points.Add(new Point(width * i / 100, height * (1 - ColorCurve.Transform(i / 100.0, settings))));
            Chart.Children.Add(line);
        }
    }

    private static string Describe(ColorSettings color) => $"Red {DescribeChannel(color.Red)}. Green {DescribeChannel(color.Green)}. Blue {DescribeChannel(color.Blue)}.";
    private static string DescribeChannel(ChannelSettings channel) =>
        $"brightness {channel.Brightness}, contrast {channel.Contrast}, gamma {channel.Gamma:0.##}";

    private static void FillSwatches(Grid grid, IEnumerable<Color> colors)
    {
        foreach (var color in colors)
        {
            var sample = new Border { Background = new SolidColorBrush(color) };
            Grid.SetColumn(sample, grid.ColumnDefinitions.Count);
            grid.ColumnDefinitions.Add(new ColumnDefinition());
            grid.Children.Add(sample);
        }
    }

    private async void Identify_Click(object sender, RoutedEventArgs args)
    {
        if (identifyActive) return;
        identifyActive = true;
        var overlays = new List<Window>();
        try
        {
            for (var i = 0; i < displays.Count; i++)
            {
                var display = displays[i];
                if (display.Width <= 0 || display.Height <= 0) continue;
                if (displays.Take(i).Any(other => other.Source == display.Source)) continue;
                var numbers = string.Join(" / ", displays.Select((item, index) => (item, index))
                    .Where(pair => pair.item.Source == display.Source).Select(pair => pair.index + 1));
                var overlay = new Window { Title = $"Display {numbers}" };
                overlays.Add(overlay);
                overlay.Content = new Grid
                {
                    Background = new SolidColorBrush(Color.FromArgb(255, 24, 32, 57)),
                    Children =
                    {
                        new TextBlock { Text = numbers, FontSize = 58, Foreground = new SolidColorBrush(Colors.White),
                            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center }
                    }
                };
                overlay.AppWindow.IsShownInSwitchers = false;
                if (overlay.AppWindow.Presenter is OverlappedPresenter presenter)
                {
                    presenter.SetBorderAndTitleBar(false, false);
                    presenter.IsAlwaysOnTop = true;
                    presenter.IsResizable = false;
                }
                overlay.AppWindow.MoveAndResize(new RectInt32(display.X + 36, display.Y + 36, 210, 130));
                overlay.AppWindow.Show(false);
            }
            await Task.Delay(TimeSpan.FromSeconds(3));
        }
        finally
        {
            foreach (var overlay in overlays) overlay.Close();
            identifyActive = false;
        }
    }

    private bool CanShowLivePreview => !closing && AppWindow.IsVisible && DisplaysPage.Visibility == Visibility.Visible &&
        AppWindow.Presenter is not OverlappedPresenter { State: OverlappedPresenterState.Minimized };

    private void CancelHiddenPreview()
    {
        if (HasDraft) _ = RunDisplayOperation(RevertPreview);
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
                    ShowDraft(accepted);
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
            Report("A local display recovery file could not be updated. " + error.Message, InfoBarSeverity.Error);
        }
    }

    private async void Apply_Click(object sender, RoutedEventArgs args)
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

    private async void PreviewTimer_Tick(DispatcherQueueTimer sender, object args)
    {
        if (busy || closing || liveUpdate is not null) return;
        if (!CanShowLivePreview || (!draftPending && liveColor is not null && Environment.TickCount64 >= previewDeadline))
            await RunDisplayOperation(RevertPreview);
        else if (draftPending)
        {
            liveUpdate = WriteLiveDraft();
            try { await liveUpdate; }
            finally
            {
                liveUpdate = null;
                if (!closing) RefreshEditor();
            }
        }
        else
            UpdateDisplayStatus();
    }

    private async void Revert_Click(object sender, RoutedEventArgs args) => await RunDisplayOperation(RevertPreview);
    private async void Revert_Accelerator(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        if (!HasDraft) return;
        args.Handled = true;
        await RunDisplayOperation(RevertPreview);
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
            }
        }
    }

    private void FinishPreview()
    {
        draftPending = false;
        liveColor = null;
        previewTimer.Stop();
    }

    private async void Restore_Click(object sender, RoutedEventArgs args) => await RestoreDisplay(selected?.Id);
    private Task RestoreDisplay(string? id) => RunDisplayOperation(async () =>
    {
        FinishPreview();
        var results = await OnDisplayThread(() => controller.Restore(id));
        activePreset = id is null ? DefaultPresetAction : null;
        await RefreshDisplays();
        LoadDraft();
        DrawPresets();
        ShowResults(results, "Original color restored.");
    });
}
