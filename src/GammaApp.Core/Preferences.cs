using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

namespace GammaApp.Core;

[Flags]
public enum HotkeyModifiers : uint { Alt = 1, Control = 2, Shift = 4 }

public sealed record Hotkey(HotkeyModifiers Modifiers, uint Key)
{
    [JsonIgnore] public bool IsValid => (Modifiers & (HotkeyModifiers.Alt | HotkeyModifiers.Control)) != 0 &&
        ((uint)Modifiers & ~7u) == 0 && Key is (>= 0x30 and <= 0x39) or (>= 0x41 and <= 0x5A) or (>= 0x70 and <= 0x7A);

    public override string ToString()
    {
        var keys = new List<string>();
        if (Modifiers.HasFlag(HotkeyModifiers.Control)) keys.Add("Ctrl");
        if (Modifiers.HasFlag(HotkeyModifiers.Alt)) keys.Add("Alt");
        if (Modifiers.HasFlag(HotkeyModifiers.Shift)) keys.Add("Shift");
        keys.Add(Key >= 0x70 ? $"F{Key - 0x6F}" : ((char)Key).ToString());
        return string.Join(" + ", keys);
    }
}

public sealed record PresetEntry(string MonitorId, string MonitorName, ColorSettings Color);
public sealed record Preset(Guid Id, string Name, List<PresetEntry> Entries, Hotkey? Shortcut = null);

public sealed class Preferences
{
    public int Version { get; init; } = 1;
    public bool KeepInTray { get; set; }
    public bool StartInTray { get; set; } = true;
    public Guid? SignInPreset { get; set; }
    public Hotkey? NextShortcut { get; set; }
    public Hotkey? DefaultShortcut { get; set; }
    public List<Preset> Presets { get; init; } = [];

    [JsonIgnore]
    public bool IsValid => Version == 1 && Presets is not null &&
        NextShortcut is not { IsValid: false } && DefaultShortcut is not { IsValid: false } &&
        Presets.All(preset => preset is not null && preset.Id != Guid.Empty &&
            !string.IsNullOrWhiteSpace(preset.Name) && preset.Shortcut is not { IsValid: false } &&
            preset.Entries is { Count: > 0 } && preset.Entries.All(entry => entry is not null &&
                !string.IsNullOrWhiteSpace(entry.MonitorId) && !string.IsNullOrWhiteSpace(entry.MonitorName) && entry.Color?.IsValid == true) &&
            preset.Entries.Select(entry => entry.MonitorId).Distinct(StringComparer.OrdinalIgnoreCase).Count() == preset.Entries.Count) &&
        Presets.Select(preset => preset.Id).Distinct().Count() == Presets.Count &&
        Presets.Select(preset => preset.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count() == statePresetsCount;

    private int statePresetsCount => Presets.Count;

    public Preset? NextPreset(Guid? active)
    {
        if (Presets.Count == 0) return null;
        var index = Presets.FindIndex(preset => preset.Id == active);
        return Presets[(index + 1) % Presets.Count];
    }
}

[JsonSourceGenerationOptions(WriteIndented = true)]
[JsonSerializable(typeof(Preferences))]
[JsonSerializable(typeof(RecoveryData))]
public sealed partial class GammaJsonContext : JsonSerializerContext;

public sealed class JsonFile<T>(string path, Func<T, bool> validate) where T : class
{
    private static JsonTypeInfo<T> TypeInfo =>
        (JsonTypeInfo<T>)(GammaJsonContext.Default.GetTypeInfo(typeof(T))
            ?? throw new NotSupportedException($"No AOT JSON metadata registered for {typeof(T).Name}."));

    public T? Read()
    {
        if (!File.Exists(path)) return null;
        using var stream = File.OpenRead(path);
        var value = JsonSerializer.Deserialize(stream, TypeInfo);
        return value is not null && validate(value) ? value : throw new InvalidDataException("Unsupported or invalid saved data.");
    }

    public void Write(T value)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temporary = path + ".tmp";
        try
        {
            using (var stream = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(stream, value, TypeInfo);
                stream.Flush(flushToDisk: true);
            }
            if (File.Exists(path))
                File.Replace(temporary, path, null);
            else
                File.Move(temporary, path);
        }
        finally
        {
            if (File.Exists(temporary)) File.Delete(temporary);
        }
    }
}
