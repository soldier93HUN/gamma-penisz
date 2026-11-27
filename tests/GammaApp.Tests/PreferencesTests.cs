using GammaApp.Core;

namespace GammaApp.Tests;

public sealed class PreferencesTests
{
    [Fact]
    public void NextPresetUsesSavedOrderAndWraps()
    {
        var first = PresetFor("Day");
        var second = PresetFor("Night");
        var preferences = new Preferences { Presets = [first, second] };
        Assert.Equal(first, preferences.NextPreset(null));
        Assert.Equal(second, preferences.NextPreset(first.Id));
        Assert.Equal(first, preferences.NextPreset(second.Id));
        Assert.Null(new Preferences().NextPreset(null));
    }

    [Fact]
    public void AtomicReplacementPersistsSettingsAndRejectsUnsupportedVersions()
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(directory.FullName, "preferences.json");
            var file = new JsonFile<Preferences>(path, state => state.Version == 1);
            Assert.Null(file.Read());
            file.Write(new Preferences());
            var preset = PresetFor("Day");
            file.Write(new Preferences { KeepInTray = true, Presets = [preset], SignInPreset = preset.Id });
            var saved = Assert.IsType<Preferences>(file.Read());
            Assert.Equal(preset.Id, saved.SignInPreset);
            Assert.True(saved.KeepInTray);
            Assert.Equal(preset.Entries, Assert.Single(saved.Presets).Entries);
            Assert.False(File.Exists(path + ".tmp"));

            File.WriteAllText(path, """{"Version":42}""");
            Assert.Throws<InvalidDataException>(() => file.Read());
        }
        finally { directory.Delete(recursive: true); }
    }

    [Theory]
    [InlineData(3, 0x41, true)]
    [InlineData(4, 0x41, false)]
    [InlineData(1, 0x7B, false)]
    [InlineData(9, 0x41, false)]
    public void HotkeyValidationRejectsUnsupportedCombinations(uint modifiers, uint key, bool valid) =>
        Assert.Equal(valid, new Hotkey((HotkeyModifiers)modifiers, key).IsValid);

    [Fact]
    public void ShortcutConflictKeepsTheOldRegistration()
    {
        var action = Guid.NewGuid();
        var key = new Hotkey(HotkeyModifiers.Control, 0x41);
        var reserved = key with { Key = 0x42 };
        var registered = new Dictionary<int, Hotkey>();
        using var bindings = new ShortcutBindings((id, candidate) => candidate != reserved && registered.TryAdd(id, candidate),
            id => registered.Remove(id));
        Assert.True(bindings.Bind(action, key));
        var registration = Assert.Single(registered);
        Assert.False(bindings.Bind(action, reserved));
        Assert.False(bindings.Bind(Guid.NewGuid(), key));
        Assert.Equal(registration, Assert.Single(registered));
        Assert.Equal(action, bindings.FindAction(registration.Key));
        Assert.True(bindings.Bind(action, null));
        Assert.Null(bindings.FindAction(registration.Key));
        Assert.Empty(registered);
    }

    private static Preset PresetFor(string name) =>
        new(Guid.NewGuid(), name, [new("path", "Monitor", ColorSettings.Neutral)]);

    [Fact]
    public void DefaultShortcutIsOptionalAndPersistsSeparatelyFromCustomPresets()
    {
        var state = System.Text.Json.JsonSerializer.Deserialize<Preferences>("""{"Version":1,"Presets":[]}""");
        Assert.NotNull(state);
        Assert.Null(state.DefaultShortcut);
        state.DefaultShortcut = new Hotkey(HotkeyModifiers.Control | HotkeyModifiers.Alt, 0x30);
        var saved = System.Text.Json.JsonSerializer.Deserialize<Preferences>(
            System.Text.Json.JsonSerializer.Serialize(state));
        Assert.NotNull(saved);
        Assert.Equal(state.DefaultShortcut, saved.DefaultShortcut);
        Assert.Null(saved.NextShortcut);
        Assert.Empty(saved.Presets);
    }
}
