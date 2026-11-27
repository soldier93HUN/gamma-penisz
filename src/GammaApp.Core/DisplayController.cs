using System.Text.Json.Serialization;

namespace GammaApp.Core;

public sealed record DisplayInfo(string Id, string Name, string Source, int X, int Y, int Width, int Height,
    string? Unavailable = null, VibranceRange? Vibrance = null)
{
    public bool CanAdjust => Unavailable is null;
    public bool CanAdjustVibrance => CanAdjust && Vibrance is { IsValid: true };
    public string Label => $"{Name} · {Width} × {Height}";
}

public interface IDisplayBackend
{
    IReadOnlyList<DisplayInfo> Discover();
    ushort[]? Read(DisplayInfo display);
    bool Write(DisplayInfo display, ushort[] ramp);
    int? ReadVibrance(DisplayInfo display) => null;
    bool WriteVibrance(DisplayInfo display, int level) => false;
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

public sealed record VibranceRecord(string MonitorId, int Original, int Expected, int? InFlight = null)
{
    [JsonIgnore] public bool IsValid => !string.IsNullOrWhiteSpace(MonitorId);
}

public sealed record RecoveryData(int Version, List<RampRecord> Ramps, List<VibranceRecord>? Vibrances = null)
{
    [JsonIgnore] public bool IsValid => Version == 1 && Ramps is not null && Ramps.All(ramp => ramp?.IsValid == true) &&
        Ramps.Select(ramp => ramp.MonitorId).Distinct(StringComparer.OrdinalIgnoreCase).Count() == Ramps.Count &&
        (Vibrances is null || (Vibrances.All(record => record?.IsValid == true) &&
            Vibrances.Select(record => record.MonitorId).Distinct(StringComparer.OrdinalIgnoreCase).Count() == Vibrances.Count));
}

public sealed class DisplayController(IDisplayBackend backend, Action<RecoveryData> saveRecovery)
{
    private readonly Dictionary<string, RampRecord> owned = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, VibranceRecord> ownedVibrance = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, ColorSettings> kept = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> shared = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> sharedVibrance = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> interrupted = new(StringComparer.OrdinalIgnoreCase);
    private PreviewState? preview;
    private string? topology;

    private sealed record PreviewState(DisplayInfo Display,
        RampRecord? PreviousRamp, ushort[] BeforeRamp, ushort[] ExpectedRamp,
        VibranceRecord? PreviousVibrance, int? BeforeVibrance, int? ExpectedVibrance,
        ColorSettings Color);

    public IReadOnlyList<DisplayInfo> Discover()
    {
        var displays = backend.Discover();
        var signature = string.Join('|', displays.Select(display =>
            $"{display.Id}:{display.Source}:{display.Unavailable}:{display.Vibrance}").Order(StringComparer.OrdinalIgnoreCase));
        if (signature != topology)
        {
            shared.Clear();
            sharedVibrance.Clear();
            topology = signature;
        }
        return displays.Select(display =>
        {
            if (shared.Contains(display.Id))
                return display with { Unavailable = "This display shares its color adjustment with another display.", Vibrance = null };
            if (sharedVibrance.Contains(display.Id))
                return display with { Vibrance = null };
            return display;
        }).ToArray();
    }

    public IReadOnlyDictionary<string, ColorSettings> KeptSettings() =>
        new Dictionary<string, ColorSettings>(kept, StringComparer.OrdinalIgnoreCase);

