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

    [Fact]
    public void LegacyPresetsWithoutVibranceAndPresetsWithVibranceRoundTrip()
    {
        const string legacyJson = """
        {
          "Version": 1,
          "Presets": [
            {
              "Id": "11111111-1111-1111-1111-111111111111",
              "Name": "Legacy",
              "Entries": [
                {
                  "MonitorId": "path",
                  "MonitorName": "Monitor",
                  "Color": {
                    "Red": { "Brightness": 5, "Contrast": 0, "Gamma": 1.2 },
                    "Green": { "Brightness": 5, "Contrast": 0, "Gamma": 1.2 },
                    "Blue": { "Brightness": 5, "Contrast": 0, "Gamma": 1.2 }
                  }
                }
              ]
            }
          ]
        }
        """;

        var loaded = System.Text.Json.JsonSerializer.Deserialize<Preferences>(legacyJson);
        Assert.NotNull(loaded);
        var entry = Assert.Single(Assert.Single(loaded.Presets).Entries);
        Assert.True(entry.Color.IsValid);
        Assert.Null(entry.Color.Vibrance);

        var withVibrance = new Preset(Guid.NewGuid(), "Vivid",
            [new("path", "Monitor", ColorSettings.Neutral.WithVibrance(85))]);
        loaded.Presets.Add(withVibrance);
        var roundTripped = System.Text.Json.JsonSerializer.Deserialize<Preferences>(
            System.Text.Json.JsonSerializer.Serialize(loaded));
        Assert.NotNull(roundTripped);
        Assert.Equal(85, roundTripped.Presets[1].Entries[0].Color.Vibrance);

        var legacyRecovery = System.Text.Json.JsonSerializer.Deserialize<RecoveryData>("""{"Version":1,"Ramps":[]}""");
        Assert.NotNull(legacyRecovery);
        Assert.True(legacyRecovery.IsValid);
        Assert.Null(legacyRecovery.Vibrances);

        var vibranceRecovery = new RecoveryData(1, [], [new("path", 140, 170, null)]);
        var roundTrippedRecovery = System.Text.Json.JsonSerializer.Deserialize(
            System.Text.Json.JsonSerializer.Serialize(vibranceRecovery, GammaJsonContext.Default.RecoveryData),
            GammaJsonContext.Default.RecoveryData);
        Assert.NotNull(roundTrippedRecovery);
        Assert.True(roundTrippedRecovery.IsValid);
        Assert.Equal(140, Assert.Single(roundTrippedRecovery.Vibrances!).Original);
    }

    [Fact]
    public void PreferencesValidationEnforcesUniqueNamesMonitorsAndValidShortcuts()
    {
        var validPreset = new Preset(Guid.NewGuid(), "Studio", [
            new("mon-1", "Primary", ColorSettings.Neutral.WithVibrance(60)),
            new("mon-2", "Secondary", ColorSettings.Neutral.With(ColorChannel.Red, Adjustment.Gamma, 1.1))
        ], new Hotkey(HotkeyModifiers.Control | HotkeyModifiers.Alt, 0x31));

        var valid = new Preferences { Presets = [validPreset] };
        Assert.True(valid.IsValid);

        var duplicateName = new Preferences
        {
            Presets = [validPreset, validPreset with { Id = Guid.NewGuid(), Name = "studio" }]
        };
        Assert.False(duplicateName.IsValid);

        var duplicateMonitor = new Preferences
        {
            Presets = [validPreset with
            {
                Entries = [
                    new("MON-1", "Primary", ColorSettings.Neutral),
                    new("mon-1", "Primary", ColorSettings.Neutral)
                ]
            }]
        };
        Assert.False(duplicateMonitor.IsValid);

        var invalidShortcut = new Preferences
        {
            NextShortcut = new Hotkey(HotkeyModifiers.Shift, 0x41)
        };
        Assert.False(invalidShortcut.IsValid);
    }
}
