using GammaApp.Core;

namespace GammaApp.Tests;

public sealed class DisplayControllerTests
{
    private static readonly VibranceRange AmdRange = new(0, 100, 200, 1);
    private static readonly VibranceRange NvidiaRange = new(-100, 0, 100, 1);
    private static readonly DisplayInfo Left = new("left", "Monitor", "DISPLAY1", 0, 0, 1920, 1080, null, AmdRange);
    private static readonly DisplayInfo Right = new("right", "Monitor", "DISPLAY2", 1920, 0, 1920, 1080, null, NvidiaRange);
    private static readonly ColorSettings Warm = ColorSettings.Neutral.With(ColorChannel.Blue, Adjustment.Gamma, 0.82);
    private static readonly ColorSettings Bright = ColorSettings.Neutral.With(ColorChannel.All, Adjustment.Brightness, 8);
    private static readonly ushort[] Baseline = Enumerable.Range(0, 768).Select(index => (ushort)(index % 256 * 257)).ToArray();

    private readonly FakeDisplay backend = new();
    private RecoveryData? journal;
    private DisplayController Controller() => new(backend, record => journal = record);

    [Fact]
    public void PreviewTimeoutRestoresLastKeptColorAndQuitRestoresOriginal()
    {
        var controller = Controller();
        Assert.True(controller.Preview(Left, Warm).Success);
        Assert.True(controller.Keep()?.Success);
        var kept = backend.Read(Left);
        Assert.True(controller.Preview(Left, Bright).Success);
        Assert.NotEqual(kept, backend.Read(Left));
        Assert.Equal(Baseline, backend.Read(Right));

        Assert.True(controller.Revert()?.Success);
        Assert.Equal(kept, backend.Read(Left));
        Assert.Equal(Warm, controller.KeptSettings()[Left.Id]);
        Assert.True(Assert.Single(controller.Restore()).Success);
        Assert.Equal(Baseline, backend.Read(Left));
        Assert.Empty(journal!.Ramps);
    }

    [Fact]
    public void AdjustmentsApplyIndependentlyToTwoIdenticalModels()
    {
        var controller = Controller();
        var results = controller.Apply(new(Guid.NewGuid(), "Color", [new(Left.Id, Left.Name, Bright), new(Right.Id, Right.Name, Warm)]));
        Assert.All(results, result => Assert.True(result.Success));
        Assert.Equal(ColorCurve.Compose(Baseline, Bright), backend.Read(Left));
        Assert.Equal(ColorCurve.Compose(Baseline, Warm), backend.Read(Right));
    }

    [Fact]
    public void DisconnectedAndHdrEntriesAreSkippedWithoutPreventingOtherWrites()
    {
        backend.Displays = [Left, Right with { Unavailable = "HDR is active" }];
        var changes = new Preset(Guid.NewGuid(), "Work",
            [new(Left.Id.ToUpperInvariant(), Left.Name, Bright), new(Right.Id, Right.Name, Warm), new("missing", "Missing", Bright)]);
        var results = Controller().Apply(changes);
        Assert.True(results[0].Success);
        Assert.False(results[1].Success);
        Assert.False(results[2].Success);
        Assert.Equal([Left.Id], backend.Writes);
    }

    [Fact]
    public void DriverSuccessWithoutReadbackChangeIsReportedAsFailure()
    {
        backend.IgnoreWrites = true;
        var result = Controller().Preview(Left, Warm);
        Assert.False(result.Success);
        Assert.Equal(Baseline, backend.Read(Left));
        Assert.Empty(journal!.Ramps);
    }

    [Fact]
    public void UnexpectedSharedRampIsRolledBackAndBothDisplaysAreDisabled()
    {
        backend.ShareRamp = true;
        var controller = Controller();
        var result = controller.Preview(Left, Warm);
        Assert.False(result.Success);
        Assert.Contains("changed another display", result.Message);
        Assert.Equal(Baseline, backend.Read(Left));
        Assert.Equal(Baseline, backend.Read(Right));
        Assert.All(controller.Discover(), display => Assert.False(display.CanAdjust));
    }

    [Fact]
    public void RecoveryPreservesAnExternalRamp()
    {
        Assert.True(Controller().Preview(Left, Bright).Success);
        var external = ColorCurve.Compose(Baseline, Warm);
        backend.Write(Left, external);

        var result = Assert.Single(Controller().Recover(journal!));
        Assert.False(result.Success);
        Assert.Equal(external, backend.Read(Left));
        Assert.Empty(journal!.Ramps);
    }

