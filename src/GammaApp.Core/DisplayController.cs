using System.Text.Json.Serialization;

namespace GammaApp.Core;

public sealed record DisplayInfo(string Id, string Name, string Source, int X, int Y, int Width, int Height,
    string? Unavailable = null)
{
    public bool CanAdjust => Unavailable is null;
    public string Label => $"{Name} · {Width} × {Height}";
}

public interface IDisplayBackend
{
    IReadOnlyList<DisplayInfo> Discover();
    ushort[]? Read(DisplayInfo display);
    bool Write(DisplayInfo display, ushort[] ramp);
}

public sealed record DisplayResult(string MonitorId, string MonitorName, bool Success, string Message)
{
    public ColorSettings? PreviewColor { get; init; }
    internal bool CleanDriverRejection { get; init; }
}

public sealed record RampRecord(string MonitorId, ushort[] Original, ushort[] Expected, ushort[]? InFlight = null)
{
    [JsonIgnore] public bool IsValid => !string.IsNullOrWhiteSpace(MonitorId) && IsRamp(Original) && IsRamp(Expected) &&
        (InFlight is null || IsRamp(InFlight));

    private static bool IsRamp(ushort[]? ramp) => ramp?.Length == ColorCurve.RampLength;
}

public sealed record RecoveryData(int Version, List<RampRecord> Ramps)
{
    [JsonIgnore] public bool IsValid => Version == 1 && Ramps is not null && Ramps.All(ramp => ramp?.IsValid == true) &&
        Ramps.Select(ramp => ramp.MonitorId).Distinct(StringComparer.OrdinalIgnoreCase).Count() == Ramps.Count;
}

public sealed class DisplayController(IDisplayBackend backend, Action<RecoveryData> saveRecovery)
{
    private readonly Dictionary<string, RampRecord> owned = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, ColorSettings> kept = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> shared = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> interrupted = new(StringComparer.OrdinalIgnoreCase);
    private PreviewState? preview;
    private string? topology;

    private sealed record PreviewState(DisplayInfo Display, RampRecord? Previous, ushort[] Before,
        ushort[] Expected, ColorSettings Color);

    public IReadOnlyList<DisplayInfo> Discover()
    {
        var displays = backend.Discover();
        var signature = string.Join('|', displays.Select(display =>
            $"{display.Id}:{display.Source}:{display.Unavailable}").Order(StringComparer.OrdinalIgnoreCase));
        if (signature != topology)
        {
            shared.Clear();
            topology = signature;
        }
        return displays.Select(display => shared.Contains(display.Id)
            ? display with { Unavailable = "This display shares its color adjustment with another display." }
            : display).ToArray();
    }

    public IReadOnlyDictionary<string, ColorSettings> KeptSettings() =>
        new Dictionary<string, ColorSettings>(kept, StringComparer.OrdinalIgnoreCase);

    public DisplayResult Preview(DisplayInfo display, ColorSettings color)
    {
        var result = Set(display.Id, display.Name, color, true);
        if (result.Success) return result with { PreviewColor = color };
        if (!result.CleanDriverRejection) return result;

        var previous = preview?.Color ?? kept.GetValueOrDefault(display.Id) ?? ColorSettings.Neutral;
        foreach (var channel in Enum.GetValues<ColorChannel>())
        {
            if (color.Get(channel, Adjustment.Gamma) is { } requested &&
                previous.Get(channel, Adjustment.Gamma) is { } accepted && requested != accepted &&
                previous.With(channel, Adjustment.Gamma, requested) == color)
            {
                return FindAcceptedGamma(channel, accepted, requested);
            }
        }
        return result with { PreviewColor = preview?.Color };

        DisplayResult FindAcceptedGamma(ColorChannel channel, double accepted, double requested)
        {
            const double stepsPerUnit = 20;
            const double epsilon = 0.000001;
            var direction = Math.Sign(requested - accepted);
            var lower = (int)Math.Floor(direction * accepted * stepsPerUnit + epsilon);
            var upper = (int)Math.Ceiling(direction * requested * stepsPerUnit - epsilon) - 1;
            var step = upper;
            while (lower < upper)
            {
                var gamma = direction * step / stepsPerUnit;
                var candidate = color.With(channel, Adjustment.Gamma, gamma);
                var attempt = Set(display.Id, display.Name, candidate, true);
                if (attempt.Success)
                {
                    lower = step;
                }
                else if (attempt.CleanDriverRejection)
                {
                    upper = step - 1;
                }
                else
                {
                    return attempt;
                }
                step = lower + (upper - lower + 1) / 2;
            }

            if (preview is not { } current || current.Color.Get(channel, Adjustment.Gamma) is not { } effective)
                return result;
            return result with
            {
                Success = true,
                PreviewColor = current.Color,
                Message = $"The driver rejected gamma {requested:0.##}. Using {effective:0.##}."
            };
        }
    }

    public IReadOnlyList<DisplayResult> Apply(Preset preset) => preset.Entries.Select(entry =>
        Set(entry.MonitorId, entry.MonitorName, entry.Color, false)).ToArray();

