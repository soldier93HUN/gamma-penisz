using System.Collections.Concurrent;
using System.Runtime.InteropServices;

namespace GammaApp;

internal sealed class Win32SynchronizationContext(IntPtr hwnd, uint wakeMessage) : SynchronizationContext
{
    private readonly int mainThreadId = Environment.CurrentManagedThreadId;
    private readonly ConcurrentQueue<(SendOrPostCallback Callback, object? State)> queue = new();

    public override void Post(SendOrPostCallback d, object? state)
    {
        queue.Enqueue((d, state));
        PostMessage(hwnd, wakeMessage, IntPtr.Zero, IntPtr.Zero);
    }

    public override void Send(SendOrPostCallback d, object? state)
    {
        if (Environment.CurrentManagedThreadId == mainThreadId)
        {
            d(state);
            return;
        }
        using var done = new ManualResetEventSlim(false);
        Exception? captured = null;
        Post(_ =>
        {
            try { d(state); }
            catch (Exception ex) { captured = ex; }
            finally { done.Set(); }
        }, null);
        done.Wait();
        if (captured is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(captured).Throw();
    }

    public void Drain()
    {
        while (queue.TryDequeue(out var work))
            work.Callback(work.State);
    }

    public void Enqueue(Action action) => Post(static s => ((Action)s!)(), action);

    [DllImport("user32.dll", EntryPoint = "PostMessageW")]
    private static extern bool PostMessage(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);
}