    [Fact]
    public void RecoveryRestoresAnInFlightRampAfterUnexpectedExit()
    {
        var desired = ColorCurve.Compose(Baseline, Warm);
        backend.Write(Left, desired);
        var result = Assert.Single(Controller().Recover(new(1, [new(Left.Id, Baseline, Baseline, desired)])));
        Assert.True(result.Success);
        Assert.Equal(Baseline, backend.Read(Left));
    }

    [Fact]
    public void DisplayReconnectionRetriesAnInterruptedPreviewRestore()
    {
        var controller = Controller();
        Assert.True(controller.Preview(Left, Warm).Success);
        backend.Displays = [Right];
        Assert.False(controller.Revert()?.Success);
        backend.Displays = [Left, Right];
        Assert.True(Assert.Single(controller.RetryRestoration()).Success);
        Assert.Equal(Baseline, backend.Read(Left));
    }

    [Fact]
    public void KeepingNeutralIsPossibleWithoutWritingToTheMonitor()
    {
        var controller = Controller();
        Assert.True(controller.Preview(Left, ColorSettings.Neutral).Success);
        Assert.True(controller.Keep()?.Success);
        Assert.Equal(ColorSettings.Neutral, controller.KeptSettings()[Left.Id]);
        Assert.Empty(backend.Writes);
    }

    [Fact]
    public void DisplayWriteRequiresAPersistedRecoveryRecord()
    {
        var controller = new DisplayController(backend, _ => throw new IOException("Disk unavailable."));
        Assert.Throws<IOException>(() => controller.Preview(Left, Bright));
        Assert.Empty(backend.Writes);
    }

    [Fact]
    public void MultipleLiveEditsUseTheOriginalCalibrationAndRevertToTheLastAppliedColor()
    {
        var controller = Controller();
        Assert.True(controller.Preview(Left, Warm).Success);
        Assert.True(controller.Keep()?.Success);
        var applied = backend.Read(Left);

        Assert.True(controller.Preview(Left, Bright).Success);
        var darker = Bright.With(ColorChannel.All, Adjustment.Brightness, -12);
        Assert.True(controller.Preview(Left, darker).Success);
        Assert.Equal(ColorCurve.Compose(Baseline, darker), backend.Read(Left));
        Assert.Equal(Baseline, backend.Read(Right));
        Assert.Equal(Warm, controller.KeptSettings()[Left.Id]);

        Assert.True(controller.Revert()?.Success);
        Assert.Equal(applied, backend.Read(Left));
    }

    [Fact]
    public void ApplyingLiveEditsKeepsTheLatestVerifiedColor()
    {
        var controller = Controller();
        Assert.True(controller.Preview(Left, Warm).Success);
        Assert.True(controller.Preview(Left, Bright).Success);
        Assert.Empty(controller.KeptSettings());
        var writes = backend.Writes.Count;

        Assert.True(controller.Keep()?.Success);
        Assert.Equal(Bright, controller.KeptSettings()[Left.Id]);
        Assert.Equal(writes, backend.Writes.Count);
    }

    [Theory]
    [InlineData(4.5, false)]
    [InlineData(4.5, true)]
    [InlineData(6, false)]
    public void RejectedGammaFallsBackToTheHighestVerifiedSliderStep(double requested, bool alreadyPreviewed)
    {
        var controller = Controller();
        var limit = ColorSettings.Neutral.With(ColorChannel.All, Adjustment.Gamma, 4.45);
        var limitRamp = ColorCurve.Compose(Baseline, limit);
        backend.Reject = (display, ramp) => display.Id == Left.Id && ramp[16] > limitRamp[16];
        if (alreadyPreviewed) Assert.True(controller.Preview(Left, limit).Success);

        var result = controller.Preview(Left, ColorSettings.Neutral.With(ColorChannel.All, Adjustment.Gamma, requested));

        Assert.True(result.Success);
        Assert.Equal(limit, result.PreviewColor);
        Assert.Equal(limitRamp, backend.Read(Left));
        Assert.Equal(Baseline, backend.Read(Right));
        Assert.True(controller.Keep()?.Success);
        Assert.Equal(limit, controller.KeptSettings()[Left.Id]);
    }

