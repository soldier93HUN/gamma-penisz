using System.Runtime.InteropServices;

namespace GammaApp;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        var isStartup = args.Any(a => string.Equals(a, "--startup", StringComparison.OrdinalIgnoreCase));
        var devTools = args.Any(a => string.Equals(a, "--devtools", StringComparison.OrdinalIgnoreCase));
        string? verifyDir = null;
        for (var i = 0; i < args.Length - 1; i++)
        {
            if (string.Equals(args[i], "--verify-ui", StringComparison.OrdinalIgnoreCase))
                verifyDir = args[i + 1];
        }

        var mutexName = verifyDir is not null
            ? $"Local\\GammaApp.Desktop.Verify.{Environment.ProcessId}"
            : "Local\\GammaApp.Desktop.SingleInstance";

        using var instanceMutex = new Mutex(initiallyOwned: true, mutexName, out var createdNew);
        if (!createdNew)
        {
            if (!isStartup)
                DesktopShell.NotifyExistingInstance();
            return 0;
        }

        CoInitializeEx(IntPtr.Zero, 2 /* COINIT_APARTMENTTHREADED */);
        try
        {
            using var window = new StudioWindow(devTools, verifyDir);
            window.Start(isStartup);

            while (GetMessage(out var msg, IntPtr.Zero, 0, 0) > 0)
            {
                TranslateMessage(ref msg);
                DispatchMessage(ref msg);
            }
            return 0;
        }
        finally
        {
            CoUninitialize();
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeMessage
    {
        public IntPtr Hwnd;
        public uint Message;
        public IntPtr WParam;
        public IntPtr LParam;
        public uint Time;
        public int PtX;
        public int PtY;
    }

    [DllImport("ole32.dll")] private static extern int CoInitializeEx(IntPtr reserved, uint coInit);
    [DllImport("ole32.dll")] private static extern void CoUninitialize();
    [DllImport("user32.dll", EntryPoint = "GetMessageW")] private static extern int GetMessage(out NativeMessage msg, IntPtr hwnd, uint min, uint max);
    [DllImport("user32.dll")] private static extern bool TranslateMessage(ref NativeMessage msg);
    [DllImport("user32.dll", EntryPoint = "DispatchMessageW")] private static extern IntPtr DispatchMessage(ref NativeMessage msg);
}
