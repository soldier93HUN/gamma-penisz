using GammaApp.Core;
using System.Runtime.InteropServices;

namespace GammaApp;

internal sealed class DisplayBackend : IDisplayBackend
{
    private const uint OnlyActivePaths = 2;
    private const int InsufficientBuffer = 122;
    private const int SourceNameRequest = 1;
    private const int TargetNameRequest = 2;
    private const int ColorInfoRequest = 15;

    public IReadOnlyList<DisplayInfo> Discover() => Discover(probeRamps: true);

    private static IReadOnlyList<DisplayInfo> Discover(bool probeRamps)
    {
        for (var attempt = 0; attempt < 4; attempt++)
        {
            var status = GetDisplayConfigBufferSizes(OnlyActivePaths, out var pathCount, out var modeCount);
            if (status != 0) return [];
            var paths = new PathInfo[pathCount];
            var modes = new ModeInfo[modeCount];
            status = QueryDisplayConfig(OnlyActivePaths, ref pathCount, paths, ref modeCount, modes, IntPtr.Zero);
            if (status == InsufficientBuffer) continue;
            if (status != 0) return [];
            var active = paths.Take((int)pathCount).ToArray();
            return active.Select(path => Describe(path, modes, modeCount, probeRamps,
                active.Count(other => other.Source.Adapter == path.Source.Adapter && other.Source.Id == path.Source.Id) > 1))
                .DistinctBy(display => display.Id, StringComparer.OrdinalIgnoreCase).ToArray();
        }
        return [];
    }

    public ushort[]? Read(DisplayInfo display)
    {
        var resolved = Resolve(display);
        return resolved is { CanAdjust: true } ? ReadRaw(resolved) : null;
    }

    private static ushort[]? ReadRaw(DisplayInfo display)
    {
        if (!display.CanAdjust) return null;
        var dc = CreateDC(display.Source, display.Source, null, IntPtr.Zero);
        if (dc == IntPtr.Zero) return null;
        try
        {
            var data = new ushort[ColorCurve.RampLength];
            return GetDeviceGammaRamp(dc, data) ? data : null;
        }
        finally { DeleteDC(dc); }
    }

    public bool Write(DisplayInfo display, ushort[] ramp)
    {
        var resolved = Resolve(display);
        if (resolved is not { CanAdjust: true }) return false;
        var dc = CreateDC(resolved.Source, resolved.Source, null, IntPtr.Zero);
        if (dc == IntPtr.Zero) return false;
        try { return SetDeviceGammaRamp(dc, ramp); }
        finally { DeleteDC(dc); }
    }

    private static DisplayInfo? Resolve(DisplayInfo display) => Discover(probeRamps: false).FirstOrDefault(candidate =>
        StringComparer.OrdinalIgnoreCase.Equals(candidate.Id, display.Id) && candidate.Source == display.Source);

    private static DisplayInfo Describe(PathInfo path, ModeInfo[] modes, uint modeCount, bool probeRamps, bool mirrored)
    {
        var source = new SourceName { Header = Header.For<SourceName>(SourceNameRequest, path.Source.Adapter, path.Source.Id) };
        var hasSource = GetSourceName(ref source) == 0 && !string.IsNullOrEmpty(source.Name);
        var target = new TargetName { Header = Header.For<TargetName>(TargetNameRequest, path.Target.Adapter, path.Target.Id) };
        var hasTarget = GetTargetName(ref target) == 0 && !string.IsNullOrEmpty(target.DevicePath);
        var color = new ColorInfo { Header = Header.For<ColorInfo>(ColorInfoRequest, path.Target.Adapter, path.Target.Id) };
        var hasColor = GetColorInfo(ref color) == 0;
        var mode = path.Source.ModeIndex < modeCount ? modes[path.Source.ModeIndex] : default;
        var id = hasTarget ? target.DevicePath : $"unavailable:{path.Target.Adapter}:{path.Target.Id}";
        var name = !string.IsNullOrWhiteSpace(target.FriendlyName) ? target.FriendlyName :
            hasSource ? source.Name.Replace(@"\\.\DISPLAY", "Display ") : "Display";
        var reason = GetSystemMetrics(0x1000) != 0 ? "Remote desktop session" :
            !hasSource || !hasTarget || !path.Target.Available || mode.Type != 1 ? "Display identity or desktop mode unavailable" :
            mirrored ? "Mirrored display" :
            !hasColor ? "Display color mode unavailable" :
            color.ActiveMode == 2 ? "HDR is active" :
            color.ActiveMode != 0 || (color.Flags & 2) != 0 ? "Advanced Color is active" : null;
        var info = new DisplayInfo(id, name, source.Name ?? "", mode.X, mode.Y, (int)mode.Width, (int)mode.Height, reason);
        return probeRamps && info.CanAdjust && ReadRaw(info) is null
            ? info with { Unavailable = "The graphics driver does not expose a gamma ramp" }
            : info;
    }

    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct AdapterId(uint Low, int High);