    [Fact]
    public void DriverRejectionRetainsAnAcceptableLiveColorForOtherControls()
    {
        var controller = Controller();
        Assert.True(controller.Preview(Left, Warm).Success);
        backend.Reject = (_, _) => true;

        var result = controller.Preview(Left, Warm.With(ColorChannel.All, Adjustment.Brightness, 3));

        Assert.False(result.Success);
        Assert.Equal(Warm, result.PreviewColor);
        Assert.True(controller.Keep()?.Success);
        Assert.Equal(Warm, controller.KeptSettings()[Left.Id]);
    }

    [Fact]
    public void RestoringDefaultsCancelsLiveEditsAndRestoresBothDisplays()
    {
        var controller = Controller();
        var preset = new Preset(Guid.NewGuid(), "Custom",
            [new(Left.Id, Left.Name, Warm), new(Right.Id, Right.Name, Bright)]);
        Assert.All(controller.Apply(preset), result => Assert.True(result.Success));
        Assert.True(controller.Preview(Left, Bright).Success);

        var results = controller.Restore();

        Assert.Equal(2, results.Count);
        Assert.All(results, result => Assert.True(result.Success));
        Assert.Equal(Baseline, backend.Read(Left));
        Assert.Equal(Baseline, backend.Read(Right));
        Assert.Empty(controller.KeptSettings());
        Assert.Empty(journal!.Ramps);
    }

    [Fact]
    public void LiveEditStopsWhenAnotherProcessChangesTheRamp()
    {
        var controller = Controller();
        Assert.True(controller.Preview(Left, Warm).Success);
        var external = ColorCurve.Compose(Baseline, Bright);
        backend.Write(Left, external);

        Assert.False(controller.Preview(Left, ColorSettings.Neutral).Success);
        Assert.Null(controller.Revert());
        Assert.Equal(external, backend.Read(Left));
        Assert.Empty(journal!.Ramps);
    }

    [Fact]
    public void VibrancePreviewKeepRevertAndRestorePreservesExactOriginalDriverLevel()
    {
        backend.SetRawVibrance(Left.Id, 141);
        var controller = Controller();
        Assert.Equal(71, controller.CurrentVibrances()[Left.Id]);

        var vivid = ColorSettings.Neutral.WithVibrance(85);
        Assert.True(controller.Preview(Left, vivid).Success);
        Assert.Equal(170, backend.ReadVibrance(Left));
        Assert.Equal(0, backend.ReadVibrance(Right));
        Assert.Empty(backend.Writes);

        Assert.True(controller.Keep()?.Success);
        Assert.Equal(vivid, controller.KeptSettings()[Left.Id]);

        Assert.True(controller.Preview(Left, ColorSettings.Neutral.WithVibrance(25)).Success);
        Assert.Equal(50, backend.ReadVibrance(Left));

        Assert.True(controller.Revert()?.Success);
        Assert.Equal(170, backend.ReadVibrance(Left));

        Assert.True(Assert.Single(controller.Restore()).Success);
        Assert.Equal(141, backend.ReadVibrance(Left));
        Assert.Empty(controller.KeptSettings());
        Assert.Null(journal!.Vibrances);
    }

    [Fact]
    public void LegacySettingsWithoutVibranceDoNotTouchDriverSaturation()
    {
        backend.SetRawVibrance(Left.Id, 140);
        var controller = Controller();
        Assert.True(controller.Preview(Left, Warm).Success);
        Assert.True(controller.Keep()?.Success);
        Assert.Equal(140, backend.ReadVibrance(Left));
        Assert.Empty(backend.VibranceWrites);
    }

    [Fact]
    public void PresetWithVibranceAppliesIndependentlyAcrossDifferentVendorRanges()
    {
        var controller = Controller();
        var leftColor = Bright.WithVibrance(75);
        var rightColor = Warm.WithVibrance(25);
        var results = controller.Apply(new(Guid.NewGuid(), "Gaming",
            [new(Left.Id, Left.Name, leftColor), new(Right.Id, Right.Name, rightColor)]));

        Assert.All(results, result => Assert.True(result.Success));
        Assert.Equal(150, backend.ReadVibrance(Left));
        Assert.Equal(-50, backend.ReadVibrance(Right));
        Assert.Equal(ColorCurve.Compose(Baseline, leftColor), backend.Read(Left));
        Assert.Equal(ColorCurve.Compose(Baseline, rightColor), backend.Read(Right));
    }

