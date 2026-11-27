using GammaApp.Core;

namespace GammaApp.Tests;

public sealed class ColorCurveTests
{
    [Fact]
    public void NeutralSettingsPreserveEverySampleOfAnExistingCalibration()
    {
        var baseline = Enumerable.Range(0, ColorCurve.RampLength)
            .Select(index => (ushort)((index * 71) % ushort.MaxValue)).ToArray();
        Assert.Equal(baseline, ColorCurve.Compose(baseline, ColorSettings.Neutral));
    }

    [Theory]
    [InlineData(-125, -82, 0.5)]
    [InlineData(125, 82, 6)]
    [InlineData(-125, 82, 6)]
    [InlineData(125, -82, 0.5)]
    public void ExtremeSettingsStayBoundedAndMonotonic(int brightness, int contrast, double gamma)
    {
        var settings = new ChannelSettings(brightness, contrast, gamma);
        var samples = Enumerable.Range(0, 256).Select(index => ColorCurve.Transform(index / 255.0, settings)).ToArray();
        Assert.All(samples, sample => Assert.InRange(sample, 0, 1));
        Assert.Equal(samples.Order(), samples);
    }

    [Fact]
    public void EditsToOneChannelAndEditsToAllChannelsAreIndependent()
    {
        var color = ColorSettings.Neutral.With(ColorChannel.Red, Adjustment.Gamma, 1.5)
            .With(ColorChannel.All, Adjustment.Contrast, 5);
        Assert.Null(color.Get(ColorChannel.All, Adjustment.Gamma));
        Assert.Equal(1.5, color.Get(ColorChannel.Red, Adjustment.Gamma));
        Assert.Equal(1, color.Get(ColorChannel.Green, Adjustment.Gamma));
        Assert.Equal(5, color.Get(ColorChannel.All, Adjustment.Contrast));
    }

    [Theory]
    [InlineData(0, 0, 100, 200, 1, 0)]
    [InlineData(50, 0, 100, 200, 1, 100)]
    [InlineData(70, 0, 100, 200, 1, 140)]
    [InlineData(100, 0, 100, 200, 1, 200)]
    [InlineData(0, 0, 50, 100, 1, 0)]
    [InlineData(50, 0, 50, 100, 1, 50)]
    [InlineData(100, 0, 50, 100, 1, 100)]
    [InlineData(0, -100, 0, 100, 1, -100)]
    [InlineData(50, -100, 0, 100, 1, 0)]
    [InlineData(75, -100, 0, 100, 1, 50)]
    [InlineData(100, -100, 0, 100, 1, 100)]
    [InlineData(25, 0, 0, 63, 1, 0)]
    [InlineData(50, 0, 0, 63, 1, 0)]
    [InlineData(100, 0, 0, 63, 1, 63)]
    [InlineData(75, 0, 100, 200, 5, 150)]
    public void VibranceScaleMapsAcrossVendorDriverRanges(int level, int min, int def, int max, int step, int expectedDriver)
    {
        var range = new VibranceRange(min, def, max, step);
        Assert.True(range.IsValid);
        var driver = VibranceScale.ToDriver(level, range);
        Assert.Equal(expectedDriver, driver);
        if (min < def || level >= ColorSettings.DefaultVibrance)
            Assert.Equal(level, VibranceScale.FromDriver(driver, range));
    }

    [Fact]
    public void VibranceValidationAndChannelImmutability()
    {
        var color = ColorSettings.Neutral.WithVibrance(80).With(ColorChannel.Red, Adjustment.Brightness, 10);
        Assert.True(color.IsValid);
        Assert.Equal(80, color.Vibrance);
        Assert.Equal(10, color.Red.Brightness);

        Assert.True(ColorSettings.Neutral.WithVibrance(0).IsValid);
        Assert.True(ColorSettings.Neutral.WithVibrance(100).IsValid);
        Assert.False(ColorSettings.Neutral.WithVibrance(-1).IsValid);
        Assert.False(ColorSettings.Neutral.WithVibrance(101).IsValid);
        Assert.False(new VibranceRange(100, 50, 200).IsValid);
        Assert.False(new VibranceRange(0, 100, 200, 0).IsValid);
    }
}
