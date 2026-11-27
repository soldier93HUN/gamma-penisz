using GammaApp.Core;
using System.Text.Json.Serialization;

namespace GammaApp;

internal sealed record UiDisplayDto(
    int Index,
    string Id,
    string Name,
    string Source,
    string Label,
    int X,
    int Y,
    int Width,
    int Height,
    bool CanAdjust,
    bool CanAdjustVibrance,
    string? Unavailable,
    bool IsConfirmed,
    int ActiveVibrance);

internal sealed record UiHotkeyDto(uint Modifiers, uint Key, string Text);

internal sealed record UiPresetEntryDto(
    string MonitorId,
    string MonitorName,
    bool Connected,
    ColorSettings Color);

internal sealed record UiPresetDto(
    string Id,
    string Name,
    bool IsDefault,
    bool IsActive,
    UiHotkeyDto? Shortcut,
    List<UiPresetEntryDto> Entries);

internal sealed record UiSettingsDto(
    bool KeepInTray,
    bool StartWithWindows,
    bool CanToggleStartup,
    string StartupStatus,
    bool StartInTray,
    string? SignInPresetId);

internal sealed record UiBannerDto(
    long Id,
    string Text,
    string Severity);

internal sealed record UiAppStateMessage(
    string Type,
    string Page,
    bool Ready,
    bool Busy,
    bool RecoveryUnavailable,
    bool IsMaximized,
    List<UiDisplayDto> Displays,
    string? SelectedId,
    string Channel,
    ColorSettings Draft,
    int EffectiveVibrance,
    bool HasDraft,
    bool IsLivePreview,
    int PreviewSeconds,
    double PreviewProgress,
    string DisplayStatus,
    string? ActivePresetId,
    UiHotkeyDto? NextShortcut,
    List<UiPresetDto> Presets,
    UiSettingsDto Settings,
    UiBannerDto? Banner);

internal sealed record UiPreviewTickMessage(
    string Type,
    bool HasDraft,
    bool IsLivePreview,
    int PreviewSeconds,
    double PreviewProgress,
    string DisplayStatus);

internal sealed record UiPresetCandidateDto(
    string MonitorId,
    string MonitorName,
    string Label,
    bool Connected,
    bool Included,
    ColorSettings SavedColor,
    ColorSettings? CurrentColor,
    string SavedDescription,
    string? CurrentDescription);

internal sealed record UiPresetModalMessage(
    string Type,
    string? PresetId,
    string Name,
    List<UiPresetCandidateDto> Candidates);

internal sealed record UiReassignModalMessage(
    string Type,
    string PresetId,
    string PresetName,
    List<UiReassignEndpointDto> Disconnected,
    List<UiReassignEndpointDto> Available);

internal sealed record UiReassignEndpointDto(string Id, string Name, string Label);

internal sealed record UiShortcutResultMessage(
    string Type,
    string TargetId,
    bool Success,
    string Message,
    UiHotkeyDto? Captured);

internal sealed record UiWindowStateMessage(
    string Type,
    bool IsMaximized);

internal sealed class UiPresetMonitorSelection
{
    public string MonitorId { get; set; } = "";
    public bool UseCurrentColor { get; set; }
}

internal sealed class UiCommand
{
    public string Action { get; set; } = "";
    public string? WindowCommand { get; set; }
    public string? Page { get; set; }
    public string? MonitorId { get; set; }
    public string? Channel { get; set; }
    public string? Kind { get; set; }
    public double? Value { get; set; }
    public int? IntValue { get; set; }
    public bool? BoolValue { get; set; }
    public string? PresetId { get; set; }
    public string? Name { get; set; }
    public int? Offset { get; set; }
    public string? FromMonitorId { get; set; }
    public string? ToMonitorId { get; set; }
    public string? TargetId { get; set; }
    public uint? Modifiers { get; set; }
    public uint? Key { get; set; }
    public List<UiPresetMonitorSelection>? Monitors { get; set; }
}

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    PropertyNameCaseInsensitive = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(UiAppStateMessage))]
[JsonSerializable(typeof(UiPreviewTickMessage))]
[JsonSerializable(typeof(UiPresetModalMessage))]
[JsonSerializable(typeof(UiReassignModalMessage))]
[JsonSerializable(typeof(UiShortcutResultMessage))]
[JsonSerializable(typeof(UiWindowStateMessage))]
[JsonSerializable(typeof(UiCommand))]
internal sealed partial class UiJsonContext : JsonSerializerContext;