    [Fact]
    public void VibranceWriteRejectionRollsBackAnyRampChange()
    {
        backend.IgnoreVibranceWrites = true;
        var controller = Controller();
        var result = controller.Preview(Left, Bright.WithVibrance(80));
        Assert.False(result.Success);
        Assert.Equal(Baseline, backend.Read(Left));
        Assert.Equal(100, backend.ReadVibrance(Left));
        Assert.Empty(journal!.Ramps);
        Assert.Null(journal.Vibrances);
    }

    [Fact]
    public void UnexpectedSharedVibranceRollsBackAndDisablesVibranceWithoutBreakingRamps()
    {
        backend.Displays = [Left, Right with { Vibrance = AmdRange }];
        backend.SetRawVibrance(Right.Id, 100);
        backend.ShareVibrance = true;
        var controller = Controller();
        var result = controller.Preview(Left, ColorSettings.Neutral.WithVibrance(80));
        Assert.False(result.Success);
        Assert.Contains("changed another display", result.Message);
        Assert.Equal(100, backend.ReadVibrance(Left));
        Assert.Equal(100, backend.ReadVibrance(Right with { Vibrance = AmdRange }));
        Assert.All(controller.Discover(), display =>
        {
            Assert.True(display.CanAdjust);
            Assert.False(display.CanAdjustVibrance);
        });
        Assert.True(controller.Preview(Left, Warm).Success);
    }

    [Fact]
    public void ExternalVibranceChangeIsPreservedOnRestoreAndRecovery()
    {
        var controller = Controller();
        Assert.True(controller.Preview(Left, ColorSettings.Neutral.WithVibrance(80)).Success);
        Assert.True(controller.Keep()?.Success);
        backend.SetRawVibrance(Left.Id, 190);

        var result = Assert.Single(controller.Restore());
        Assert.False(result.Success);
        Assert.Equal(190, backend.ReadVibrance(Left));
        Assert.Null(journal!.Vibrances);

        backend.SetRawVibrance(Left.Id, 160);
        var recovered = Assert.Single(Controller().Recover(new(1, [], [new(Left.Id, 100, 100, 160)])));
        Assert.True(recovered.Success);
        Assert.Equal(100, backend.ReadVibrance(Left));
    }

    [Fact]
    public void UnsupportedVibranceDisplayFailsCleanlyWhenVibranceIsRequested()
    {
        var noVib = Left with { Vibrance = null };
        backend.Displays = [noVib, Right];
        var result = Controller().Preview(noVib, ColorSettings.Neutral.WithVibrance(75));
        Assert.False(result.Success);
        Assert.Contains("digital vibrance", result.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(backend.Writes);
        Assert.Empty(backend.VibranceWrites);
    }

    private sealed class FakeDisplay : IDisplayBackend
    {
        private readonly Dictionary<string, ushort[]> ramps = new() { [Left.Id] = Baseline, [Right.Id] = Baseline };
        private readonly Dictionary<string, int> vibrances = new() { [Left.Id] = 100, [Right.Id] = 0 };
        public DisplayInfo[] Displays { get; set; } = [Left, Right];
        public List<string> Writes { get; } = [];
        public List<string> VibranceWrites { get; } = [];
        public bool IgnoreWrites { get; set; }
        public bool IgnoreVibranceWrites { get; set; }
        public bool ShareRamp { get; set; }
        public bool ShareVibrance { get; set; }
        public Func<DisplayInfo, ushort[], bool>? Reject { get; set; }

        public void SetRawVibrance(string id, int value) => vibrances[id] = value;

        public IReadOnlyList<DisplayInfo> Discover() => Displays;
        public ushort[] Read(DisplayInfo display) => ramps[display.Id].ToArray();
        public bool Write(DisplayInfo display, ushort[] ramp)
        {
            Writes.Add(display.Id);
            if (IgnoreWrites || Reject?.Invoke(display, ramp) == true) return true;
            ramps[display.Id] = ramp.ToArray();
            if (ShareRamp)
                foreach (var peer in Displays) ramps[peer.Id] = ramp.ToArray();
            return true;
        }

        public int? ReadVibrance(DisplayInfo display) =>
            display.CanAdjustVibrance && vibrances.TryGetValue(display.Id, out var value) ? value : null;

        public bool WriteVibrance(DisplayInfo display, int level)
        {
            VibranceWrites.Add(display.Id);
            if (IgnoreVibranceWrites) return true;
            vibrances[display.Id] = level;
            if (ShareVibrance)
                foreach (var peer in Displays) vibrances[peer.Id] = level;
            return true;
        }
    }
}
