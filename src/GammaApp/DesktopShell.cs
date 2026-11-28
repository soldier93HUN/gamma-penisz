using GammaApp.Core;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace GammaApp;

internal sealed unsafe class DesktopShell : IDisposable
{
    private const uint TrayMessage = 0x8001;
    private const uint HotkeyMessage = 0x0312;
    private static DesktopShell? activeInstance;
    private readonly ShortcutBindings hotkeys;
    private readonly string className = $"GammaApp.MessageWindow.{Environment.ProcessId}";
    private readonly IntPtr instance = GetModuleHandle(null);
    private readonly uint taskbarCreated = RegisterWindowMessage("TaskbarCreated");
    public static readonly uint ActivateMessage = RegisterWindowMessage("GammaApp.Desktop.Activate");
    private readonly IntPtr window;
    private readonly IntPtr smallIcon;
    private readonly IntPtr bigIcon;
    private bool trayWanted, trayRegistered, trayVersion4;
    private long lastOpenTick;

    public IntPtr SmallIcon => smallIcon;
    public IntPtr BigIcon => bigIcon;

    public Action<Guid>? HotkeyPressed { get; set; }
    public Action<bool>? TopologyChanged { get; set; }
    public Action? SessionEnding { get; set; }
    public Action? Open { get; set; }
    public Func<IReadOnlyList<(string Name, bool Checked, bool SeparatorAfter, Action? Action)>>? Menu { get; set; }

    public DesktopShell()
    {
        activeInstance = this;
        smallIcon = LoadAppIcon(GetSystemMetrics(49), GetSystemMetrics(50));
        bigIcon = LoadAppIcon(GetSystemMetrics(11), GetSystemMetrics(12));

        fixed (char* pClassName = className)
        {
            var windowClass = new WindowClass
            {
                Size = (uint)sizeof(WindowClass),
                Procedure = &StaticWindowProcedure,
                Instance = instance,
                Name = pClassName
            };
            if (RegisterClassEx(ref windowClass) == 0) throw new Win32Exception();
        }

        window = CreateWindowEx(0, className, $"{StudioWindow.AppName} events", 0, 0, 0, 0, 0,
            IntPtr.Zero, IntPtr.Zero, instance, IntPtr.Zero);
        if (window == IntPtr.Zero)
        {
            UnregisterClass(className, instance);
            throw new Win32Exception();
        }

        hotkeys = new ShortcutBindings(
            (id, shortcut) => RegisterHotKey(window, id, (uint)shortcut.Modifiers | 0x4000, shortcut.Key),
            id => UnregisterHotKey(window, id));
    }

    private IntPtr LoadAppIcon(int width, int height)
    {
        var embedded = LoadImageById(instance, (IntPtr)32512, 1, width, height, 0);
        if (embedded != IntPtr.Zero) return embedded;
        var filePath = Path.Combine(AppContext.BaseDirectory, "Assets", "Gamma.ico");
        if (File.Exists(filePath))
        {
            var fromDisk = LoadImageFromFile(IntPtr.Zero, filePath, 1, width, height, 0x10);
            if (fromDisk != IntPtr.Zero) return fromDisk;
        }
        return LoadIcon(IntPtr.Zero, (IntPtr)32512);
    }

    public bool Bind(Guid action, Hotkey? shortcut) => hotkeys.Bind(action, shortcut);

    public bool SetTray(bool enabled)
    {
        trayWanted = enabled;
        if (enabled == trayRegistered) return true;
        var data = new NotifyIconData
        {
            Size = (uint)sizeof(NotifyIconData),
            Window = window,
            Id = 1,
            Flags = 0x07, // NIF_MESSAGE | NIF_ICON | NIF_TIP
            Callback = TrayMessage,
            Icon = smallIcon
        };
        WriteWide(data.Tip, 128, StudioWindow.AppName);
        if (!Shell_NotifyIcon(enabled ? 0u : 2u, ref data)) return false;
        trayRegistered = enabled;
        if (enabled)
        {
            data.VersionOrTimeout = 4;
            trayVersion4 = Shell_NotifyIcon(4, ref data);
            if (trayVersion4)
            {
                data.Flags = 0x87; // add NIF_SHOWTIP for VERSION_4
                Shell_NotifyIcon(1, ref data);
            }
        }
        else
        {
            trayVersion4 = false;
        }
        return true;
    }

