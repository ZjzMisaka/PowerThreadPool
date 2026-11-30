using System;
using System.Collections.Concurrent;
using System.Threading;
using System.Threading.Tasks;
using PowerThreadPool.Constants;
using PowerThreadPool.Helpers.LockFree;
using PowerThreadPool.Works;

namespace PowerThreadPool.Helpers.Asynchronous
{
    internal class PowerPoolSynchronizationContext<TResult> : SynchronizationContext
    {
        private class ContinuationState
        {
            internal SendOrPostCallback _callback;
            internal object _state;
        }

        private readonly PowerPool _powerPool;
        private readonly WorkFunc<TResult> _work;
        private volatile Task<TResult> _originalTask;
        private int _done = 0;

        private readonly Func<TResult> _cachedContinuation;
        private readonly Func<bool> _cachedBeforeStop;

        private ContinuationState _slot;
        private ConcurrentQueue<ContinuationState> _overflow;
        private int _drainScheduled;

        internal PowerPoolSynchronizationContext(PowerPool powerPool, WorkFunc<TResult> work)
        {
            _powerPool = powerPool;
            _work = work;
            _cachedContinuation = RunContinuation;
            _cachedBeforeStop = BeforeStop;
        }

        internal void SetTask(Task<TResult> originalTask)
        {
            _originalTask = originalTask;
        }

        private bool BeforeStop()
        {
            _work.AllowEventsAndCallback = true;
            return true;
        }

        public override void Post(SendOrPostCallback d, object state)
        {
            if (_work.ExecuteResultBase != null)
            {
                // The work has already been finalized (e.g. stopped or force-stopped).
                // The continuation must not be silently dropped: it may complete a Task
                // that user code is waiting on. Run it on the CLR thread pool, detached
                // from this pool's scheduling (which would no longer drain it).
                ThreadPool.QueueUserWorkItem(_ => d(state));
                return;
            }

            EnqueuePost(d, state);

            if (Interlocked.CompareExchange(ref _drainScheduled, 1, 0) == 0)
            {
                _work.SetFunction(_cachedContinuation, false);
                _work.IsCurrentDone = false;
                _work._canCancel.TrySet(Constants.CanCancel.Allowed, Constants.CanCancel.NotAllowed);

                Worker worker = _work.Worker;
                if (worker != null
                    && worker._canGetWork.TrySet(Constants.CanGetWork.NotAllowed, Constants.CanGetWork.Allowed))
                {
                    if (worker._workerState == WorkerStates.Running && !_work.LongRunning)
                    {
                        worker.SetWork(_work, true);
                    }
                    else
                    {
                        worker._canGetWork.InterlockedValue = Constants.CanGetWork.Allowed;
                        _powerPool.SetWork(_work, true);
                    }
                }
                else
                {
                    _powerPool.SetWork(_work, true);
                }
            }
        }

        internal void EnqueuePost(SendOrPostCallback d, object state)
        {
#if (NET45_OR_GREATER || NET5_0_OR_GREATER)
            ContinuationState slot = Volatile.Read(ref _slot);
#else
            ContinuationState slot = Interlocked.CompareExchange(ref _slot, null, null);
#endif
            bool shouldEnqueueOverflow = false;
            bool slotIsNull = slot == null;
            if (slotIsNull)
            {
                slot = new ContinuationState
                {
                    _callback = d,
                    _state = state,
                };
                shouldEnqueueOverflow = Interlocked.CompareExchange(ref _slot, slot, null) != null;
            }
            if (!slotIsNull || shouldEnqueueOverflow)
            {
                EnqueueOverflow(d, state);
            }
        }

        internal void EnqueueOverflow(SendOrPostCallback d, object state)
        {
            ConcurrentQueue<ContinuationState> overflow = _overflow;
            if (overflow == null)
            {
                overflow = new ConcurrentQueue<ContinuationState>();
                if (Interlocked.CompareExchange(ref _overflow, overflow, null) != null)
                {
                    overflow = _overflow;
                }
            }
            overflow.Enqueue(new ContinuationState
            {
                _callback = d,
                _state = state,
            });
        }

        private bool TryDequeuePost(out ContinuationState item)
        {
            ContinuationState slot = Interlocked.Exchange(ref _slot, null);
            if (slot != null)
            {
                item = slot;
                return true;
            }
            ConcurrentQueue<ContinuationState> overflow = _overflow;
            if (overflow != null && overflow.TryDequeue(out item))
            {
                return true;
            }
            item = null;
            return false;
        }

        private bool HasPendingPosts()
        {
#if (NET45_OR_GREATER || NET5_0_OR_GREATER)
            if (Volatile.Read(ref _slot) != null)
#else
            if (Interlocked.CompareExchange(ref _slot, null, null) != null)
#endif
            {
                return true;
            }
            ConcurrentQueue<ContinuationState> overflow = _overflow;
            return overflow != null && !overflow.IsEmpty;
        }

        private TResult RunContinuation()
        {
            TResult res = default;
            do
            {
                ContinuationState item;
                while (TryDequeuePost(out item))
                {
                    if (InvokeOne(item._callback, item._state, out TResult result))
                    {
                        res = result;
                    }
                }

#if (NET45_OR_GREATER || NET5_0_OR_GREATER)
                Volatile.Write(ref _drainScheduled, 0);
#else
                Interlocked.Exchange(ref _drainScheduled, 0);
#endif
            }
            while (HasPendingPosts() && Interlocked.CompareExchange(ref _drainScheduled, 1, 0) == 0);
            return res;
        }

        private bool InvokeOne(SendOrPostCallback d, object state, out TResult res)
        {
            SynchronizationContext prevCtx = SynchronizationContext.Current;
            SetSynchronizationContext(this);
            try
            {
                if (_work.AutoCheckStopOnAsyncTask)
                {
                    _powerPool.StopIfRequested(_cachedBeforeStop);
                }
                d(state);
                Task<TResult> originalTask = _originalTask;
                if (originalTask == null)
                {
                    // The continuation may start before SetTask publishes the task instance.
                    // This race is more likely to surface with awaits that force the continuation to be
                    // queued/posted asynchronously (e.g., Task.Yield()), since a plain await often just
                    // runs the continuation inline (synchronously) on the same thread.
                    Spinner.Start(() =>
                        (originalTask = _originalTask) != null, true);
                }
                Exception exception = TaskExceptionHelper.GetException(originalTask);
                if (exception != null)
                {
                    throw exception;
                }
                res = default;
                if (originalTask.IsCompleted && Interlocked.Exchange(ref _done, 1) == 0)
                {
                    _work.AllowEventsAndCallback = true;
                    res = originalTask.Result;
                    return true;
                }
                return false;
            }
            finally
            {
                SetSynchronizationContext(prevCtx);
            }
        }
    }
}
