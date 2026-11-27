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
}
