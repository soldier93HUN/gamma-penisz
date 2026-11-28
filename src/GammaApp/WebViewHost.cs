using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace GammaApp;

internal sealed unsafe class WebViewHost : IDisposable
{
    private static readonly Guid IidIUnknown = new("00000000-0000-0000-C000-000000000046");
    private static readonly Guid IidController2 = new("c979903e-d4ca-4228-92eb-47ee3fa96eab");
    private static readonly Guid IidSettings3 = new("fdb5ab74-af33-4854-84f0-0a631deb5eba");
    private static readonly Guid IidSettings4 = new("cb56846c-4168-4d53-b04f-03b6d6796ff2");
    private static readonly Guid IidSettings6 = new("11cb3acd-9bc8-43b8-83bf-f40753714f87");
    private static readonly Guid IidSettings9 = new("0528a73b-e92d-49f4-927a-e547dddaa37d");
    private static readonly Guid IidEnvCompleted = new("4e8a3389-c9d8-4bd2-b6b5-124fee6cc14d");
    private static readonly Guid IidCtrlCompleted = new("6c4819f3-c9b7-4260-8127-c9f5bde7f68c");
    private static readonly Guid IidMsgReceived = new("57213f19-00e6-49fa-8e07-898ea01ecbd2");
    private static readonly Guid IidNewWindow = new("d4c185fe-c81c-4989-97af-2d3fa7ab5651");
    private static readonly Guid IidCaptureCompleted = new("697e05e9-3d8f-45fa-96f4-8ffe1ededaf5");

    private static WebViewHost? current;
    private readonly string userDataFolder;
    private readonly string htmlDocument;
    private readonly bool enableDevTools;
    private readonly Action<string> onWebMessage;
    private readonly Action<string>? onStartupFailure;

    private IntPtr parentHwnd;
    private IntPtr environment;
    private IntPtr controller;
    private IntPtr webview;
    private IntPtr envHandlerCom;
    private IntPtr ctrlHandlerCom;
    private IntPtr msgHandlerCom;
    private IntPtr newWinHandlerCom;
    private long msgToken;
    private long newWinToken;
    private bool creating;
    private int generation;
    private TaskCompletionSource<bool>? pendingCapture;
    private IntPtr pendingCaptureStream;
    private IntPtr captureHandlerCom;

    public bool IsReady => webview != IntPtr.Zero && controller != IntPtr.Zero;

    public WebViewHost(string userDataFolder, string htmlDocument, bool enableDevTools, Action<string> onWebMessage, Action<string>? onStartupFailure = null)
    {
        this.userDataFolder = userDataFolder;
        this.htmlDocument = htmlDocument;
        this.enableDevTools = enableDevTools;
        this.onWebMessage = onWebMessage;
        this.onStartupFailure = onStartupFailure;
        current = this;
        AllocateHandlers();
    }