    [StructLayout(LayoutKind.Sequential)]
    private struct SourcePath
    {
        public AdapterId Adapter;
        public uint Id, ModeIndex, Status;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct TargetPath
    {
        public AdapterId Adapter;
        public uint Id, ModeIndex, Technology, Rotation, Scaling, RefreshNumerator, RefreshDenominator, ScanLineOrdering;
        [MarshalAs(UnmanagedType.Bool)] public bool Available;
        public uint Status;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PathInfo
    {
        public SourcePath Source;
        public TargetPath Target;
        public uint Flags;
    }

    // The native union occupies 48 bytes. These fields are its DISPLAYCONFIG_SOURCE_MODE member.
    [StructLayout(LayoutKind.Explicit, Size = 64)]
    private struct ModeInfo
    {
        [FieldOffset(0)] public uint Type;
        [FieldOffset(16)] public uint Width;
        [FieldOffset(20)] public uint Height;
        [FieldOffset(28)] public int X;
        [FieldOffset(32)] public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Header
    {
        public int Type;
        public uint Size;
        public AdapterId Adapter;
        public uint Id;

        public static Header For<T>(int type, AdapterId adapter, uint id) where T : struct =>
            new() { Type = type, Size = (uint)Marshal.SizeOf<T>(), Adapter = adapter, Id = id };
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct SourceName
    {
        public Header Header;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string Name;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct TargetName
    {
        public Header Header;
        public uint Flags, Technology;
        public ushort EdidManufacturer, EdidProduct;
        public uint ConnectorInstance;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string FriendlyName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string DevicePath;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ColorInfo
    {
        public Header Header;
        public uint Flags, Encoding, BitsPerColor, ActiveMode;
    }

    [DllImport("user32.dll")] private static extern int GetDisplayConfigBufferSizes(uint flags, out uint paths, out uint modes);
    [DllImport("user32.dll")] private static extern int QueryDisplayConfig(uint flags, ref uint pathCount,
        [Out] PathInfo[] paths, ref uint modeCount, [Out] ModeInfo[] modes, IntPtr topology);
    [DllImport("user32.dll", EntryPoint = "DisplayConfigGetDeviceInfo")] private static extern int GetSourceName(ref SourceName name);
    [DllImport("user32.dll", EntryPoint = "DisplayConfigGetDeviceInfo")] private static extern int GetTargetName(ref TargetName name);
    [DllImport("user32.dll", EntryPoint = "DisplayConfigGetDeviceInfo")] private static extern int GetColorInfo(ref ColorInfo info);
    [DllImport("user32.dll")] private static extern int GetSystemMetrics(int index);
    [DllImport("gdi32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr CreateDC(string driver, string device, string? output, IntPtr initialization);
    [DllImport("gdi32.dll")] private static extern bool DeleteDC(IntPtr dc);
    [DllImport("gdi32.dll")] private static extern bool GetDeviceGammaRamp(IntPtr dc, [Out] ushort[] ramp);
    [DllImport("gdi32.dll")] private static extern bool SetDeviceGammaRamp(IntPtr dc, ushort[] ramp);
}