    public DisplayResult? Keep()
    {
        if (preview is not { } pending) return null;
        var display = Find(pending.Display.Id);
        if (display is not { CanAdjust: true } || !Same(backend.Read(display), pending.Expected))
            return Revert() is { } reverted
                ? reverted with { Success = false, Message = "The preview color could not be confirmed. " + reverted.Message }
                : null;
        kept[display.Id] = pending.Color;
        preview = null;
        return Result(display, true, "Color kept.");
    }

    public DisplayResult? Revert()
    {
        if (preview is not { } pending) return null;
        preview = null;
        if (Same(pending.Before, pending.Expected) && !owned.ContainsKey(pending.Display.Id))
            return Result(pending.Display, true, "Previous color retained.");
        var display = backend.Discover().FirstOrDefault(item => EqualId(item.Id, pending.Display.Id));
        if (display is not { CanAdjust: true })
        {
            interrupted.Add(pending.Display.Id);
            return Result(pending.Display, false, "The display changed. Restoration will be retried when it is available.");
        }

        var current = backend.Read(display);
        if (current is null)
        {
            interrupted.Add(display.Id);
            return Result(display, false, "The previous color could not be read. Restoration is pending.");
        }
        var stillOwned = Same(current, pending.Expected) ||
            (interrupted.Contains(display.Id) && Same(current, owned.GetValueOrDefault(display.Id)?.Expected));
        if (!stillOwned)
        {
            Forget(display.Id);
            return Result(display, false, "Another process changed the display color.");
        }
        if (!Same(current, pending.Before) &&
            (!WriteAndRead(display, pending.Before, out var restored) || !Same(restored, pending.Before)))
        {
            interrupted.Add(display.Id);
            return Result(display, false, "The previous color could not be restored.");
        }

        ResetRecord(display.Id, pending.Previous);
        interrupted.Remove(display.Id);
        Save();
        return Result(display, true, "Previous color restored.");
    }

    public IReadOnlyList<DisplayResult> Restore(string? id = null)
    {
        var results = new List<DisplayResult>();
        if (Revert() is { Success: false } failedPreview) results.Add(failedPreview);
        // Restoration may still be needed after this topology has been marked as coupled.
        var displays = backend.Discover();
        foreach (var record in owned.Values.Where(record => id is null || EqualId(id, record.MonitorId)).ToArray())
        {
            var display = displays.FirstOrDefault(item => EqualId(item.Id, record.MonitorId));
            if (display is not { CanAdjust: true })
            {
                results.Add(new(record.MonitorId, display?.Name ?? "Disconnected display", false,
                    "Restoration is pending until this display becomes available."));
                continue;
            }
            var current = backend.Read(display);
            if (current is null)
            {
                results.Add(Result(display, false, "The current color could not be read."));
                continue;
            }
            if (Same(current, record.Original))
            {
                Forget(display.Id);
                results.Add(Result(display, true, "Original color restored."));
            }
            else if (!Same(current, record.Expected) && !Same(current, record.InFlight))
            {
                Forget(display.Id);
                results.Add(Result(display, false, "Another process changed the display color."));
            }
            else if (WriteAndRead(display, record.Original, out var restored) && Same(restored, record.Original))
            {
                Forget(display.Id);
                results.Add(Result(display, true, "Original color restored."));
            }
            else
            {
                results.Add(Result(display, false, "The driver did not restore the original color."));
            }
        }
        foreach (var key in kept.Keys.Where(key => (id is null || EqualId(id, key)) && !owned.ContainsKey(key)).ToArray())
            kept.Remove(key);
        return results;
    }

    public IReadOnlyList<DisplayResult> Recover(RecoveryData data)
    {
        foreach (var record in data.Ramps)
            if (owned.TryAdd(record.MonitorId, record)) interrupted.Add(record.MonitorId);
        return Restore();
    }

    public IReadOnlyList<DisplayResult> RetryRestoration()
    {
        var available = backend.Discover().Where(display => display.CanAdjust && interrupted.Contains(display.Id));
        return available.SelectMany(display => Restore(display.Id)).ToArray();
    }

    public void DetectChanges()
    {
        if (preview is not null) return;
        foreach (var display in Discover().Where(display => display.CanAdjust && owned.ContainsKey(display.Id)))
        {
            var record = owned[display.Id];
            var current = backend.Read(display);
            if (current is not null && !Same(current, record.Expected) && !Same(current, record.InFlight))
                Forget(display.Id);
        }
    }

