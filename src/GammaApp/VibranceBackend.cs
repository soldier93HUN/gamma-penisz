using GammaApp.Core;
using System.Runtime.InteropServices;
using System.Text;

namespace GammaApp;

internal sealed class VibranceBackend : IDisposable
{
    private readonly object gate = new();
    private readonly NvApiVibrance nvapi = new();
    private readonly AdlxVibrance adlx = new();
    private readonly Adl2Vibrance adl2 = new();
    private bool disposed;

    public VibranceRange? GetRange(DisplayInfo display)
    {
        lock (gate)
        {
            if (disposed || !display.CanAdjust) return null;
            return nvapi.GetRange(display) ?? adlx.GetRange(display) ?? adl2.GetRange(display);
        }
    }

    public int? Read(DisplayInfo display)
    {
        lock (gate)
        {
            if (disposed || !display.CanAdjust) return null;
            return nvapi.Read(display) ?? adlx.Read(display) ?? adl2.Read(display);
        }
    }

    public bool Write(DisplayInfo display, int level)
    {
        lock (gate)
        {
            if (disposed || !display.CanAdjust) return false;
            if (nvapi.Handles(display)) return nvapi.Write(display, level);
            if (adlx.Handles(display)) return adlx.Write(display, level);
            if (adl2.Handles(display)) return adl2.Write(display, level);
            return false;
        }
    }

    public void Dispose()
    {
        lock (gate)
        {
            if (disposed) return;
            disposed = true;
            nvapi.Dispose();
            adlx.Dispose();
            adl2.Dispose();
        }
    }

    private sealed unsafe class NvApiVibrance : IDisposable
    {
        private const int NvApiOk = 0;
        private const uint IdInitialize = 0x0150E828;
        private const uint IdUnload = 0xD22BDD7E;
        private const uint IdGetAssociatedDisplayHandle = 0x35C29134;
        private const uint IdGetAssociatedDisplayOutputId = 0xD995937E;
        private const uint IdGetDvcInfoEx = 0x0E45002D;
        private const uint IdSetDvcLevelEx = 0x4A82C2B1;

        private bool initialized;
        private bool available;
        private IntPtr library;
        private delegate* unmanaged[Cdecl]<int> unload;
        private delegate* unmanaged[Cdecl]<byte*, IntPtr*, int> getDisplayHandle;
        private delegate* unmanaged[Cdecl]<IntPtr, uint*, int> getOutputId;
        private delegate* unmanaged[Cdecl]<IntPtr, uint, NvDisplayDvcInfoEx*, int> getDvcInfoEx;
        private delegate* unmanaged[Cdecl]<IntPtr, uint, NvDisplayDvcInfoEx*, int> setDvcLevelEx;

        private bool EnsureInitialized()
        {
            if (initialized) return available;
            initialized = true;
            if (!NativeLibrary.TryLoad("nvapi64.dll", out library)) return false;
            if (!NativeLibrary.TryGetExport(library, "nvapi_QueryInterface", out var queryPtr))
            {
                NativeLibrary.Free(library);
                library = IntPtr.Zero;
                return false;
            }
            var query = (delegate* unmanaged[Cdecl]<uint, IntPtr>)queryPtr;
            var init = (delegate* unmanaged[Cdecl]<int>)query(IdInitialize);
            unload = (delegate* unmanaged[Cdecl]<int>)query(IdUnload);
            getDisplayHandle = (delegate* unmanaged[Cdecl]<byte*, IntPtr*, int>)query(IdGetAssociatedDisplayHandle);
            getOutputId = (delegate* unmanaged[Cdecl]<IntPtr, uint*, int>)query(IdGetAssociatedDisplayOutputId);
            getDvcInfoEx = (delegate* unmanaged[Cdecl]<IntPtr, uint, NvDisplayDvcInfoEx*, int>)query(IdGetDvcInfoEx);
            setDvcLevelEx = (delegate* unmanaged[Cdecl]<IntPtr, uint, NvDisplayDvcInfoEx*, int>)query(IdSetDvcLevelEx);

            if (init is null || getDisplayHandle is null || getDvcInfoEx is null || setDvcLevelEx is null || init() != NvApiOk)
            {
                NativeLibrary.Free(library);
                library = IntPtr.Zero;
                return false;
            }
            available = true;
            return true;
        }