    public IReadOnlyDictionary<string, int> CurrentVibrances()
    {
        var values = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var display in Discover().Where(item => item.CanAdjustVibrance))
        {
            if (backend.ReadVibrance(display) is { } raw)
                values[display.Id] = VibranceScale.FromDriver(raw, display.Vibrance!);
        }
        return values;
    }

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
        var rampMatches = display is { CanAdjust: true } && Same(backend.Read(display), pending.ExpectedRamp);
        var vibranceMatches = pending.ExpectedVibrance is not { } expectedVib ||
            (display is { CanAdjustVibrance: true } && backend.ReadVibrance(display) == expectedVib);
        if (!rampMatches || !vibranceMatches)
            return Revert() is { } reverted
                ? reverted with { Success = false, Message = "The preview color could not be confirmed. " + reverted.Message }
                : null;
        kept[display!.Id] = MergeKept(display.Id, pending.Color);
        preview = null;
        return Result(display, true, "Color kept.");
    }

    public DisplayResult? Revert()
    {
        if (preview is not { } pending) return null;
        preview = null;
        var id = pending.Display.Id;
        var noRampChange = Same(pending.BeforeRamp, pending.ExpectedRamp) && !owned.ContainsKey(id);
        var noVibranceChange = pending.BeforeVibrance == pending.ExpectedVibrance && !ownedVibrance.ContainsKey(id);
        if (noRampChange && noVibranceChange)
            return Result(pending.Display, true, "Previous color retained.");

        var display = backend.Discover().FirstOrDefault(item => EqualId(item.Id, id));
        if (display is not { CanAdjust: true })
        {
            interrupted.Add(id);
            return Result(pending.Display, false, "The display changed. Restoration will be retried when it is available.");
        }

        var currentRamp = backend.Read(display);
        if (currentRamp is null)
        {
            interrupted.Add(display.Id);
            return Result(display, false, "The previous color could not be read. Restoration is pending.");
        }

        var externalChange = false;
        var restoreFailed = false;

        var rampStillOwned = Same(currentRamp, pending.ExpectedRamp) ||
            (interrupted.Contains(display.Id) && Same(currentRamp, owned.GetValueOrDefault(display.Id)?.Expected));
        if (!rampStillOwned)
        {
            owned.Remove(display.Id);
            externalChange = true;
        }
        else if (!Same(currentRamp, pending.BeforeRamp))
        {
            if (!WriteAndRead(display, pending.BeforeRamp, out var restored) || !Same(restored, pending.BeforeRamp))
                restoreFailed = true;
            else
                ResetRamp(display.Id, pending.PreviousRamp);
        }
        else
        {
            ResetRamp(display.Id, pending.PreviousRamp);
        }

        if (pending.BeforeVibrance is { } beforeVib && pending.ExpectedVibrance is { } expectedVib)
        {
            var currentVib = backend.ReadVibrance(display);
            if (currentVib is null)
            {
                restoreFailed = true;
            }
            else
            {
                var vibStillOwned = currentVib == expectedVib ||
                    (interrupted.Contains(display.Id) && currentVib == ownedVibrance.GetValueOrDefault(display.Id)?.Expected);
                if (!vibStillOwned)
                {
                    ownedVibrance.Remove(display.Id);
                    externalChange = true;
                }
                else if (currentVib != beforeVib)
                {
                    if (!WriteAndReadVibrance(display, beforeVib, out var restoredVib) || restoredVib != beforeVib)
                        restoreFailed = true;
                    else
                        ResetVibrance(display.Id, pending.PreviousVibrance);
                }
                else
                {
                    ResetVibrance(display.Id, pending.PreviousVibrance);
                }
            }
        }

        if (externalChange)
        {
            SyncKeptAfterForget(display.Id);
            if (!restoreFailed) interrupted.Remove(display.Id);
            else interrupted.Add(display.Id);
            Save();
            return Result(display, false, "Another process changed the display color.");
        }
        if (restoreFailed)
        {
            interrupted.Add(display.Id);
            Save();
            return Result(display, false, "The previous color could not be restored.");
        }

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
        var targets = owned.Keys.Union(ownedVibrance.Keys, StringComparer.OrdinalIgnoreCase)
            .Where(key => id is null || EqualId(id, key)).ToArray();

        foreach (var monitorId in targets)
        {
            var display = displays.FirstOrDefault(item => EqualId(item.Id, monitorId));
            if (display is not { CanAdjust: true })
            {
                results.Add(new(monitorId, display?.Name ?? "Disconnected display", false,
                    "Restoration is pending until this display becomes available."));
                continue;
            }

            var externalChange = false;
            string? errorMessage = null;

            if (owned.TryGetValue(monitorId, out var rampRecord))
            {
                var current = backend.Read(display);
                if (current is null)
                {
                    errorMessage ??= "The current color could not be read.";
                }
                else if (Same(current, rampRecord.Original))
                {
                    owned.Remove(monitorId);
                }
                else if (!Same(current, rampRecord.Expected) && !Same(current, rampRecord.InFlight))
                {
                    owned.Remove(monitorId);
                    externalChange = true;
                }
                else if (WriteAndRead(display, rampRecord.Original, out var restored) && Same(restored, rampRecord.Original))
                {
                    owned.Remove(monitorId);
                }
                else
                {
                    errorMessage ??= "The driver did not restore the original color.";
                }
            }

            if (ownedVibrance.TryGetValue(monitorId, out var vibRecord))
            {
                var current = backend.ReadVibrance(display);
                if (current is null)
                {
                    errorMessage ??= "The current digital vibrance could not be read.";
                }
                else if (current == vibRecord.Original)
                {
                    ownedVibrance.Remove(monitorId);
                }
                else if (current != vibRecord.Expected && current != vibRecord.InFlight)
                {
                    ownedVibrance.Remove(monitorId);
                    externalChange = true;
                }
                else if (WriteAndReadVibrance(display, vibRecord.Original, out var restored) && restored == vibRecord.Original)
                {
                    ownedVibrance.Remove(monitorId);
                }
                else
                {
                    errorMessage ??= "The driver did not restore the original digital vibrance.";
                }
            }

            if (!owned.ContainsKey(monitorId) && !ownedVibrance.ContainsKey(monitorId))
            {
                kept.Remove(monitorId);
                interrupted.Remove(monitorId);
            }
            else
            {
                SyncKeptAfterForget(monitorId);
            }
            Save();

            if (errorMessage is not null)
                results.Add(Result(display, false, errorMessage));
            else if (externalChange)
                results.Add(Result(display, false, "Another process changed the display color."));
            else
                results.Add(Result(display, true, "Original color restored."));
        }

        foreach (var key in kept.Keys.Where(key => (id is null || EqualId(id, key)) &&
                     !owned.ContainsKey(key) && !ownedVibrance.ContainsKey(key)).ToArray())
            kept.Remove(key);
        return results;
    }

    public IReadOnlyList<DisplayResult> Recover(RecoveryData data)
    {
        foreach (var record in data.Ramps)
            if (owned.TryAdd(record.MonitorId, record)) interrupted.Add(record.MonitorId);
        if (data.Vibrances is not null)
            foreach (var record in data.Vibrances)
                if (ownedVibrance.TryAdd(record.MonitorId, record)) interrupted.Add(record.MonitorId);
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
        var changed = false;
        foreach (var display in Discover().Where(display => display.CanAdjust))
        {
            if (owned.TryGetValue(display.Id, out var rampRecord))
            {
                var current = backend.Read(display);
                if (current is not null && !Same(current, rampRecord.Expected) && !Same(current, rampRecord.InFlight))
                {
                    owned.Remove(display.Id);
                    changed = true;
                }
            }
            if (ownedVibrance.TryGetValue(display.Id, out var vibRecord))
            {
                var current = backend.ReadVibrance(display);
                if (current is not null && current != vibRecord.Expected && current != vibRecord.InFlight)
                {
                    ownedVibrance.Remove(display.Id);
                    changed = true;
                }
            }
            if (changed) SyncKeptAfterForget(display.Id);
        }
        if (changed) Save();
    }

    private DisplayResult Set(string id, string name, ColorSettings color, bool temporary)
    {
        var pending = preview;
        if (pending is not null && (!temporary || !EqualId(pending.Display.Id, id)))
            return new(id, name, false, "Finish the current live adjustment first.");
        if (interrupted.Contains(id) && Restore(id).Any(result => !result.Success) &&
            (owned.ContainsKey(id) || ownedVibrance.ContainsKey(id)))
            return new(id, name, false, "Restore the previous color before making another adjustment.");

        var displays = Discover();
        var display = displays.FirstOrDefault(item => EqualId(item.Id, id));
        if (display is null) return new(id, name, false, "Display disconnected.");
        if (!display.CanAdjust) return Result(display, false, display.Unavailable!);
        if (!color.IsValid) return Result(display, false, "Invalid color settings.");

        var beforeRamp = backend.Read(display);
        if (beforeRamp is null) return Result(display, false, "The graphics driver did not expose a gamma ramp.");

        if (pending is not null && !Same(beforeRamp, pending.ExpectedRamp))
        {
            preview = null;
            Forget(id);
            return Result(display, false, "Another process changed the display color.");
        }

        owned.TryGetValue(id, out var previousRamp);
        if (previousRamp is not null && !Same(beforeRamp, previousRamp.Expected))
        {
            owned.Remove(id);
            previousRamp = null;
            SyncKeptAfterForget(id);
            Save();
        }

        var managesVibrance = color.Vibrance is not null || pending?.ExpectedVibrance is not null;
        int? beforeVibrance = null;
        int? desiredVibrance = null;
        VibranceRecord? previousVibrance = null;

        if (managesVibrance)
        {
            if (!display.CanAdjustVibrance)
                return Result(display, false, "The graphics driver does not expose digital vibrance.");
            beforeVibrance = backend.ReadVibrance(display);
            if (beforeVibrance is null)
                return Result(display, false, "The graphics driver did not report digital vibrance.");
            if (pending?.ExpectedVibrance is { } expectedVib && beforeVibrance != expectedVib)
            {
                preview = null;
                Forget(id);
                return Result(display, false, "Another process changed the display color.");
            }
            ownedVibrance.TryGetValue(id, out previousVibrance);
            if (previousVibrance is not null && beforeVibrance != previousVibrance.Expected)
            {
                ownedVibrance.Remove(id);
                previousVibrance = null;
                SyncKeptAfterForget(id);
                Save();
            }
            desiredVibrance = color.Vibrance is { } level
                ? VibranceScale.ToDriver(level, display.Vibrance!)
                : pending!.BeforeVibrance!.Value;
        }

        var originalRamp = previousRamp?.Original ?? beforeRamp;
        var desiredRamp = ColorCurve.Compose(originalRamp, color);
        var rampChanged = !Same(beforeRamp, desiredRamp);
        var vibranceChanged = desiredVibrance is { } dv && beforeVibrance is { } bv && dv != bv;

        if (!rampChanged && !vibranceChanged)
        {
            if (temporary) TrackPreview(beforeRamp, managesVibrance ? beforeVibrance : null);
            else kept[id] = MergeKept(id, color);
            return Result(display, true, "Color is already in effect.");
        }

        var peerRamps = new Dictionary<DisplayInfo, ushort[]>();
        if (rampChanged)
            foreach (var peer in displays.Where(item => item.CanAdjust && !EqualId(item.Id, id)))
                if (backend.Read(peer) is { } peerBefore) peerRamps.Add(peer, peerBefore);

        var peerVibrances = new Dictionary<DisplayInfo, int>();
        if (vibranceChanged)
            foreach (var peer in displays.Where(item => item.CanAdjustVibrance && !EqualId(item.Id, id)))
                if (backend.ReadVibrance(peer) is { } peerBefore) peerVibrances.Add(peer, peerBefore);

        RampRecord? rampIntent = null;
        VibranceRecord? vibranceIntent = null;
        if (rampChanged)
        {
            rampIntent = new RampRecord(id, originalRamp, beforeRamp, desiredRamp);
            owned[id] = rampIntent;
        }
        if (vibranceChanged)
        {
            vibranceIntent = new VibranceRecord(id, previousVibrance?.Original ?? beforeVibrance!.Value,
                beforeVibrance!.Value, desiredVibrance!.Value);
            ownedVibrance[id] = vibranceIntent;
        }

        try { Save(); }
        catch
        {
            ResetRamp(id, previousRamp);
            ResetVibrance(id, previousVibrance);
            throw;
        }

        ushort[]? actualRamp = null;
        var coupledRamps = new Dictionary<DisplayInfo, ushort[]>();
        var rampOk = true;
        if (rampChanged)
        {
            var wroteRamp = WriteAndRead(display, desiredRamp, out actualRamp);
            foreach (var (peer, peerBefore) in peerRamps)
                if (backend.Read(peer) is { } peerAfter && !Same(peerBefore, peerAfter))
                    coupledRamps.Add(peer, peerAfter);
            rampOk = wroteRamp && !Same(actualRamp, beforeRamp) &&
                MatchesDriverPrecision(actualRamp, desiredRamp) && coupledRamps.Count == 0;
        }

        int? actualVibrance = null;
        var coupledVibrances = new Dictionary<DisplayInfo, int>();
        var vibranceAttempted = false;
        var vibranceOk = true;
        if (vibranceChanged && rampOk)
        {
            vibranceAttempted = true;
            var wroteVib = WriteAndReadVibrance(display, desiredVibrance!.Value, out actualVibrance);
            foreach (var (peer, peerBefore) in peerVibrances)
                if (backend.ReadVibrance(peer) is { } peerAfter && peerBefore != peerAfter)
                    coupledVibrances.Add(peer, peerAfter);
            vibranceOk = wroteVib && actualVibrance != beforeVibrance &&
                VibranceScale.MatchesDriverPrecision(actualVibrance!.Value, desiredVibrance!.Value, display.Vibrance!) &&
                coupledVibrances.Count == 0;
        }

        if (!rampOk || !vibranceOk)
        {
            if (coupledRamps.Count > 0)
            {
                TryRollbackRamp(display, actualRamp, beforeRamp);
                foreach (var (peer, peerAfter) in coupledRamps)
                {
                    TryRollbackRamp(peer, peerAfter, peerRamps[peer]);
                    shared.Add(peer.Id);
                }
                shared.Add(id);
            }
            else if (rampChanged)
            {
                TryRollbackRamp(display, actualRamp, beforeRamp);
            }

            if (coupledVibrances.Count > 0)
            {
                TryRollbackVibrance(display, actualVibrance, beforeVibrance!.Value);
                foreach (var (peer, peerAfter) in coupledVibrances)
                {
                    TryRollbackVibrance(peer, peerAfter, peerVibrances[peer]);
                    sharedVibrance.Add(peer.Id);
                }
                sharedVibrance.Add(id);
            }
            else if (vibranceAttempted)
            {
                TryRollbackVibrance(display, actualVibrance, beforeVibrance!.Value);
            }

            var currentRamp = rampChanged ? backend.Read(display) : beforeRamp;
            if (rampChanged)
            {
                if (Same(currentRamp, beforeRamp))
                    ResetRamp(id, previousRamp);
                else if (currentRamp is not null && Same(currentRamp, actualRamp))
                {
                    owned[id] = rampIntent! with { Expected = currentRamp, InFlight = null };
                    interrupted.Add(id);
                }
            }

            var currentVib = vibranceAttempted ? backend.ReadVibrance(display) : beforeVibrance;
            if (vibranceChanged)
            {
                if (!vibranceAttempted || currentVib == beforeVibrance)
                    ResetVibrance(id, previousVibrance);
                else if (currentVib is not null && currentVib == actualVibrance)
                {
                    ownedVibrance[id] = vibranceIntent! with { Expected = currentVib.Value, InFlight = null };
                    interrupted.Add(id);
                }
            }
            Save();

            var restored = (!rampChanged || Same(currentRamp, beforeRamp)) &&
                (!vibranceAttempted || currentVib == beforeVibrance) &&
                coupledRamps.Keys.All(peer => Same(backend.Read(peer), peerRamps[peer])) &&
                coupledVibrances.Keys.All(peer => backend.ReadVibrance(peer) == peerVibrances[peer]);
            var anyCoupled = coupledRamps.Count > 0 || coupledVibrances.Count > 0;
            var reason = anyCoupled ? "The graphics driver changed another display." :
                !rampOk ? "The graphics driver rejected this adjustment." :
                "The graphics driver rejected this digital vibrance adjustment.";
            return Result(display, false, restored ? reason : reason + " Color restoration could not be verified.")
                with { CleanDriverRejection = restored && !anyCoupled && !rampOk };
        }

        if (rampChanged) owned[id] = rampIntent! with { Expected = actualRamp!, InFlight = null };
        if (vibranceChanged)
        {
            if (color.Vibrance is null) ResetVibrance(id, previousVibrance);
            else ownedVibrance[id] = vibranceIntent! with { Expected = actualVibrance!.Value, InFlight = null };
        }
        if (temporary)
            TrackPreview(rampChanged ? actualRamp! : beforeRamp,
                vibranceChanged ? (color.Vibrance is null ? null : actualVibrance) : (managesVibrance ? beforeVibrance : null));
        else
            kept[id] = MergeKept(id, color);
        Save();
        return Result(display, true, temporary ? "Previewing color." : "Color applied.");

        void TrackPreview(ushort[] expectedRamp, int? expectedVibrance) => preview = pending is null
            ? new(display, previousRamp, beforeRamp, expectedRamp,
                managesVibrance ? previousVibrance : null, managesVibrance ? beforeVibrance : null, expectedVibrance, color)
            : pending with
            {
                ExpectedRamp = expectedRamp,
                PreviousVibrance = pending.BeforeVibrance is null && managesVibrance ? previousVibrance : pending.PreviousVibrance,
                BeforeVibrance = pending.BeforeVibrance ?? (managesVibrance ? beforeVibrance : null),
                ExpectedVibrance = managesVibrance ? expectedVibrance : pending.ExpectedVibrance,
                Color = color
            };
    }

    private ColorSettings MergeKept(string id, ColorSettings color) =>
        color.Vibrance is null && ownedVibrance.ContainsKey(id) && kept.TryGetValue(id, out var existing)
            ? color.WithVibrance(existing.Vibrance)
            : color;

    private DisplayInfo? Find(string id) => Discover().FirstOrDefault(display => EqualId(display.Id, id));

    private void TryRollbackRamp(DisplayInfo display, ushort[]? expected, ushort[] before)
    {
        var resolved = Find(display.Id);
        if (resolved is not { CanAdjust: true } || resolved.Source != display.Source) return;
        var current = backend.Read(resolved);
        if (current is not null && Same(current, expected) && !Same(current, before))
            backend.Write(resolved, before);
    }

    private void TryRollbackVibrance(DisplayInfo display, int? expected, int before)
    {
        var resolved = Find(display.Id);
        if (resolved is not { CanAdjustVibrance: true } || resolved.Source != display.Source) return;
        var current = backend.ReadVibrance(resolved);
        if (current is not null && current == expected && current != before)
            backend.WriteVibrance(resolved, before);
    }

    private bool WriteAndRead(DisplayInfo display, ushort[] ramp, out ushort[]? actual)
    {
        var wrote = backend.Write(display, ramp);
        actual = backend.Read(display);
        return wrote && actual is not null;
    }

    private bool WriteAndReadVibrance(DisplayInfo display, int level, out int? actual)
    {
        var wrote = backend.WriteVibrance(display, level);
        actual = backend.ReadVibrance(display);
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

    private void ResetRamp(string id, RampRecord? previous)
    {
        if (previous is null) owned.Remove(id);
        else owned[id] = previous;
    }

    private void ResetVibrance(string id, VibranceRecord? previous)
    {
        if (previous is null) ownedVibrance.Remove(id);
        else ownedVibrance[id] = previous;
    }

    private void SyncKeptAfterForget(string id)
    {
        var hasRamp = owned.ContainsKey(id);
        var hasVib = ownedVibrance.ContainsKey(id);
        if (!hasRamp && !hasVib)
        {
            kept.Remove(id);
            interrupted.Remove(id);
        }
        else if (kept.TryGetValue(id, out var current))
        {
            if (!hasRamp) kept[id] = ColorSettings.Neutral.WithVibrance(current.Vibrance);
            else if (!hasVib) kept[id] = current.WithVibrance(null);
        }
    }

    private void Forget(string id)
    {
        owned.Remove(id);
        ownedVibrance.Remove(id);
        kept.Remove(id);
        interrupted.Remove(id);
        Save();
    }

    private void Save() => saveRecovery(new RecoveryData(1, owned.Values.ToList(),
        ownedVibrance.Count > 0 ? ownedVibrance.Values.ToList() : null));
}