    private DisplayResult Set(string id, string name, ColorSettings color, bool temporary)
    {
        var pending = preview;
        if (pending is not null && (!temporary || !EqualId(pending.Display.Id, id)))
            return new(id, name, false, "Finish the current live adjustment first.");
        if (interrupted.Contains(id) && Restore(id).Any(result => !result.Success) && owned.ContainsKey(id))
            return new(id, name, false, "Restore the previous color before making another adjustment.");
        var displays = Discover();
        var display = displays.FirstOrDefault(item => EqualId(item.Id, id));
        if (display is null) return new(id, name, false, "Display disconnected.");
        if (!display.CanAdjust) return Result(display, false, display.Unavailable!);
        if (!color.IsValid) return Result(display, false, "Invalid color settings.");
        var before = backend.Read(display);
        if (before is null) return Result(display, false, "The graphics driver did not expose a gamma ramp.");

        if (pending is not null && !Same(before, pending.Expected))
        {
            preview = null;
            Forget(id);
            return Result(display, false, "Another process changed the display color.");
        }

        owned.TryGetValue(id, out var previous);
        if (previous is not null && !Same(before, previous.Expected))
        {
            Forget(id);
            previous = null;
        }
        var original = previous?.Original ?? before;
        var desired = ColorCurve.Compose(original, color);
        if (Same(before, desired))
        {
            if (temporary) TrackPreview(before);
            else kept[id] = color;
            return Result(display, true, "Color is already in effect.");
        }

        var peers = new Dictionary<DisplayInfo, ushort[]>();
        foreach (var peer in displays.Where(item => item.CanAdjust && !EqualId(item.Id, id)))
            if (backend.Read(peer) is { } peerBefore) peers.Add(peer, peerBefore);

        var intent = new RampRecord(id, original, before, desired);
        owned[id] = intent;
        try { Save(); }
        catch
        {
            ResetRecord(id, previous);
            throw;
        }

        var wrote = WriteAndRead(display, desired, out var actual);
        var coupled = new Dictionary<DisplayInfo, ushort[]>();
        foreach (var (peer, peerBefore) in peers)
            if (backend.Read(peer) is { } peerAfter && !Same(peerBefore, peerAfter))
                coupled.Add(peer, peerAfter);

        if (coupled.Count > 0)
        {
            TryRollback(display, actual, before);
            foreach (var (peer, peerAfter) in coupled)
            {
                TryRollback(peer, peerAfter, peers[peer]);
                shared.Add(peer.Id);
            }
            shared.Add(id);
        }

        if (!wrote || Same(actual, before) || !MatchesDriverPrecision(actual, desired) || coupled.Count > 0)
        {
            if (coupled.Count == 0) TryRollback(display, actual, before);
            var current = backend.Read(display);
            if (Same(current, before))
                ResetRecord(id, previous);
            else if (current is not null && Same(current, actual))
            {
                owned[id] = intent with { Expected = current, InFlight = null };
                interrupted.Add(id);
            }
            Save();

            var restored = Same(current, before) && coupled.Keys.All(peer => Same(backend.Read(peer), peers[peer]));
            var reason = coupled.Count > 0 ? "The graphics driver changed another display." : "The graphics driver rejected this adjustment.";
            return Result(display, false, restored ? reason : reason + " Color restoration could not be verified.")
                with { CleanDriverRejection = restored && coupled.Count == 0 };
        }

        owned[id] = intent with { Expected = actual!, InFlight = null };
        if (temporary)
            TrackPreview(actual!);
        else
            kept[id] = color;
        Save();
        return Result(display, true, temporary ? "Previewing color." : "Color applied.");

        void TrackPreview(ushort[] expected) => preview = pending is null
            ? new(display, previous, before, expected, color)
            : pending with { Expected = expected, Color = color };
    }

    private DisplayInfo? Find(string id) => Discover().FirstOrDefault(display => EqualId(display.Id, id));

    private void TryRollback(DisplayInfo display, ushort[]? expected, ushort[] before)
    {
        var resolved = Find(display.Id);
        if (resolved is not { CanAdjust: true } || resolved.Source != display.Source) return;
        var current = backend.Read(resolved);
        if (current is not null && Same(current, expected) && !Same(current, before))
            backend.Write(resolved, before);
    }

    private bool WriteAndRead(DisplayInfo display, ushort[] ramp, out ushort[]? actual)
    {
        var wrote = backend.Write(display, ramp);
        actual = backend.Read(display);
        return wrote && actual is not null;
    }

    private static bool Same(ushort[]? left, ushort[]? right) =>
        left is not null && right is not null && left.AsSpan().SequenceEqual(right);

    private static bool MatchesDriverPrecision(ushort[]? actual, ushort[] requested)
    {
        if (actual is null || actual.Length != requested.Length) return false;
        for (var i = 0; i < requested.Length; i++)
            if (Math.Abs(actual[i] - requested[i]) > byte.MaxValue) return false;
        return true;
    }

    private static DisplayResult Result(DisplayInfo display, bool success, string message) =>
        new(display.Id, display.Name, success, message);

    private static bool EqualId(string left, string right) => StringComparer.OrdinalIgnoreCase.Equals(left, right);

    private void ResetRecord(string id, RampRecord? previous)
    {
        if (previous is null) owned.Remove(id);
        else owned[id] = previous;
    }

    private void Forget(string id)
    {
        owned.Remove(id);
        kept.Remove(id);
        interrupted.Remove(id);
        Save();
    }

    private void Save() => saveRecovery(new RecoveryData(1, owned.Values.ToList()));
}
