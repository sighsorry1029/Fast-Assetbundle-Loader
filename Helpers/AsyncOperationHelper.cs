using System;
using System.Runtime.CompilerServices;
using UnityEngine;

namespace FastAssetBundleLoader.Helpers;

internal static class AsyncOperationHelper
{
    public static AsyncOperationAwaiter WaitCompletionAsync<T>(this T asyncOperation) where T : AsyncOperation
    {
        return new AsyncOperationAwaiter(asyncOperation);
    }

    internal sealed class AsyncOperationAwaiter : ICriticalNotifyCompletion
    {
        private AsyncOperation? m_AsyncOperation;
        private Action? m_Continuation;

        public AsyncOperationAwaiter(AsyncOperation asyncOperation)
        {
            m_AsyncOperation = asyncOperation;
            m_Continuation = null;
        }

        public AsyncOperationAwaiter GetAwaiter() => this;
        public bool IsCompleted => m_AsyncOperation == null || m_AsyncOperation.isDone;

        public void GetResult()
        {
            if (m_AsyncOperation != null)
            {
                m_AsyncOperation.completed -= OnCompleted;
                m_AsyncOperation = null;
            }

            m_Continuation = null;
        }

        public void OnCompleted(Action continuation)
        {
            UnsafeOnCompleted(continuation);
        }

        public void UnsafeOnCompleted(Action continuation)
        {
            if (continuation == null)
            {
                throw new ArgumentNullException(nameof(continuation));
            }

            m_Continuation = continuation;
            var asyncOperation = m_AsyncOperation ?? throw new InvalidOperationException("The operation has already completed.");
            asyncOperation.completed += OnCompleted;
        }

        private void OnCompleted(AsyncOperation asyncOperation)
        {
            asyncOperation.completed -= OnCompleted;
            m_AsyncOperation = null;

            var continuation = m_Continuation;
            m_Continuation = null;
            continuation?.Invoke();
        }
    }
}