        private bool TryResolve(DisplayInfo display, out IntPtr handle, out uint outputId, out NvDisplayDvcInfoEx info)
        {
            handle = IntPtr.Zero;
            outputId = 0;
            info = default;
            if (!EnsureInitialized() || string.IsNullOrEmpty(display.Source)) return false;

            IntPtr localHandle = IntPtr.Zero;
            var nameBytes = Encoding.ASCII.GetBytes(display.Source + "\0");
            fixed (byte* pName = nameBytes)
            {
                if (getDisplayHandle(pName, &localHandle) != NvApiOk || localHandle == IntPtr.Zero)
                    return false;
            }
            handle = localHandle;

            if (getOutputId is not null)
            {
                uint resolvedOut = 0;
                if (getOutputId(handle, &resolvedOut) == NvApiOk)
                    outputId = resolvedOut;
            }

            NvDisplayDvcInfoEx localInfo = new() { Version = (uint)sizeof(NvDisplayDvcInfoEx) | 0x10000u };
            if (getDvcInfoEx(handle, outputId, &localInfo) == NvApiOk)
            {
                info = localInfo;
                return true;
            }
            if (outputId != 0)
            {
                outputId = 0;
                localInfo = new() { Version = (uint)sizeof(NvDisplayDvcInfoEx) | 0x10000u };
                if (getDvcInfoEx(handle, 0, &localInfo) == NvApiOk)
                {
                    info = localInfo;
                    return true;
                }
            }
            return false;
        }

        public bool Handles(DisplayInfo display) => TryResolve(display, out _, out _, out _);

        public VibranceRange? GetRange(DisplayInfo display)
        {
            if (!TryResolve(display, out _, out _, out var info)) return null;
            var range = new VibranceRange(info.MinLevel, info.DefaultLevel, info.MaxLevel, 1);
            return range.IsValid ? range : null;
        }

        public int? Read(DisplayInfo display) =>
            TryResolve(display, out _, out _, out var info) ? info.CurrentLevel : null;

        public bool Write(DisplayInfo display, int level)
        {
            if (!TryResolve(display, out var handle, out var outputId, out var info)) return false;
            info.CurrentLevel = Math.Clamp(level, info.MinLevel, info.MaxLevel);
            return setDvcLevelEx(handle, outputId, &info) == NvApiOk;
        }

        public void Dispose()
        {
            if (available && unload is not null) unload();
            available = false;
            if (library != IntPtr.Zero)
            {
                NativeLibrary.Free(library);
                library = IntPtr.Zero;
            }
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct NvDisplayDvcInfoEx
        {
            public uint Version;
            public int CurrentLevel;
            public int MinLevel;
            public int MaxLevel;
            public int DefaultLevel;
        }
    }

    private sealed unsafe class AdlxVibrance : IDisposable
    {
        private const int AdlxOk = 0;
        private const int SysGetDisplaysServicesSlot = 3;
        private const int SysGetDesktopsServicesSlot = 4;
        private const int ListBeginSlot = 5;
        private const int ListEndSlot = 6;
        private const int ListTypedAtSlot = 11;
        private const int DesktopServicesGetDesktopsSlot = 4;
        private const int DesktopSizeSlot = 4;
        private const int DesktopTopLeftSlot = 5;
        private const int DesktopNumDisplaysSlot = 7;
        private const int DesktopGetDisplaysSlot = 8;
        private const int DisplayServicesGetCustomColorSlot = 16;
        private const int CustomColorIsSaturationSupportedSlot = 7;
        private const int CustomColorGetSaturationRangeSlot = 8;
        private const int CustomColorGetSaturationSlot = 9;
        private const int CustomColorSetSaturationSlot = 10;

        private bool initialized;
        private bool available;
        private IntPtr library;
        private IntPtr system;
        private IntPtr displayServices;
        private IntPtr desktopServices;
        private IntPtr customColorIid;
        private delegate* unmanaged[Cdecl]<int> terminate;

