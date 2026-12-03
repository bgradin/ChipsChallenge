using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;

namespace ChipShift64.Mac.Native;

/// <summary>Runs work on the AppKit main thread through the main dispatch queue, which keeps
/// draining while menus are tracked and modal panels run.</summary>
internal static unsafe class MainThread
{
    private const string System = "/usr/lib/libSystem.B.dylib";

    [DllImport(System)]
    private static extern void dispatch_async_f(nint queue, nint context, delegate* unmanaged<nint, void> work);

    [DllImport(System)]
    private static extern int pthread_main_np();

    private static readonly nint Queue = NativeLibrary.GetExport(NativeLibrary.Load(System), "_dispatch_main_q");

    public static bool IsCurrent => pthread_main_np() != 0;

    public static void Post(Action action) => dispatch_async_f(Queue, GCHandle.ToIntPtr(GCHandle.Alloc(action)), &Run);

    public static void Invoke(Action action) => Invoke(() =>
    {
        action();
        return 0;
    });

    /// <summary>Runs <paramref name="action"/> on the main thread and waits for its result.</summary>
    public static T Invoke<T>(Func<T> action)
    {
        if (IsCurrent)
        {
            return action();
        }

        T result = default!;
        ExceptionDispatchInfo? failure = null;
        using var done = new ManualResetEventSlim();
        Post(() =>
        {
            try
            {
                result = action();
            }
            catch (Exception error)
            {
                failure = ExceptionDispatchInfo.Capture(error);
            }
            finally
            {
                done.Set();
            }
        });
        done.Wait();
        failure?.Throw();
        return result;
    }

    [UnmanagedCallersOnly]
    private static void Run(nint context)
    {
        var handle = GCHandle.FromIntPtr(context);
        var action = (Action)handle.Target!;
        handle.Free();
        nint pool = ObjC.objc_autoreleasePoolPush();
        try
        {
            ObjC.Guard(action);
        }
        finally
        {
            ObjC.objc_autoreleasePoolPop(pool);
        }
    }
}

/// <summary>Lets async code started on the main thread continue there.</summary>
internal sealed class MainThreadSynchronizationContext : SynchronizationContext
{
    public override void Post(SendOrPostCallback callback, object? state) => MainThread.Post(() => callback(state));

    public override void Send(SendOrPostCallback callback, object? state) => MainThread.Invoke(() => callback(state));

    public override SynchronizationContext CreateCopy() => this;
}
