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

public sealed record VibranceRange(int Min, int Default, int Max, int Step = 1)
{
    [JsonIgnore] public bool IsValid => Min <= Default && Default <= Max && Min < Max && Step > 0;
}

public sealed record ColorSettings(ChannelSettings Red, ChannelSettings Green, ChannelSettings Blue, int? Vibrance = null)
{
    public const int MinVibrance = 0;
    public const int DefaultVibrance = 50;
    public const int MaxVibrance = 100;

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
        channel is ColorChannel.All or ColorChannel.Blue ? Blue.With(adjustment, value) : Blue,
        Vibrance);

    public ColorSettings WithVibrance(int? vibrance) => this with { Vibrance = vibrance };

    [JsonIgnore] public bool IsValid => Red?.IsValid == true && Green?.IsValid == true && Blue?.IsValid == true &&
        Vibrance is null or (>= MinVibrance and <= MaxVibrance);
}

public static class VibranceScale
{
    public static int ToDriver(int level, VibranceRange range)
    {
        ArgumentNullException.ThrowIfNull(range);
        if (!range.IsValid || level is < ColorSettings.MinVibrance or > ColorSettings.MaxVibrance)
            throw new ArgumentException("Invalid vibrance level or range.");

        double raw;
        if (level == ColorSettings.DefaultVibrance)
            raw = range.Default;
        else if (level < ColorSettings.DefaultVibrance)
            raw = range.Default - (ColorSettings.DefaultVibrance - level) /
                (double)(ColorSettings.DefaultVibrance - ColorSettings.MinVibrance) * (range.Default - range.Min);
        else
            raw = range.Default + (level - ColorSettings.DefaultVibrance) /
                (double)(ColorSettings.MaxVibrance - ColorSettings.DefaultVibrance) * (range.Max - range.Default);

        var stepped = range.Min + Math.Round((raw - range.Min) / range.Step, MidpointRounding.AwayFromZero) * range.Step;
        return Math.Clamp((int)stepped, range.Min, range.Max);
    }

    public static int FromDriver(int raw, VibranceRange range)
    {
        ArgumentNullException.ThrowIfNull(range);
        if (!range.IsValid) throw new ArgumentException("Invalid vibrance range.");

        raw = Math.Clamp(raw, range.Min, range.Max);
        if (raw == range.Default) return ColorSettings.DefaultVibrance;
        if (raw < range.Default)
        {
            var span = range.Default - range.Min;
            if (span == 0) return ColorSettings.DefaultVibrance;
            var scaled = ColorSettings.DefaultVibrance - (range.Default - raw) / (double)span *
                (ColorSettings.DefaultVibrance - ColorSettings.MinVibrance);
            return Math.Clamp((int)Math.Round(scaled, MidpointRounding.AwayFromZero),
                ColorSettings.MinVibrance, ColorSettings.DefaultVibrance);
        }
        else
        {
            var span = range.Max - range.Default;
            if (span == 0) return ColorSettings.DefaultVibrance;
            var scaled = ColorSettings.DefaultVibrance + (raw - range.Default) / (double)span *
                (ColorSettings.MaxVibrance - ColorSettings.DefaultVibrance);
            return Math.Clamp((int)Math.Round(scaled, MidpointRounding.AwayFromZero),
                ColorSettings.DefaultVibrance, ColorSettings.MaxVibrance);
        }
    }

    public static bool MatchesDriverPrecision(int actual, int requested, VibranceRange range) =>
        range.IsValid && actual >= range.Min && actual <= range.Max && Math.Abs(actual - requested) <= range.Step;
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