        private bool EnsureInitialized()
        {
            if (initialized) return available;
            initialized = true;
            if (!NativeLibrary.TryLoad("amdadlx64.dll", out library)) return false;
            if (!NativeLibrary.TryGetExport(library, "ADLXQueryFullVersion", out var pVer) ||
                !NativeLibrary.TryGetExport(library, "ADLXInitialize", out var pInit) ||
                !NativeLibrary.TryGetExport(library, "ADLXTerminate", out var pTerm))
            {
                NativeLibrary.Free(library);
                library = IntPtr.Zero;
                return false;
            }

            var queryVer = (delegate* unmanaged[Cdecl]<ulong*, int>)pVer;
            var init = (delegate* unmanaged[Cdecl]<ulong, IntPtr*, int>)pInit;
            terminate = (delegate* unmanaged[Cdecl]<int>)pTerm;

            ulong version = 0;
            IntPtr localSystem = IntPtr.Zero;
            if (queryVer(&version) != AdlxOk || init(version, &localSystem) != AdlxOk || localSystem == IntPtr.Zero)
            {
                NativeLibrary.Free(library);
                library = IntPtr.Zero;
                return false;
            }
            system = localSystem;

            IntPtr* sysVtbl = *(IntPtr**)system;
            IntPtr dispSvc = IntPtr.Zero, deskSvc = IntPtr.Zero;
            if (((delegate* unmanaged[Stdcall]<IntPtr, IntPtr*, int>)sysVtbl[SysGetDisplaysServicesSlot])(system, &dispSvc) != AdlxOk ||
                ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr*, int>)sysVtbl[SysGetDesktopsServicesSlot])(system, &deskSvc) != AdlxOk ||
                dispSvc == IntPtr.Zero || deskSvc == IntPtr.Zero)
            {
                Release(dispSvc);
                Release(deskSvc);
                terminate();
                NativeLibrary.Free(library);
                library = IntPtr.Zero;
                system = IntPtr.Zero;
                return false;
            }

            displayServices = dispSvc;
            desktopServices = deskSvc;
            customColorIid = Marshal.StringToHGlobalUni("IADLXDisplayCustomColor");
            available = true;
            return true;
        }

        private IntPtr FindCustomColor(DisplayInfo display)
        {
            if (!EnsureInitialized()) return IntPtr.Zero;

            IntPtr* deskSvcVtbl = *(IntPtr**)desktopServices;
            IntPtr deskList = IntPtr.Zero;
            if (((delegate* unmanaged[Stdcall]<IntPtr, IntPtr*, int>)deskSvcVtbl[DesktopServicesGetDesktopsSlot])(desktopServices, &deskList) != AdlxOk ||
                deskList == IntPtr.Zero)
                return IntPtr.Zero;

            try
            {
                IntPtr* listVtbl = *(IntPtr**)deskList;
                var begin = ((delegate* unmanaged[Stdcall]<IntPtr, uint>)listVtbl[ListBeginSlot])(deskList);
                var end = ((delegate* unmanaged[Stdcall]<IntPtr, uint>)listVtbl[ListEndSlot])(deskList);
                var at = (delegate* unmanaged[Stdcall]<IntPtr, uint, IntPtr*, int>)listVtbl[ListTypedAtSlot];
                IntPtr* dispSvcVtbl = *(IntPtr**)displayServices;
                var getCustomColor = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr, IntPtr*, int>)dispSvcVtbl[DisplayServicesGetCustomColorSlot];

                for (var i = begin; i < end; i++)
                {
                    IntPtr desk = IntPtr.Zero;
                    if (at(deskList, i, &desk) != AdlxOk || desk == IntPtr.Zero) continue;
                    try
                    {
                        IntPtr* dVtbl = *(IntPtr**)desk;
                        int width = 0, height = 0;
                        uint count = 0;
                        AdlxPoint topLeft = default;
                        if (((delegate* unmanaged[Stdcall]<IntPtr, int*, int*, int>)dVtbl[DesktopSizeSlot])(desk, &width, &height) != AdlxOk ||
                            ((delegate* unmanaged[Stdcall]<IntPtr, AdlxPoint*, int>)dVtbl[DesktopTopLeftSlot])(desk, &topLeft) != AdlxOk ||
                            ((delegate* unmanaged[Stdcall]<IntPtr, uint*, int>)dVtbl[DesktopNumDisplaysSlot])(desk, &count) != AdlxOk)
                            continue;

                        if (count != 1 || topLeft.X != display.X || topLeft.Y != display.Y ||
                            width != display.Width || height != display.Height)
                            continue;

                        IntPtr dispList = IntPtr.Zero;
                        if (((delegate* unmanaged[Stdcall]<IntPtr, IntPtr*, int>)dVtbl[DesktopGetDisplaysSlot])(desk, &dispList) != AdlxOk ||
                            dispList == IntPtr.Zero)
                            continue;

                        try
                        {
                            IntPtr* dlVtbl = *(IntPtr**)dispList;
                            var dBegin = ((delegate* unmanaged[Stdcall]<IntPtr, uint>)dlVtbl[ListBeginSlot])(dispList);
                            var dEnd = ((delegate* unmanaged[Stdcall]<IntPtr, uint>)dlVtbl[ListEndSlot])(dispList);
                            if (dEnd <= dBegin) continue;

                            IntPtr disp = IntPtr.Zero;
                            if (((delegate* unmanaged[Stdcall]<IntPtr, uint, IntPtr*, int>)dlVtbl[ListTypedAtSlot])(dispList, dBegin, &disp) != AdlxOk ||
                                disp == IntPtr.Zero)
                                continue;

                            try
                            {
                                IntPtr rawColor = IntPtr.Zero;
                                if (getCustomColor(displayServices, disp, &rawColor) != AdlxOk || rawColor == IntPtr.Zero)
                                    continue;
                                try
                                {
                                    IntPtr* rawVtbl = *(IntPtr**)rawColor;
                                    IntPtr verified = IntPtr.Zero;
                                    if (((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, IntPtr*, int>)rawVtbl[2])(rawColor, customColorIid, &verified) == AdlxOk &&
                                        verified != IntPtr.Zero)
                                        return verified;
                                }
                                finally { Release(rawColor); }
                            }
                            finally { Release(disp); }
                        }
                        finally { Release(dispList); }
                    }
                    finally { Release(desk); }
                }
            }
            finally { Release(deskList); }

