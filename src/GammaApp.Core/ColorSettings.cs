using System.Text.Json.Serialization;

namespace GammaApp.Core;

public enum ColorChannel { All, Red, Green, Blue }
public enum Adjustment { Brightness, Contrast, Gamma }

public sealed record ChannelSettings(int Brightness = 0, int Contrast = 0, double Gamma = 1)
{
    public double Get(Adjustment adjustment) => adjustment switch
    {
        Adjustment.Brightness => Brightness,
        Adjustment.Contrast => Contrast,
        _ => Gamma
    };

    public ChannelSettings With(Adjustment adjustment, double value) => adjustment switch
    {
        Adjustment.Brightness => this with { Brightness = (int)value },
        Adjustment.Contrast => this with { Contrast = (int)value },
        _ => this with { Gamma = value }
    };

    [JsonIgnore] public bool IsValid => Brightness is >= -125 and <= 125 &&
        Contrast is >= -82 and <= 82 && Gamma is >= 0.5 and <= 6;
}

public sealed record ColorSettings(ChannelSettings Red, ChannelSettings Green, ChannelSettings Blue)
{
    public static ColorSettings Neutral { get; } = new(new(), new(), new());

    public double? Get(ColorChannel channel, Adjustment adjustment)
    {
        var red = Red.Get(adjustment);
        var green = Green.Get(adjustment);
        var blue = Blue.Get(adjustment);
        return channel switch
        {
            ColorChannel.Red => red,
            ColorChannel.Green => green,
            ColorChannel.Blue => blue,
            _ => red == green && red == blue ? red : null
        };
    }

    public ColorSettings With(ColorChannel channel, Adjustment adjustment, double value) => new(
        channel is ColorChannel.All or ColorChannel.Red ? Red.With(adjustment, value) : Red,
        channel is ColorChannel.All or ColorChannel.Green ? Green.With(adjustment, value) : Green,
        channel is ColorChannel.All or ColorChannel.Blue ? Blue.With(adjustment, value) : Blue);

    [JsonIgnore] public bool IsValid => Red?.IsValid == true && Green?.IsValid == true && Blue?.IsValid == true;
}

public static class ColorCurve
{
    public const int Samples = 256;
    public const int RampLength = 3 * Samples;

    public static double Transform(double input, ChannelSettings settings)
    {
        var contrast = 259.0 * (settings.Contrast + 255) / (255 * (259 - settings.Contrast));
        var adjusted = (input - 0.5) * contrast + 0.5 + settings.Brightness / 255.0;
        return Math.Pow(Math.Clamp(adjusted, 0, 1), 1 / settings.Gamma);
    }

    public static ushort[] Compose(ushort[] baseline, ColorSettings settings)
    {
        ArgumentNullException.ThrowIfNull(baseline);
        if (baseline.Length != RampLength || !settings.IsValid)
            throw new ArgumentException("Invalid color ramp or settings.");

        var result = new ushort[RampLength];
        ChannelSettings[] channels = [settings.Red, settings.Green, settings.Blue];
        for (var channel = 0; channel < channels.Length; channel++)
        {
            var offset = channel * Samples;
            for (var i = 0; i < Samples; i++)
            {
                var position = Transform(i / 255.0, channels[channel]) * 255;
                var lower = (int)position;
                var upper = Math.Min(lower + 1, Samples - 1);
                var sample = baseline[offset + lower];
                result[offset + i] = (ushort)Math.Round(
                    sample + (baseline[offset + upper] - sample) * (position - lower));
            }
        }
        return result;
    }
}
