using GammaApp.Core;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace GammaApp;

internal sealed unsafe class IdentifyOverlay : IDisposable
{
    private const uint TimerId = 901;
    private static IdentifyOverlay? active;
    private static bool classRegistered;
    private static readonly IntPtr ModuleInstance = GetModuleHandle(null);
    private const string ClassName = "GammaApp.IdentifyOverlay";
    private readonly List<(IntPtr Hwnd, string Number, string Caption)> items = [];
    private bool showing;

    public bool IsActive => showing;

    public void Show(IReadOnlyList<DisplayInfo> displays)
    {
        if (showing) return;
        EnsureClassRegistered();
        active = this;
        showing = true;

        for (var i = 0; i < displays.Count; i++)
        {
            var display = displays[i];
            if (display.Width <= 0 || display.Height <= 0) continue;
            if (displays.Take(i).Any(other => other.Source == display.Source)) continue;

            var numbers = string.Join(" / ", displays.Select((item, index) => (item, index))
                .Where(pair => pair.item.Source == display.Source).Select(pair => pair.index + 1));
            var caption = display.Name;

            var hwnd = CreateWindowEx(
                0x00000008u | 0x00000080u | 0x08000000u, // WS_EX_TOPMOST | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE
                ClassName,
                $"Display {numbers}",
                0x80000000u, // WS_POPUP
                display.X + 44, display.Y + 44, 248, 138,
                IntPtr.Zero, IntPtr.Zero, ModuleInstance, IntPtr.Zero);

            if (hwnd == IntPtr.Zero) continue;

            var cornerPref = 2; // DWMWCP_ROUND
            DwmSetWindowAttribute(hwnd, 33, ref cornerPref, sizeof(int));
            var borderColor = 0x00523D2Eu; // subtle cool border (COLORREF 0x00BBGGRR)
            DwmSetWindowAttribute(hwnd, 34, ref borderColor, sizeof(uint));

            var dpi = GetDpiForWindow(hwnd);
            var scale = dpi > 0 ? dpi / 96.0 : 1.0;
            var w = (int)Math.Round(248 * scale);
            var h = (int)Math.Round(138 * scale);
            var offset = (int)Math.Round(44 * scale);
            SetWindowPos(hwnd, new IntPtr(-1), display.X + offset, display.Y + offset, w, h, 0x0010u | 0x0040u);
            items.Add((hwnd, numbers, caption));
            InvalidateRect(hwnd, IntPtr.Zero, true);
        }

        if (items.Count > 0)
            SetTimer(items[0].Hwnd, TimerId, 3000, IntPtr.Zero);
        else
            showing = false;
    }

    public void CloseAll()
    {
        if (!showing && items.Count == 0) return;
        if (items.Count > 0) KillTimer(items[0].Hwnd, TimerId);
        foreach (var (hwnd, _, _) in items)
            if (hwnd != IntPtr.Zero) DestroyWindow(hwnd);
        items.Clear();
        showing = false;
    }

    public void Dispose() => CloseAll();