            return IntPtr.Zero;
        }

        public bool Handles(DisplayInfo display) => GetRange(display) is not null;

        public VibranceRange? GetRange(DisplayInfo display)
        {
            var color = FindCustomColor(display);
            if (color == IntPtr.Zero) return null;
            try
            {
                IntPtr* vtbl = *(IntPtr**)color;
                byte supported = 0;
                AdlxIntRange range = default;
                if (((delegate* unmanaged[Stdcall]<IntPtr, byte*, int>)vtbl[CustomColorIsSaturationSupportedSlot])(color, &supported) != AdlxOk ||
                    supported == 0 ||
                    ((delegate* unmanaged[Stdcall]<IntPtr, AdlxIntRange*, int>)vtbl[CustomColorGetSaturationRangeSlot])(color, &range) != AdlxOk)
                    return null;
                var result = new VibranceRange(range.Min, range.Min + (range.Max - range.Min) / 2, range.Max, Math.Max(1, range.Step));
                return result.IsValid ? result : null;
            }
            finally { Release(color); }
        }

        public int? Read(DisplayInfo display)
        {
            var color = FindCustomColor(display);
            if (color == IntPtr.Zero) return null;
            try
            {
                IntPtr* vtbl = *(IntPtr**)color;
                byte supported = 0;
                int current = 0;
                if (((delegate* unmanaged[Stdcall]<IntPtr, byte*, int>)vtbl[CustomColorIsSaturationSupportedSlot])(color, &supported) != AdlxOk ||
                    supported == 0 ||
                    ((delegate* unmanaged[Stdcall]<IntPtr, int*, int>)vtbl[CustomColorGetSaturationSlot])(color, &current) != AdlxOk)
                    return null;
                return current;
            }
            finally { Release(color); }
        }

        public bool Write(DisplayInfo display, int level)
        {
            var color = FindCustomColor(display);
            if (color == IntPtr.Zero) return false;
            try
            {
                IntPtr* vtbl = *(IntPtr**)color;
                byte supported = 0;
                AdlxIntRange range = default;
                if (((delegate* unmanaged[Stdcall]<IntPtr, byte*, int>)vtbl[CustomColorIsSaturationSupportedSlot])(color, &supported) != AdlxOk ||
                    supported == 0 ||
                    ((delegate* unmanaged[Stdcall]<IntPtr, AdlxIntRange*, int>)vtbl[CustomColorGetSaturationRangeSlot])(color, &range) != AdlxOk)
                    return false;
                var clamped = Math.Clamp(level, range.Min, range.Max);
                return ((delegate* unmanaged[Stdcall]<IntPtr, int, int>)vtbl[CustomColorSetSaturationSlot])(color, clamped) == AdlxOk;
            }
            finally { Release(color); }
        }

        private static void Release(IntPtr iface)
        {
            if (iface == IntPtr.Zero) return;
            IntPtr* vtbl = *(IntPtr**)iface;
            ((delegate* unmanaged[Stdcall]<IntPtr, int>)vtbl[1])(iface);
        }

        public void Dispose()
        {
            Release(desktopServices);
            desktopServices = IntPtr.Zero;
            Release(displayServices);
            displayServices = IntPtr.Zero;
            if (customColorIid != IntPtr.Zero)
            {
                Marshal.FreeHGlobal(customColorIid);
                customColorIid = IntPtr.Zero;
            }
            if (available && terminate is not null) terminate();
            available = false;
            system = IntPtr.Zero;
            if (library != IntPtr.Zero)
            {
                NativeLibrary.Free(library);
                library = IntPtr.Zero;
            }
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct AdlxPoint { public int X, Y; }

        [StructLayout(LayoutKind.Sequential)]
        private struct AdlxIntRange { public int Min, Max, Step; }
    }

    private sealed unsafe class Adl2Vibrance : IDisposable
    {
        private const int AdlOk = 0;
        private const int AdlColorSaturation = 1 << 2;
        private const int AdlDisplayConnectedAndMapped = 0x3;

        private bool initialized;
        private bool available;
        private IntPtr library;
        private IntPtr context;
        private delegate* unmanaged[Cdecl]<IntPtr, int> destroy;
        private delegate* unmanaged[Cdecl]<IntPtr, int*, int> getNumAdapters;
        private delegate* unmanaged[Cdecl]<IntPtr, AdapterInfo*, int, int> getAdapterInfo;
        private delegate* unmanaged[Cdecl]<IntPtr, int, int*, AdlDisplayInfo**, int, int> getDisplayInfo;
        private delegate* unmanaged[Cdecl]<IntPtr, int, int, int, int*, int*, int*, int*, int*, int> getColor;
        private delegate* unmanaged[Cdecl]<IntPtr, int, int, int, int, int> setColor;

        [UnmanagedCallersOnly(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
        private static IntPtr NativeAdlMalloc(int size) => Marshal.AllocHGlobal(size);

        private bool EnsureInitialized()
        {
            if (initialized) return available;
            initialized = true;
            if (!NativeLibrary.TryLoad("atiadlxx.dll", out library)) return false;
            if (!NativeLibrary.TryGetExport(library, "ADL2_Main_Control_Create", out var pCreate) ||
                !NativeLibrary.TryGetExport(library, "ADL2_Main_Control_Destroy", out var pDestroy) ||
                !NativeLibrary.TryGetExport(library, "ADL2_Adapter_NumberOfAdapters_Get", out var pNum) ||
                !NativeLibrary.TryGetExport(library, "ADL2_Adapter_AdapterInfo_Get", out var pAdapters) ||
                !NativeLibrary.TryGetExport(library, "ADL2_Display_DisplayInfo_Get", out var pDisplays) ||
                !NativeLibrary.TryGetExport(library, "ADL2_Display_Color_Get", out var pColorGet) ||
                !NativeLibrary.TryGetExport(library, "ADL2_Display_Color_Set", out var pColorSet))
            {
                NativeLibrary.Free(library);
                library = IntPtr.Zero;
                return false;
            }

            var create = (delegate* unmanaged[Cdecl]<delegate* unmanaged[Cdecl]<int, IntPtr>, int, IntPtr*, int>)pCreate;
            destroy = (delegate* unmanaged[Cdecl]<IntPtr, int>)pDestroy;
            getNumAdapters = (delegate* unmanaged[Cdecl]<IntPtr, int*, int>)pNum;
            getAdapterInfo = (delegate* unmanaged[Cdecl]<IntPtr, AdapterInfo*, int, int>)pAdapters;
            getDisplayInfo = (delegate* unmanaged[Cdecl]<IntPtr, int, int*, AdlDisplayInfo**, int, int>)pDisplays;
            getColor = (delegate* unmanaged[Cdecl]<IntPtr, int, int, int, int*, int*, int*, int*, int*, int>)pColorGet;
            setColor = (delegate* unmanaged[Cdecl]<IntPtr, int, int, int, int, int>)pColorSet;

            IntPtr localContext = IntPtr.Zero;
            if (create(&NativeAdlMalloc, 1, &localContext) != AdlOk || localContext == IntPtr.Zero)
            {
                NativeLibrary.Free(library);
                library = IntPtr.Zero;
                return false;
            }

            context = localContext;
            available = true;
            return true;
        }

        private bool TryResolve(DisplayInfo display, out int adapterIndex, out int displayIndex)
        {
            adapterIndex = -1;
            displayIndex = -1;
            if (!EnsureInitialized() || string.IsNullOrEmpty(display.Source)) return false;

            int count = 0;
            if (getNumAdapters(context, &count) != AdlOk || count <= 0) return false;
            var adapterSize = sizeof(AdapterInfo);
            var buffer = (AdapterInfo*)Marshal.AllocHGlobal(adapterSize * count);
            try
            {
                if (getAdapterInfo(context, buffer, adapterSize * count) != AdlOk) return false;
                for (var i = 0; i < count; i++)
                {
                    var adapterName = ReadAnsi(buffer[i].DisplayName, 256);
                    if (!StringComparer.OrdinalIgnoreCase.Equals(adapterName, display.Source)) continue;
                    int numDisplays = 0;
                    AdlDisplayInfo* dispBuf = null;
                    if (getDisplayInfo(context, buffer[i].AdapterIndex, &numDisplays, &dispBuf, 0) != AdlOk || dispBuf is null)
                        continue;
                    try
                    {
                        for (var d = 0; d < numDisplays; d++)
                        {
                            if ((dispBuf[d].DisplayInfoValue & AdlDisplayConnectedAndMapped) != AdlDisplayConnectedAndMapped) continue;
                            if (dispBuf[d].DisplayId.LogicalAdapterIndex != buffer[i].AdapterIndex) continue;
                            adapterIndex = buffer[i].AdapterIndex;
                            displayIndex = dispBuf[d].DisplayId.LogicalIndex;
                            return true;
                        }
                    }
                    finally { Marshal.FreeHGlobal((IntPtr)dispBuf); }
                }
            }
            finally { Marshal.FreeHGlobal((IntPtr)buffer); }
            return false;
        }

        private static string ReadAnsi(byte* buffer, int maxBytes)
        {
            var length = 0;
            while (length < maxBytes && buffer[length] != 0) length++;
            return length == 0 ? "" : Encoding.ASCII.GetString(buffer, length);
        }

        public bool Handles(DisplayInfo display) => GetRange(display) is not null;

        public VibranceRange? GetRange(DisplayInfo display)
        {
            if (!TryResolve(display, out var adapter, out var target)) return null;
            int current = 0, def = 0, min = 0, max = 0, step = 0;
            if (getColor(context, adapter, target, AdlColorSaturation, &current, &def, &min, &max, &step) != AdlOk)
                return null;
            var range = new VibranceRange(min, def, max, Math.Max(1, step));
            return range.IsValid ? range : null;
        }

        public int? Read(DisplayInfo display)
        {
            if (!TryResolve(display, out var adapter, out var target)) return null;
            int current = 0, def = 0, min = 0, max = 0, step = 0;
            return getColor(context, adapter, target, AdlColorSaturation, &current, &def, &min, &max, &step) == AdlOk
                ? current : null;
        }

        public bool Write(DisplayInfo display, int level)
        {
            if (!TryResolve(display, out var adapter, out var target)) return false;
            int current = 0, def = 0, min = 0, max = 0, step = 0;
            if (getColor(context, adapter, target, AdlColorSaturation, &current, &def, &min, &max, &step) != AdlOk)
                return false;
            return setColor(context, adapter, target, AdlColorSaturation, Math.Clamp(level, min, max)) == AdlOk;
        }

        public void Dispose()
        {
            if (available && context != IntPtr.Zero && destroy is not null)
                destroy(context);
            available = false;
            context = IntPtr.Zero;
            if (library != IntPtr.Zero)
            {
                NativeLibrary.Free(library);
                library = IntPtr.Zero;
            }
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct AdapterInfo
        {
            public int Size;
            public int AdapterIndex;
            public fixed byte Udid[256];
            public int BusNumber, DeviceNumber, FunctionNumber, VendorId;
            public fixed byte AdapterName[256];
            public fixed byte DisplayName[256];
            public int Present, Exist;
            public fixed byte DriverPath[256];
            public fixed byte DriverPathExt[256];
            public fixed byte PnpString[256];
            public int OsDisplayIndex;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct AdlDisplayId
        {
            public int LogicalIndex, PhysicalIndex, LogicalAdapterIndex, PhysicalAdapterIndex;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct AdlDisplayInfo
        {
            public AdlDisplayId DisplayId;
            public int ControllerIndex;
            public fixed byte DisplayName[256];
            public fixed byte ManufacturerName[256];
            public int DisplayType, OutputType, Connector, DisplayInfoMask, DisplayInfoValue;
        }
    }
}