    private static void WriteWide(char* target, int capacity, string text)
    {
        var len = Math.Min(capacity - 1, text.Length);
        text.AsSpan(0, len).CopyTo(new Span<char>(target, capacity));
        target[len] = '\0';
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static IntPtr StaticWindowProcedure(IntPtr hwnd, uint message, IntPtr wParam, IntPtr lParam) =>
        activeInstance is { } shell ? shell.WindowProcedure(hwnd, message, wParam, lParam) : DefWindowProc(hwnd, message, wParam, lParam);

    private IntPtr WindowProcedure(IntPtr hwnd, uint message, IntPtr wParam, IntPtr lParam)
    {
        if (ActivateMessage != 0 && message == ActivateMessage)
        {
            Open?.Invoke();
            return new IntPtr(1);
        }
        if (taskbarCreated != 0 && message == taskbarCreated)
        {
            trayRegistered = false;
            if (trayWanted && !SetTray(true)) Open?.Invoke();
        }
        else if (message == HotkeyMessage)
        {
            if (hotkeys.FindAction(wParam.ToInt32()) is { } action) HotkeyPressed?.Invoke(action);
        }
        else if (message is 0x007E or 0x0219 or 0x001A ||
                 (message == 0x0218 && wParam.ToInt64() is 4 or 7 or 18))
        {
            TopologyChanged?.Invoke(message is 0x007E or 0x0218);
        }
        else if (message == 0x0011)
        {
            return new IntPtr(1);
        }
        else if (message == 0x0016 && wParam != IntPtr.Zero)
        {
            SessionEnding?.Invoke();
        }
        else if (message == TrayMessage)
        {
            var notification = (uint)(lParam.ToInt64() & 0xffff);
            var isOpen = trayVersion4
                ? notification is 0x400 or 0x401 or 0x203
                : notification is 0x202 or 0x203;
            var isMenu = trayVersion4
                ? notification == 0x007B
                : notification == 0x0205;

            if (isOpen)
            {
                var now = Environment.TickCount64;
                if (now - lastOpenTick >= 120)
                {
                    lastOpenTick = now;
                    Open?.Invoke();
                }
            }
            else if (isMenu)
            {
                ShowMenu(wParam, trayVersion4 && notification == 0x007B);
            }
        }
        return DefWindowProc(hwnd, message, wParam, lParam);
    }

    private void ShowMenu(IntPtr coordinates, bool useCoordinates)
    {
        if (Menu?.Invoke() is not { Count: > 0 } items) return;
        var menu = CreatePopupMenu();
        if (menu == IntPtr.Zero) return;
        try
        {
            for (var i = 0; i < items.Count; i++)
            {
                var item = items[i];
                var flags = item.Checked ? 0x0008u : 0u;
                AppendMenu(menu, flags, (nuint)(i + 1), item.Name.Replace("&", "&&"));
                if (item.SeparatorAfter) AppendMenu(menu, 0x0800u, 0, "");
            }
            var point = new Point { X = (short)coordinates.ToInt64(), Y = (short)(coordinates.ToInt64() >> 16) };
            if (!useCoordinates || (point.X == -1 && point.Y == -1))
                GetCursorPos(out point);
            SetForegroundWindow(window);
            var selected = TrackPopupMenu(menu, 0x0102, point.X, point.Y, 0, window, IntPtr.Zero);
            PostMessage(window, 0, IntPtr.Zero, IntPtr.Zero);
            if (selected > 0 && selected <= items.Count) items[(int)selected - 1].Action?.Invoke();
        }
        finally { DestroyMenu(menu); }
    }

    public static void NotifyExistingInstance()
    {
        if (ActivateMessage != 0)
            SendNotifyMessage((IntPtr)0xFFFF, ActivateMessage, IntPtr.Zero, IntPtr.Zero);
    }

    public void Dispose()
    {
        SetTray(false);
        hotkeys.Dispose();
        DestroyWindow(window);
        UnregisterClass(className, instance);
        if (smallIcon != IntPtr.Zero) DestroyIcon(smallIcon);
        if (bigIcon != IntPtr.Zero) DestroyIcon(bigIcon);
        if (ReferenceEquals(activeInstance, this)) activeInstance = null;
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

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NotifyIconData
    {
        public uint Size;
        public IntPtr Window;
        public uint Id, Flags, Callback;
        public IntPtr Icon;
        public fixed char Tip[128];
        public uint State, StateMask;
        public fixed char Info[256];
        public uint VersionOrTimeout;
        public fixed char InfoTitle[64];
        public uint InfoFlags;
        public Guid Guid;
        public IntPtr BalloonIcon;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Point { public int X, Y; }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr GetModuleHandle(string? module);
    [DllImport("user32.dll", EntryPoint = "RegisterClassExW", SetLastError = true)] private static extern ushort RegisterClassEx(ref WindowClass windowClass);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern bool UnregisterClass(string name, IntPtr instance);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern IntPtr CreateWindowEx(uint exStyle, string className,
        string title, uint style, int x, int y, int width, int height, IntPtr parent, IntPtr menu, IntPtr instance, IntPtr parameter);
    [DllImport("user32.dll", EntryPoint = "DefWindowProcW")] private static extern IntPtr DefWindowProc(IntPtr hwnd, uint message, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll")] private static extern bool DestroyWindow(IntPtr hwnd);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool RegisterHotKey(IntPtr hwnd, int id, uint modifiers, uint key);
    [DllImport("user32.dll")] private static extern bool UnregisterHotKey(IntPtr hwnd, int id);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern uint RegisterWindowMessage(string message);
    [DllImport("user32.dll")] private static extern bool SendNotifyMessage(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);
    [DllImport("shell32.dll", EntryPoint = "Shell_NotifyIconW")] private static extern bool Shell_NotifyIcon(uint message, ref NotifyIconData data);
    [DllImport("user32.dll", EntryPoint = "LoadImageW")] private static extern IntPtr LoadImageById(IntPtr instance, IntPtr resourceId, uint type, int width, int height, uint flags);
    [DllImport("user32.dll", EntryPoint = "LoadImageW", CharSet = CharSet.Unicode)] private static extern IntPtr LoadImageFromFile(IntPtr instance, string name, uint type, int width, int height, uint flags);
    [DllImport("user32.dll", EntryPoint = "LoadIconW")] private static extern IntPtr LoadIcon(IntPtr instance, IntPtr resource);
    [DllImport("user32.dll")] private static extern bool DestroyIcon(IntPtr handle);
    [DllImport("user32.dll")] private static extern int GetSystemMetrics(int index);
    [DllImport("user32.dll")] private static extern IntPtr CreatePopupMenu();
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern bool AppendMenu(IntPtr menu, uint flags, nuint id, string text);
    [DllImport("user32.dll")] private static extern bool GetCursorPos(out Point point);
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr window);
    [DllImport("user32.dll")] private static extern uint TrackPopupMenu(IntPtr menu, uint flags, int x, int y, int reserved, IntPtr owner, IntPtr rect);
    [DllImport("user32.dll")] private static extern bool DestroyMenu(IntPtr menu);
    [DllImport("user32.dll", EntryPoint = "PostMessageW")] private static extern bool PostMessage(IntPtr hwnd, uint message, IntPtr wParam, IntPtr lParam);
}