    private static void EnsureClassRegistered()
    {
        if (classRegistered) return;
        fixed (char* pClass = ClassName)
        {
            var wc = new WindowClass
            {
                Size = (uint)sizeof(WindowClass),
                Style = 0x0003,
                Procedure = &WndProc,
                Instance = ModuleInstance,
                Cursor = LoadCursor(IntPtr.Zero, (IntPtr)32512),
                Name = pClass
            };
            RegisterClassEx(ref wc);
            classRegistered = true;
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static IntPtr WndProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        if (msg == 0x0113 && (ulong)wParam == TimerId)
        {
            active?.CloseAll();
            return IntPtr.Zero;
        }
        if (msg == 0x000F && active is { } current)
        {
            current.Paint(hwnd);
            return IntPtr.Zero;
        }
        if (msg == 0x0021) return new IntPtr(3); // MA_NOACTIVATE
        return DefWindowProc(hwnd, msg, wParam, lParam);
    }

    private void Paint(IntPtr hwnd)
    {
        var dc = BeginPaint(hwnd, out var ps);
        try
        {
            GetClientRect(hwnd, out var rect);
            var bg = CreateSolidBrush(0x001B1410); // #10141B obsidian
            FillRect(dc, ref rect, bg);
            DeleteObject(bg);

            var entry = items.FirstOrDefault(x => x.Hwnd == hwnd);
            if (entry.Hwnd == IntPtr.Zero) return;

            var dpi = GetDpiForWindow(hwnd);
            var scale = dpi > 0 ? dpi / 96.0 : 1.0;

            var accentBrush = CreateSolidBrush(0x00F68B3B); // #3B8BF6 studio blue bar
            var barRect = new NativeRect { Left = 0, Top = 0, Right = (int)Math.Max(4, Math.Round(5 * scale)), Bottom = rect.Bottom };
            FillRect(dc, ref barRect, accentBrush);
            DeleteObject(accentBrush);

            SetBkMode(dc, 1);
            var numFont = CreateFont(-(int)Math.Round(52 * scale), 0, 0, 0, 700, 0, 0, 0, 1, 0, 0, 5, 0, "Segoe UI Variable Display");
            var oldFont = SelectObject(dc, numFont);
            SetTextColor(dc, 0x00FAF6F2);
            var numRect = new NativeRect
            {
                Left = (int)Math.Round(24 * scale),
                Top = (int)Math.Round(16 * scale),
                Right = rect.Right - (int)Math.Round(16 * scale),
                Bottom = (int)Math.Round(88 * scale)
            };
            DrawText(dc, entry.Number, entry.Number.Length, ref numRect, 0x0000 | 0x0020 | 0x0004);

            var capFont = CreateFont(-(int)Math.Round(14 * scale), 0, 0, 0, 500, 0, 0, 0, 1, 0, 0, 5, 0, "Segoe UI Variable Text");
            SelectObject(dc, capFont);
            SetTextColor(dc, 0x00B8A294);
            var capRect = new NativeRect
            {
                Left = (int)Math.Round(26 * scale),
                Top = (int)Math.Round(90 * scale),
                Right = rect.Right - (int)Math.Round(16 * scale),
                Bottom = rect.Bottom - (int)Math.Round(14 * scale)
            };
            DrawText(dc, entry.Caption, entry.Caption.Length, ref capRect, 0x0000 | 0x0020 | 0x8000);

            SelectObject(dc, oldFont);
            DeleteObject(numFont);
            DeleteObject(capFont);
        }
        finally { EndPaint(hwnd, ref ps); }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WindowClass
    {
        public uint Size, Style;
        public delegate* unmanaged[Stdcall]<IntPtr, uint, IntPtr, IntPtr, IntPtr> Procedure;
        public int ClassExtra, WindowExtra;
        public IntPtr Instance, Icon, Cursor, Background;
        public char* MenuName;
        public char* Name;
        public IntPtr SmallIcon;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private unsafe struct PaintStruct
    {
        public IntPtr Hdc;
        public int Erase;
        public NativeRect Paint;
        public int Restore;
        public int IncUpdate;
        public fixed byte Reserved[32];
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr GetModuleHandle(string? module);
    [DllImport("user32.dll", EntryPoint = "RegisterClassExW")] private static extern ushort RegisterClassEx(ref WindowClass wc);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr CreateWindowEx(uint exStyle, string className, string title,
        uint style, int x, int y, int width, int height, IntPtr parent, IntPtr menu, IntPtr instance, IntPtr param);
    [DllImport("user32.dll")] private static extern bool DestroyWindow(IntPtr hwnd);
    [DllImport("user32.dll", EntryPoint = "DefWindowProcW")] private static extern IntPtr DefWindowProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll")] private static extern IntPtr LoadCursor(IntPtr instance, IntPtr cursorName);
    [DllImport("user32.dll")] private static extern uint GetDpiForWindow(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr hwnd, IntPtr after, int x, int y, int cx, int cy, uint flags);
    [DllImport("user32.dll")] private static extern bool InvalidateRect(IntPtr hwnd, IntPtr rect, bool erase);
    [DllImport("user32.dll")] private static extern nuint SetTimer(IntPtr hwnd, nuint id, uint elapse, IntPtr proc);
    [DllImport("user32.dll")] private static extern bool KillTimer(IntPtr hwnd, nuint id);
    [DllImport("user32.dll")] private static extern IntPtr BeginPaint(IntPtr hwnd, out PaintStruct ps);
    [DllImport("user32.dll")] private static extern bool EndPaint(IntPtr hwnd, ref PaintStruct ps);
    [DllImport("user32.dll")] private static extern bool GetClientRect(IntPtr hwnd, out NativeRect rect);
    [DllImport("user32.dll")] private static extern int FillRect(IntPtr hdc, ref NativeRect rect, IntPtr brush);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int DrawText(IntPtr hdc, string text, int len, ref NativeRect rect, uint format);
    [DllImport("gdi32.dll")] private static extern IntPtr CreateSolidBrush(uint color);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(IntPtr obj);
    [DllImport("gdi32.dll")] private static extern int SetBkMode(IntPtr hdc, int mode);
    [DllImport("gdi32.dll")] private static extern uint SetTextColor(IntPtr hdc, uint color);
    [DllImport("gdi32.dll")] private static extern IntPtr SelectObject(IntPtr hdc, IntPtr obj);
    [DllImport("gdi32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr CreateFont(int height, int width, int escapement, int orientation,
        int weight, uint italic, uint underline, uint strikeout, uint charSet, uint outPrecision, uint clipPrecision, uint quality, uint pitchAndFamily, string faceName);
    [DllImport("dwmapi.dll")] private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);
    [DllImport("dwmapi.dll")] private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref uint attrValue, int attrSize);
}