    public void Attach(IntPtr hwnd)
    {
        parentHwnd = hwnd;
        if (controller != IntPtr.Zero)
        {
            UpdateBounds();
            SetVisible(true);
            return;
        }
        if (creating) return;
        creating = true;
        var expectedGen = ++generation;

        // Reuse the lightweight environment factory if already initialized for instant, race-free tray reopen.
        if (environment != IntPtr.Zero)
        {
            var vtbl = *(IntPtr**)environment;
            var hrCtrl = ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, IntPtr, int>)vtbl[3])(environment, parentHwnd, ctrlHandlerCom);
            if (hrCtrl >= 0) return;
            ReleaseCom(ref environment);
        }

        Directory.CreateDirectory(userDataFolder);
        fixed (char* pUserData = userDataFolder)
        {
            var hr = CreateCoreWebView2EnvironmentWithOptions(IntPtr.Zero, (IntPtr)pUserData, IntPtr.Zero, envHandlerCom);
            if (hr < 0 && expectedGen == generation)
            {
                creating = false;
                onStartupFailure?.Invoke($"Microsoft Edge WebView2 Runtime could not be initialized (0x{hr:X8}).");
            }
        }
    }

    public void DetachAndReleaseMemory(bool releaseEnvironment = false)
    {
        generation++;
        creating = false;
        if (webview != IntPtr.Zero && msgToken != 0)
        {
            var vtbl = *(IntPtr**)webview;
            ((delegate* unmanaged[Stdcall]<IntPtr, long, int>)vtbl[35])(webview, msgToken);
            msgToken = 0;
        }
        if (webview != IntPtr.Zero && newWinToken != 0)
        {
            var vtbl = *(IntPtr**)webview;
            ((delegate* unmanaged[Stdcall]<IntPtr, long, int>)vtbl[45])(webview, newWinToken);
            newWinToken = 0;
        }
        ReleaseCom(ref webview);
        if (controller != IntPtr.Zero)
        {
            var vtbl = *(IntPtr**)controller;
            ((delegate* unmanaged[Stdcall]<IntPtr, int>)vtbl[24])(controller); // Close()
            ReleaseCom(ref controller);
        }
        if (releaseEnvironment)
            ReleaseCom(ref environment);
    }

    public void UpdateBounds()
    {
        if (controller == IntPtr.Zero || parentHwnd == IntPtr.Zero) return;
        GetClientRect(parentHwnd, out var rect);
        UpdateBoundsWithRect(rect.Left, rect.Top, rect.Right, rect.Bottom);
    }

    public void UpdateBoundsWithRect(int left, int top, int right, int bottom)
    {
        if (controller == IntPtr.Zero) return;
        var rect = new NativeRect { Left = left, Top = top, Right = right, Bottom = bottom };
        var vtbl = *(IntPtr**)controller;
        ((delegate* unmanaged[Stdcall]<IntPtr, NativeRect, int>)vtbl[6])(controller, rect);
        ((delegate* unmanaged[Stdcall]<IntPtr, double, int>)vtbl[8])(controller, 1.0);
    }

    public void NotifyPositionChanged()
    {
        if (controller == IntPtr.Zero) return;
        var vtbl = *(IntPtr**)controller;
        ((delegate* unmanaged[Stdcall]<IntPtr, int>)vtbl[23])(controller);
    }

    public void SetVisible(bool visible)
    {
        if (controller == IntPtr.Zero) return;
        var vtbl = *(IntPtr**)controller;
        ((delegate* unmanaged[Stdcall]<IntPtr, int, int>)vtbl[4])(controller, visible ? 1 : 0);
    }

    public void PostJson(string json)
    {
        if (webview == IntPtr.Zero) return;
        var vtbl = *(IntPtr**)webview;
        fixed (char* pJson = json)
        {
            ((delegate* unmanaged[Stdcall]<IntPtr, char*, int>)vtbl[32])(webview, pJson);
        }
    }

    public Task<bool> CapturePreviewPngAsync(string filePath)
    {
        if (webview == IntPtr.Zero) return Task.FromResult(false);
        Directory.CreateDirectory(Path.GetDirectoryName(filePath)!);
        // STGM_CREATE (0x1000) | STGM_READWRITE (0x0002) | STGM_SHARE_EXCLUSIVE (0x0010)
        var hr = SHCreateStreamOnFileEx(filePath, 0x00001012u, 0x80u, true, IntPtr.Zero, out var stream);
        if (hr < 0 || stream == IntPtr.Zero) return Task.FromResult(false);

        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        pendingCapture = tcs;
        pendingCaptureStream = stream;
        var vtbl = *(IntPtr**)webview;
        var capHr = ((delegate* unmanaged[Stdcall]<IntPtr, int, IntPtr, IntPtr, int>)vtbl[30])(webview, 0 /* PNG */, stream, captureHandlerCom);
        if (capHr < 0)
        {
            pendingCapture = null;
            ReleaseCom(ref pendingCaptureStream);
            return Task.FromResult(false);
        }
        return tcs.Task;
    }

    private void OnEnvironmentCreated(int errorCode, IntPtr env)
    {
        if (!creating || parentHwnd == IntPtr.Zero)
        {
            creating = false;
            return;
        }
        if (errorCode < 0 || env == IntPtr.Zero)
        {
            creating = false;
            onStartupFailure?.Invoke($"Edge WebView2 environment creation failed (0x{errorCode:X8}).");
            return;
        }

        AddRefCom(env);
        environment = env;
        var vtbl = *(IntPtr**)environment;
        var hr = ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, IntPtr, int>)vtbl[3])(environment, parentHwnd, ctrlHandlerCom);
        if (hr < 0)
        {
            creating = false;
            ReleaseCom(ref environment);
            onStartupFailure?.Invoke($"Edge WebView2 controller creation failed (0x{hr:X8}).");
        }
    }

    private void OnControllerCreated(int errorCode, IntPtr ctrl)
    {
        creating = false;
        if (parentHwnd == IntPtr.Zero) return;
        if (errorCode < 0 || ctrl == IntPtr.Zero)
        {
            ReleaseCom(ref environment);
            onStartupFailure?.Invoke($"Edge WebView2 window attachment failed (0x{errorCode:X8}).");
            return;
        }

        AddRefCom(ctrl);
        controller = ctrl;

        // Transparent WebView2 background so Win11 Mica / dark obsidian host shows cleanly with zero white flash.
        if (QueryInterfaceCom(controller, in IidController2, out var ctrl2) && ctrl2 != IntPtr.Zero)
        {
            var c2Vtbl = *(IntPtr**)ctrl2;
            ((delegate* unmanaged[Stdcall]<IntPtr, CoreWebView2Color, int>)c2Vtbl[27])(ctrl2, new CoreWebView2Color(0, 0, 0, 0));
            ReleaseCom(ref ctrl2);
        }

        var cVtbl = *(IntPtr**)controller;
        IntPtr wv = IntPtr.Zero;
        if (((delegate* unmanaged[Stdcall]<IntPtr, IntPtr*, int>)cVtbl[25])(controller, &wv) < 0 || wv == IntPtr.Zero)
        {
            DetachAndReleaseMemory();
            return;
        }
        webview = wv;

        ConfigureSettings();

        var wvVtbl = *(IntPtr**)webview;
        long tokenMsg = 0, tokenNewWin = 0;
        ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, long*, int>)wvVtbl[34])(webview, msgHandlerCom, &tokenMsg);
        ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, long*, int>)wvVtbl[44])(webview, newWinHandlerCom, &tokenNewWin);
        msgToken = tokenMsg;
        newWinToken = tokenNewWin;

        UpdateBounds();
        SetVisible(true);

        fixed (char* pHtml = htmlDocument)
        {
            ((delegate* unmanaged[Stdcall]<IntPtr, char*, int>)wvVtbl[6])(webview, pHtml);
        }
    }

    private void ConfigureSettings()
    {
        var wvVtbl = *(IntPtr**)webview;
        IntPtr settings = IntPtr.Zero;
        if (((delegate* unmanaged[Stdcall]<IntPtr, IntPtr*, int>)wvVtbl[3])(webview, &settings) < 0 || settings == IntPtr.Zero)
            return;

        try
        {
            var sVtbl = *(IntPtr**)settings;
            ((delegate* unmanaged[Stdcall]<IntPtr, int, int>)sVtbl[4])(settings, 1);  // IsScriptEnabled = true
            ((delegate* unmanaged[Stdcall]<IntPtr, int, int>)sVtbl[6])(settings, 1);  // IsWebMessageEnabled = true
            ((delegate* unmanaged[Stdcall]<IntPtr, int, int>)sVtbl[8])(settings, 0);  // AreDefaultScriptDialogsEnabled = false
            ((delegate* unmanaged[Stdcall]<IntPtr, int, int>)sVtbl[10])(settings, 0); // IsStatusBarEnabled = false
            ((delegate* unmanaged[Stdcall]<IntPtr, int, int>)sVtbl[12])(settings, enableDevTools ? 1 : 0);
            ((delegate* unmanaged[Stdcall]<IntPtr, int, int>)sVtbl[14])(settings, 0); // AreDefaultContextMenusEnabled = false
            ((delegate* unmanaged[Stdcall]<IntPtr, int, int>)sVtbl[16])(settings, 0); // AreHostObjectsAllowed = false
            ((delegate* unmanaged[Stdcall]<IntPtr, int, int>)sVtbl[18])(settings, 0); // IsZoomControlEnabled = false
            ((delegate* unmanaged[Stdcall]<IntPtr, int, int>)sVtbl[20])(settings, 0); // IsBuiltInErrorPageEnabled = false

            if (QueryInterfaceCom(settings, in IidSettings3, out var s3) && s3 != IntPtr.Zero)
            {
                var v3 = *(IntPtr**)s3;
                ((delegate* unmanaged[Stdcall]<IntPtr, int, int>)v3[24])(s3, enableDevTools ? 1 : 0); // AreBrowserAcceleratorKeysEnabled
                ReleaseCom(ref s3);
            }
            if (QueryInterfaceCom(settings, in IidSettings4, out var s4) && s4 != IntPtr.Zero)
            {
                var v4 = *(IntPtr**)s4;
                ((delegate* unmanaged[Stdcall]<IntPtr, int, int>)v4[26])(s4, 0); // IsPasswordAutosaveEnabled = false
                ((delegate* unmanaged[Stdcall]<IntPtr, int, int>)v4[28])(s4, 0); // IsGeneralAutofillEnabled = false
                ReleaseCom(ref s4);
            }
            if (QueryInterfaceCom(settings, in IidSettings6, out var s6) && s6 != IntPtr.Zero)
            {
                var v6 = *(IntPtr**)s6;
                ((delegate* unmanaged[Stdcall]<IntPtr, int, int>)v6[30])(s6, 0); // IsPinchZoomEnabled = false
                ((delegate* unmanaged[Stdcall]<IntPtr, int, int>)v6[32])(s6, 0); // IsSwipeNavigationEnabled = false
                ReleaseCom(ref s6);
            }
            if (QueryInterfaceCom(settings, in IidSettings9, out var s9) && s9 != IntPtr.Zero)
            {
                var v9 = *(IntPtr**)s9;
                ((delegate* unmanaged[Stdcall]<IntPtr, int, int>)v9[38])(s9, 1); // IsNonClientRegionSupportEnabled = true
                ReleaseCom(ref s9);
            }
        }
        finally
        {
            ReleaseCom(ref settings);
        }
    }

    private void OnMessageReceived(IntPtr args)
    {
        if (args == IntPtr.Zero) return;
        var aVtbl = *(IntPtr**)args;
        IntPtr pStr = IntPtr.Zero;
        if (((delegate* unmanaged[Stdcall]<IntPtr, IntPtr*, int>)aVtbl[5])(args, &pStr) >= 0 && pStr != IntPtr.Zero)
        {
            try
            {
                var message = Marshal.PtrToStringUni(pStr);
                if (!string.IsNullOrEmpty(message)) onWebMessage(message);
            }
            finally
            {
                CoTaskMemFree(pStr);
            }
        }
    }

    private void AllocateHandlers()
    {
        envHandlerCom = AllocateComHandler(IidEnvCompleted, (delegate* unmanaged[Stdcall]<IntPtr, int, IntPtr, int>)&EnvInvoke);
        ctrlHandlerCom = AllocateComHandler(IidCtrlCompleted, (delegate* unmanaged[Stdcall]<IntPtr, int, IntPtr, int>)&CtrlInvoke);
        msgHandlerCom = AllocateComHandler(IidMsgReceived, (delegate* unmanaged[Stdcall]<IntPtr, IntPtr, IntPtr, int>)&MsgInvoke);
        newWinHandlerCom = AllocateComHandler(IidNewWindow, (delegate* unmanaged[Stdcall]<IntPtr, IntPtr, IntPtr, int>)&NewWinInvoke);
        captureHandlerCom = AllocateComHandler(IidCaptureCompleted, (delegate* unmanaged[Stdcall]<IntPtr, int, int>)&CaptureInvoke);
    }

    private static IntPtr AllocateComHandler(Guid iid, void* invokeFn)
    {
        var block = (ComHandlerBlock*)NativeMemory.AllocZeroed((nuint)sizeof(ComHandlerBlock));
        block->VtblPtr = &block->QIFn;
        block->QIFn = &ComQueryInterface;
        block->AddRefFn = &ComAddRef;
        block->ReleaseFn = &ComRelease;
        block->InvokeFn = invokeFn;
        block->TargetIid = iid;
        block->RefCount = 1;
        return (IntPtr)block;
    }

    private static void FreeComHandler(ref IntPtr ptr)
    {
        if (ptr == IntPtr.Zero) return;
        NativeMemory.Free((void*)ptr);
        ptr = IntPtr.Zero;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static int ComQueryInterface(IntPtr thisPtr, Guid* riid, IntPtr* ppv)
    {
        if (ppv is null) return unchecked((int)0x80004003);
        var block = (ComHandlerBlock*)thisPtr;
        if (*riid == IidIUnknown || *riid == block->TargetIid)
        {
            Interlocked.Increment(ref block->RefCount);
            *ppv = thisPtr;
            return 0;
        }
        *ppv = IntPtr.Zero;
        return unchecked((int)0x80004002);
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static uint ComAddRef(IntPtr thisPtr) =>
        (uint)Interlocked.Increment(ref ((ComHandlerBlock*)thisPtr)->RefCount);

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static uint ComRelease(IntPtr thisPtr) =>
        (uint)Math.Max(1, Interlocked.Decrement(ref ((ComHandlerBlock*)thisPtr)->RefCount));

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static int EnvInvoke(IntPtr thisPtr, int errorCode, IntPtr env)
    {
        current?.OnEnvironmentCreated(errorCode, env);
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static int CtrlInvoke(IntPtr thisPtr, int errorCode, IntPtr ctrl)
    {
        current?.OnControllerCreated(errorCode, ctrl);
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static int MsgInvoke(IntPtr thisPtr, IntPtr sender, IntPtr args)
    {
        current?.OnMessageReceived(args);
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static int NewWinInvoke(IntPtr thisPtr, IntPtr sender, IntPtr args)
    {
        if (args != IntPtr.Zero)
        {
            // ICoreWebView2NewWindowRequestedEventArgs::put_Handled(TRUE) at slot 6
            var vtbl = *(IntPtr**)args;
            ((delegate* unmanaged[Stdcall]<IntPtr, int, int>)vtbl[6])(args, 1);
        }
        return 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static int CaptureInvoke(IntPtr thisPtr, int errorCode)
    {
        if (current is { } host)
        {
            if (host.pendingCaptureStream != IntPtr.Zero)
            {
                var sVtbl = *(IntPtr**)host.pendingCaptureStream;
                ((delegate* unmanaged[Stdcall]<IntPtr, uint, int>)sVtbl[8])(host.pendingCaptureStream, 0); // IStream::Commit
            }
            ReleaseCom(ref host.pendingCaptureStream);
            var tcs = host.pendingCapture;
            host.pendingCapture = null;
            tcs?.TrySetResult(errorCode >= 0);
        }
        return 0;
    }

    private static bool QueryInterfaceCom(IntPtr unknown, in Guid iid, out IntPtr result)
    {
        result = IntPtr.Zero;
        if (unknown == IntPtr.Zero) return false;
        var vtbl = *(IntPtr**)unknown;
        Guid localIid = iid;
        IntPtr queried = IntPtr.Zero;
        var hr = ((delegate* unmanaged[Stdcall]<IntPtr, Guid*, IntPtr*, int>)vtbl[0])(unknown, &localIid, &queried);
        result = queried;
        return hr >= 0 && queried != IntPtr.Zero;
    }

    private static void AddRefCom(IntPtr unknown)
    {
        if (unknown == IntPtr.Zero) return;
        var vtbl = *(IntPtr**)unknown;
        ((delegate* unmanaged[Stdcall]<IntPtr, uint>)vtbl[1])(unknown);
    }

    private static void ReleaseCom(ref IntPtr unknown)
    {
        if (unknown == IntPtr.Zero) return;
        var ptr = unknown;
        unknown = IntPtr.Zero;
        var vtbl = *(IntPtr**)ptr;
        ((delegate* unmanaged[Stdcall]<IntPtr, uint>)vtbl[2])(ptr);
    }

    public void Dispose()
    {
        DetachAndReleaseMemory(releaseEnvironment: true);
        FreeComHandler(ref envHandlerCom);
        FreeComHandler(ref ctrlHandlerCom);
        FreeComHandler(ref msgHandlerCom);
        FreeComHandler(ref newWinHandlerCom);
        FreeComHandler(ref captureHandlerCom);
        if (ReferenceEquals(current, this)) current = null;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ComHandlerBlock
    {
        public void* VtblPtr;
        public delegate* unmanaged[Stdcall]<IntPtr, Guid*, IntPtr*, int> QIFn;
        public delegate* unmanaged[Stdcall]<IntPtr, uint> AddRefFn;
        public delegate* unmanaged[Stdcall]<IntPtr, uint> ReleaseFn;
        public void* InvokeFn;
        public Guid TargetIid;
        public int RefCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct CoreWebView2Color(byte A, byte R, byte G, byte B);

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect { public int Left, Top, Right, Bottom; }

    [DllImport("*", ExactSpelling = true)]
    private static extern int CreateCoreWebView2EnvironmentWithOptions(
        IntPtr browserExecutableFolder, IntPtr userDataFolder, IntPtr environmentOptions, IntPtr environmentCreatedHandler);

    [DllImport("user32.dll")]
    private static extern bool GetClientRect(IntPtr hwnd, out NativeRect rect);

    [DllImport("ole32.dll")]
    private static extern void CoTaskMemFree(IntPtr pv);

    [DllImport("shlwapi.dll", CharSet = CharSet.Unicode)]
    private static extern int SHCreateStreamOnFileEx(string pszFile, uint grfMode, uint dwAttributes, bool fCreate, IntPtr pstmTemplate, out IntPtr ppstm);
}
