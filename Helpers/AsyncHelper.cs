using System;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

namespace FastAssetBundleLoader.Helpers;

internal static class AsyncHelper
{
    private static SynchronizationContext s_MainThreadContext = null!;
    private static int s_MainThreadId = -1;

    public static void InitializeMainThreadContext()
    {
        var context = SynchronizationContext.Current;
        if (context == null)
        {
            throw new InvalidOperationException("Unity SynchronizationContext is not available.");
        }

        s_MainThreadContext = context;
        s_MainThreadId = Thread.CurrentThread.ManagedThreadId;
    }

    public static void Schedule(Func<Task> work)
    {
        _ = Task.Run(async () =>
        {
            try
            {
                await work();
            }
            catch (Exception ex)
            {
                RuntimeHooks.Logger.LogError(ex);
            }
        });
    }

    public static SwitchToMainThreadAwaiter SwitchToMainThread() => new();
    public static SwitchToThreadPoolAwaiter SwitchToThreadPool() => new();

    internal readonly struct SwitchToMainThreadAwaiter : ICriticalNotifyCompletion
    {
        private static readonly SendOrPostCallback Callback = state => ((Action)state!).Invoke();

        public SwitchToMainThreadAwaiter GetAwaiter() => this;
        public bool IsCompleted => Thread.CurrentThread.ManagedThreadId == s_MainThreadId;
        public void GetResult()
        {
        }

        public void OnCompleted(Action continuation)
        {
            UnsafeOnCompleted(continuation);
        }

        public void UnsafeOnCompleted(Action continuation)
        {
            s_MainThreadContext.Post(Callback, continuation);
        }
    }

    internal readonly struct SwitchToThreadPoolAwaiter : ICriticalNotifyCompletion
    {
        private static readonly WaitCallback Callback = state => ((Action)state!).Invoke();

        public SwitchToThreadPoolAwaiter GetAwaiter() => this;
        public bool IsCompleted => false;
        public void GetResult()
        {
        }

        public void OnCompleted(Action continuation)
        {
            UnsafeOnCompleted(continuation);
        }

        public void UnsafeOnCompleted(Action continuation)
        {
            ThreadPool.UnsafeQueueUserWorkItem(Callback, continuation);
        }
    }
}
