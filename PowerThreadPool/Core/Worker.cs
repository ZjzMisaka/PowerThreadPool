using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading;
using PowerThreadPool.Collections;
using PowerThreadPool.Constants;
using PowerThreadPool.EventArguments;
using PowerThreadPool.Exceptions;
using PowerThreadPool.Helpers;
using PowerThreadPool.Helpers.LockFree;
using PowerThreadPool.Helpers.Timers;
using PowerThreadPool.Options;
using PowerThreadPool.Results;
using PowerThreadPool.Works;

namespace PowerThreadPool
{
    /// <summary>
    /// A class used to execute tasks (WorkBase) submitted by the user.
    /// It manages the entire lifecycle of a WorkBase, with the exception that work stealing may hand it off to another Worker.
    ///
    /// The Worker contains a large number of orthogonal state machines based on InterlockedFlag. For details, please refer to:
    ///     https://github.com/ZjzMisaka/PowerThreadPool/wiki/State-Machine
    /// For the Worker's heuristic debounce algorithm, please refer to:
    ///     https://github.com/ZjzMisaka/PowerThreadPool/wiki/Heuristic-Debounce-Algorithm
    /// </summary>
    internal class Worker : IDisposable
    {
        [ThreadStatic]
        private static List<WorkBase> s_stolenListCache;
        [ThreadStatic]
        private static List<WorkBase> s_detainedListCache;

        private StatusPingPongChecker _statusPingPongChecker = new StatusPingPongChecker();
        internal InterlockedFlag<CanDispose> _canDispose = Constants.CanDispose.Allowed;
        internal InterlockedFlag<CanForceStop> _canForceStop = Constants.CanForceStop.Allowed;

        internal Thread _thread;

        internal int ID { get; set; }

        internal InterlockedFlag<WorkerStates> _workerState = WorkerStates.Idle;
        internal InterlockedFlag<CanGetWork> _canGetWork = Constants.CanGetWork.NotAllowed;
        internal InterlockedFlag<WorkHeldStates> _workHeldState = WorkHeldStates.NotHeld;
        internal InterlockedFlag<WorkStealability> _workStealability = Constants.WorkStealability.Allowed;

        private ConcurrentQueue<WorkBase> _workInbox;

        private IStealablePriorityCollection<WorkItemBase> _waitingWorkPriorityCollection;

        private DeferredActionTimer _killTimer;

        private ManualResetEventSlim _runSignal = new ManualResetEventSlim(false);

        internal WorkID WorkID => Work.ID;

        internal WorkBase Work { get; set; }

        private bool _killFlag = false;

        internal bool _isHelper = false;
        internal Worker _helpingWorker;
        internal Worker _helperWorker;
        internal Worker _baseHelpingWorker;

        private PowerPool _powerPool;

        internal bool LongRunning { get; set; }

        internal int _waitingWorkCount = 0;

        internal int WaitingWorkCount => _waitingWorkCount;
        private bool EnforceDequeOwnership => _enforceDequeOwnership;
        private bool _enforceDequeOwnership;
        private ThreadPriority _lastThreadPriority = ThreadPriority.Normal;
        private bool _lastIsBackground = true;

        internal Worker(PowerPool powerPool)
        {
            _powerPool = powerPool;

            _thread = new Thread(() =>
            {
                WorkerContext.s_current = this;

                try
                {
                    while (true)
                    {
                        SetKillTimer();

                        _runSignal.Wait();

                        if (_killFlag)
                        {
                            return;
                        }

                        while (true)
                        {
                            ExecuteWork();

                            if (Work.LongRunning)
                            {
                                Interlocked.Decrement(ref _powerPool._longRunningWorkerCount);
                                LongRunning = false;
                            }

                            if (_killFlag)
                            {
                                return;
                            }

                            if (!TryPrepareNextWork())
                            {
                                break;
                            }
                        }

                        // May be disposed at WorkerCountOutOfRange().
                        if (_canDispose == Constants.CanDispose.NotAllowed)
                        {
                            return;
                        }
                    }
                }
                catch (ThreadInterruptedException ex)
                {
                    ThreadInterrupted(ex);
                }
                finally
                {
                    WorkerContext.s_current = null;
                }
            });

            _waitingWorkPriorityCollection = QueueFactory();
            _enforceDequeOwnership = _waitingWorkPriorityCollection.EnforceDequeOwnership;
            if (EnforceDequeOwnership)
            {
                _workInbox = new ConcurrentQueue<WorkBase>();
            }

            ID = _thread.ManagedThreadId;
            _thread.IsBackground = true;
            _thread.Start();
        }

        internal Worker()
        {
            _isHelper = true;
        }

        internal void CheckIsPingedPong()
        {
            _statusPingPongChecker.CheckIsPingedPong();
        }

        internal void RunHelp(PowerPool powerPool, WorkBase work)
        {
            _powerPool = powerPool;
            ID = Thread.CurrentThread.ManagedThreadId;
            _helpingWorker = null;
            _workerState.InterlockedValue = WorkerStates.Running;
            if (_powerPool.GetCurrentThreadWorker(out _helpingWorker))
            {
                if (_helpingWorker._isHelper)
                {
                    _baseHelpingWorker = _helpingWorker._baseHelpingWorker;
                }
                else
                {
                    _baseHelpingWorker = _helpingWorker;
                }
            }

            if (_baseHelpingWorker != null)
            {
                _baseHelpingWorker._helperWorker = this;
            }

            Worker workerTemp = WorkerContext.s_current;
            WorkerContext.s_current = this;

            work._canCancel.InterlockedValue = CanCancel.NotAllowed;

            work.Worker = this;
            SetWorkToRun(work);
            Work = work;
            ExecuteWork();
            WorkerContext.s_current = workerTemp;

            _workerState.InterlockedValue = WorkerStates.Idle;

            if (_baseHelpingWorker != null)
            {
                _baseHelpingWorker._helperWorker = null;
                _baseHelpingWorker = null;
            }
            _helpingWorker = null;
        }

        private IStealablePriorityCollection<WorkItemBase> QueueFactory()
        {
            if (_powerPool.PowerPoolOption.CustomQueueFactory != null)
            {
                return _powerPool.PowerPoolOption.CustomQueueFactory();
            }
            else if (_powerPool.PowerPoolOption.QueueType == QueueType.Queue)
            {
                return new ConcurrentStealablePriorityQueue<WorkItemBase>(false);
            }
            else if (_powerPool.PowerPoolOption.QueueType == QueueType.Stack)
            {
                return new ConcurrentStealablePriorityStack<WorkItemBase>(false);
            }
            else
            {
                return new ConcurrentStealablePriorityDeque<WorkItemBase>(true, _thread);
            }
        }

        internal void ExecuteWork()
        {
            if (Work.TaskCompletionSource == null || Work.IsFirstAsyncWork)
            {
                _powerPool.OnWorkStarted(Work.ID);
            }

            ExecuteResultBase executeResult;
            bool isRetry = false;
            do
            {
                if (isRetry)
                {
                    BeforeRetry();
                }
                executeResult = ExecuteMain();
                InvokeEventsAndCallback(executeResult);
                isRetry = Work.ShouldImmediateRetry(executeResult);
            } while (isRetry);

            if (Work.ShouldRequeue(executeResult))
            {
                BeforeRetry();
                _powerPool.SetWork(Work);
            }
            else
            {
                WorkStatus status = WorkStatus.Succeeded;
                if (executeResult != null)
                {
                    status = executeResult.Status;
                }
                Work.SetTaskCompletionSource(status, executeResult);
                CleanUpAndSetSignalAfterExecute(executeResult);
            }
        }

        private void BeforeRetry()
        {
            Work.ResetBase();
            ++Work._retryCount;
            if (Work.TaskCompletionSource != null)
            {
                Work.Status = default;
                Work.AllowEventsAndCallback = false;
                Work._canSetTaskCompletionSource.InterlockedValue = CanSetTaskCompletionSource.Allowed;
            }
            Work._canCancel.InterlockedValue = CanCancel.Allowed;
        }

        private void InvokeEventsAndCallback(ExecuteResultBase executeResult)
        {
            if (executeResult == null)
            {
                // Work.AllowEventsAndCallback == false
                return;
            }
            if (executeResult.Status == WorkStatus.Stopped)
            {
                _powerPool.InvokeWorkStoppedEvent(executeResult);
            }
            else
            {
                _powerPool.InvokeWorkEndedEvent(executeResult);
            }
            if (Work.AllowEventsAndCallback)
            {
                Work.InvokeCallback(executeResult, _powerPool.PowerPoolOption);
            }
        }

        private void CleanUpAndSetSignalAfterExecute(ExecuteResultBase executeResult)
        {
            if (executeResult == null && !Work.AllowEventsAndCallback)
            {
                // Async continuation cleanup ordering race: a non-final
                // continuation can run its cleanup after the final continuation already
                // finalized the work. executeResult is null and AllowEventsAndCallback was
                // never set for this continuation, so the finalization state, IsCurrentDone
                // and the wait signal are owned by the final continuation, bail out here.
                return;
            }
            bool finalizeWork = false;
            if (Work.AllowEventsAndCallback
                && (finalizeWork = Work._canFinalizeWork.TrySet(CanFinalizeWork.NotAllowed, CanFinalizeWork.Allowed) == true))
            {
                // A lazily-skipped success result arrives as null with AllowEventsAndCallback == true:
                // the work status carries the outcome for the finalization callbacks.
                _powerPool.WorkCallbackEnd(Work, executeResult != null ? executeResult.Status : Work.Status);
                Work.IsDone = true;
                // Pair with the publish-then-check in Work.Wait: the waiter publishes WaitSignal before
                // it reads IsDone, so this side must make IsDone visible before it reads WaitSignal.
                // Without it both sides can miss each other (store-buffering) and the waiter blocks
                // forever on an event that will never be signaled, even though IsDone is true.
                Thread.MemoryBarrier();
            }

            Work.IsCurrentDone = true;

            if (Work.WaitSignal != null && Work.TaskCompletionSource == null)
            {
                Work.WaitSignal.Set();
            }

            if (Work.TaskCompletionSource != null && finalizeWork)
            {
                if (Work.WaitSignal != null)
                {
                    Work.WaitSignal.Set();
                }

                Interlocked.Decrement(ref _powerPool._asyncWorkCount);
            }
        }

        private void ThreadInterrupted(ThreadInterruptedException ex)
        {
            _canGetWork.InterlockedValue = Constants.CanGetWork.Disabled;

            if (_workerState.TrySet(WorkerStates.ToBeDisposed, WorkerStates.Idle, out WorkerStates origWorkState))
            {
                Interlocked.Decrement(ref _powerPool._idleWorkerCount);
            }

            if (Work.LongRunning)
            {
                Interlocked.Decrement(ref _powerPool._longRunningWorkerCount);
                LongRunning = false;
            }

            if (origWorkState == WorkerStates.Running)
            {
                Interlocked.Decrement(ref _powerPool._runningWorkerCount);
                _powerPool.InvokeRunningWorkerCountChangedEvent(false);
            }

            if (_powerPool._aliveWorkerDic.TryRemove(ID, out _))
            {
                Interlocked.Decrement(ref _powerPool._aliveWorkerCount);
            }
            if (Work.TaskCompletionSource != null)
            {
                Interlocked.Decrement(ref _powerPool._asyncWorkCount);
                Work.SetTaskCompletionSource(WorkStatus.ForceStopped, null);
            }

            ExecuteResultBase executeResult = Work.SetExecuteResult(null, ex, WorkStatus.ForceStopped);
            executeResult.ID = Work.ID;
            if (_powerPool.PowerPoolOption.EnableStatisticsCollection)
            {
                executeResult.StartDateTime = Work.StartDateTime;
            }
            _powerPool.InvokeWorkStoppedEvent(executeResult);

            if (!ex.Data.Contains("ThrowedWhenExecuting"))
            {
                ex.Data.Add("ThrowedWhenExecuting", false);
            }
            Work.InvokeCallback(executeResult, _powerPool.PowerPoolOption);

            _powerPool.WorkCallbackEnd(Work, WorkStatus.ForceStopped);

            bool hasWaitingWork = RequeueAllWaitingWork(null);
            Work.IsDone = true;
            // Pair with the publish-then-check in Work.Wait, see CleanUpAndSetSignalAfterExecute.
            Thread.MemoryBarrier();

            if (Work.WaitSignal != null)
            {
                Work.WaitSignal.Set();
            }

            _powerPool.FillWorkerQueue();

            if (!hasWaitingWork)
            {
                _powerPool.CheckPoolIdle();
            }

            Dispose();
        }

        private bool WorkerCountOutOfRange(WorkBase work)
        {
            bool res = false;

            CanDeleteRedundantWorker origCanDeleteRedundantWorker = default;
            bool resCanDeleteRedundantWorker = false;
            CanGetWork origCanGetWork = default;
            bool resCanGetWork = false;
            WorkStealability origWorkStealability = default;
            bool resWorkStealability = false;

            if ((resCanDeleteRedundantWorker = _powerPool._canDeleteRedundantWorker.TrySet(CanDeleteRedundantWorker.NotAllowed, CanDeleteRedundantWorker.Allowed, out origCanDeleteRedundantWorker))
                && (resCanGetWork = _canGetWork.TrySet(Constants.CanGetWork.Disabled, Constants.CanGetWork.Allowed, out origCanGetWork))
                && (resWorkStealability = _workStealability.TrySet(Constants.WorkStealability.NotAllowed, Constants.WorkStealability.Allowed, out origWorkStealability)))
            {
                if (_powerPool.AliveWorkerCount - _powerPool.LongRunningWorkerCount <= _powerPool.PowerPoolOption.MaxThreads)
                {
                    _powerPool._canDeleteRedundantWorker.InterlockedValue = CanDeleteRedundantWorker.Allowed;
                    _canGetWork.InterlockedValue = Constants.CanGetWork.Allowed;
                }
                else if (_powerPool._aliveWorkerDic.TryRemove(ID, out _))
                {
                    _workerState.InterlockedValue = WorkerStates.ToBeDisposed;

                    Interlocked.Decrement(ref _powerPool._aliveWorkerCount);

                    _powerPool._canDeleteRedundantWorker.InterlockedValue = CanDeleteRedundantWorker.Allowed;

                    Interlocked.Decrement(ref _powerPool._runningWorkerCount);
                    _powerPool.InvokeRunningWorkerCountChangedEvent(false);

                    _powerPool.FillWorkerQueue();

                    bool hasWaitingWork = RequeueAllWaitingWork(work);
                    if (!hasWaitingWork)
                    {
                        _powerPool.CheckPoolIdle();
                    }

                    Dispose();

                    res = true;
                }
            }

            if (!res)
            {
                if (resCanDeleteRedundantWorker)
                {
                    _powerPool._canDeleteRedundantWorker.InterlockedValue = origCanDeleteRedundantWorker;
                }
                if (resCanGetWork)
                {
                    _canGetWork.InterlockedValue = origCanGetWork;
                }
                if (resWorkStealability)
                {
                    _workStealability.InterlockedValue = origWorkStealability;
                }
            }
            return res;
        }

        private bool RequeueAllWaitingWork(WorkBase work)
        {
            bool hasWaitingWork = false;
            if (work != null && !work.IsDone && work._canCancel.TrySet(CanCancel.Allowed, CanCancel.NotAllowed))
            {
                _powerPool.SetWork(work);
                hasWaitingWork = true;
            }
            WorkBase workBase;
            while ((workBase = GetNotCanceledWork()) != null)
            {
                _powerPool.SetWork(workBase);
                hasWaitingWork = true;
            }
            return hasWaitingWork;
        }

        private void SetKillTimer()
        {
            DestroyThreadOption destroyThreadOption = _powerPool.PowerPoolOption.DestroyThreadOption;

            if (destroyThreadOption != null && destroyThreadOption.KeepAliveTime != 0)
            {
                if (_killTimer == null)
                {
                    _killTimer = new DeferredActionTimer(() => { TryDisposeSelf(true); });
                }
                _killTimer.Set(destroyThreadOption.KeepAliveTime);
            }
            else if (destroyThreadOption == null && _killTimer != null)
            {
                _killTimer.Cancel();
            }
        }

        private ExecuteResultBase ExecuteMain()
        {
            ExecuteResultBase executeResult = null;
            DateTime runDateTime = default;
            try
            {
                if (_powerPool.PowerPoolOption.EnableStatisticsCollection)
                {
                    runDateTime = DateTime.UtcNow;
                    if (Work.TaskCompletionSource == null || Work.IsFirstAsyncWork)
                    {
                        Work.StartDateTime = runDateTime;
                        Interlocked.Increment(ref _powerPool._startCount);
                        Interlocked.Add(ref _powerPool._queueTime, (long)(runDateTime - Work.QueueDateTime).TotalMilliseconds);
                    }
                }
                object result = Work.Execute();

                AppendDuration(runDateTime);

                if (Work.AllowEventsAndCallback)
                {
                    if (Work.ExecuteResultBase != null)
                    {
                        executeResult = Work.ExecuteResultBase;
                        SetStatisticsCollection(executeResult, Work.StartDateTime);
                    }
                    else if (Work.NeedsExecuteResult || Work._resultRequested)
                    {
                        executeResult = Work.SetExecuteResult(result, null, WorkStatus.Succeeded);
                        SetStatisticsCollection(executeResult, Work.StartDateTime);
                    }
                    else
                    {
                        Work._lastResult = result;
                        Work.Status = WorkStatus.Succeeded;
                    }
                }
            }
            catch (ThreadInterruptedException ex)
            {
                if (!ex.Data.Contains("ThrowedWhenExecuting"))
                {
                    ex.Data.Add("ThrowedWhenExecuting", true);
                }
                throw;
            }
            catch (WorkStopException ex)
            {
                // If the incoming asynchronous work doesn't execute await,
                // and is stopped mid-execution,
                // then AllowEventsAndCallback may not be set to true.
                Work.AllowEventsAndCallback = true;

                executeResult = Work.SetExecuteResult(null, ex, WorkStatus.Stopped);
                SetStatisticsCollection(executeResult, Work.StartDateTime);
            }
            catch (Exception ex)
            {
                // If the incoming asynchronous work doesn't execute await,
                // and terminates by throwing an exception during execution,
                // then AllowEventsAndCallback may not be set to true
                Work.AllowEventsAndCallback = true;

                executeResult = Work.SetExecuteResult(null, ex, WorkStatus.Failed);
                executeResult.ID = Work.ID;
                _powerPool.OnWorkErrorOccurred(ex, ErrorSource.WorkLogic, executeResult);
            }
#if DEBUG
            Spinner.Start(() => _workHeldState == WorkHeldStates.NotHeld, true);
#else
            while (true)
            {
                if (_workHeldState == WorkHeldStates.NotHeld)
                {
                    break;
                }
                Spinner.SpinOnce();
            }
#endif
            Work.Worker = null;
            if (Work.AllowEventsAndCallback && executeResult != null)
            {
                executeResult.ID = Work.ID;
            }

            return executeResult;
        }

        private void SetStatisticsCollection(ExecuteResultBase executeResult, DateTime runDateTime)
        {
            if (_powerPool.PowerPoolOption.EnableStatisticsCollection)
            {
                executeResult.Duration = Work.Duration;
                executeResult.StartDateTime = runDateTime;
            }
        }

        private void AppendDuration(DateTime runDateTime)
        {
            if (_powerPool.PowerPoolOption.EnableStatisticsCollection)
            {
                long duration = (long)(DateTime.UtcNow - runDateTime).TotalMilliseconds;
                Work.Duration += duration;
            }
        }

        // Due to the unreliability of Thread.Interrupt(), forced stop functionality should be avoided as much as possible.
        // However, due to requirements, PowerThreadPool still provides this feature, with a warning in the documentation.
        // Although the PowerThreadPool will catch ThreadInterruptedException to ensure its own operation,
        // it cannot guarantee that business logic will not encounter unexpected issues as a result.
        internal void ForceStop()
        {
            if (_workerState == WorkerStates.Running)
            {
                if (_thread != null)
                {
                    _thread.Interrupt();
                }
            }
            else
            {
                _canForceStop.InterlockedValue = Constants.CanForceStop.Allowed;
            }
        }

        internal void SetWork(WorkBase work, bool shouldSetCanGetWork)
        {
            _powerPool.SetWorkOwner(work);

            work.Worker = this;
            Interlocked.Increment(ref _waitingWorkCount);
            if (_workerState.TrySet(WorkerStates.Running, WorkerStates.Idle, out WorkerStates originalWorkerState))
            {
                Interlocked.Decrement(ref _powerPool._idleWorkerCount);
            }

            if (_killTimer != null)
            {
                _killTimer.Cancel();
            }

            if (shouldSetCanGetWork)
            {
                _canGetWork.InterlockedValue = Constants.CanGetWork.Allowed;
            }

            if (originalWorkerState == WorkerStates.Idle)
            {
                Interlocked.Increment(ref _powerPool._runningWorkerCount);
                _powerPool.InvokeRunningWorkerCountChangedEvent(true);

                if (!work._canCancel.TrySet(CanCancel.NotAllowed, CanCancel.Allowed))
                {
                    Interlocked.Decrement(ref _waitingWorkCount);
                    work = null;

                    AssignWork(null);
                    return;
                }

                if (_powerPool.AliveWorkerCount - _powerPool.LongRunningWorkerCount > _powerPool.PowerPoolOption.MaxThreads)
                {
                    if (WorkerCountOutOfRange(work))
                    {
                        if (work != null)
                        {
                            Interlocked.Decrement(ref _waitingWorkCount);
                        }
                        return;
                    }
                }

                if (_killTimer != null)
                {
                    _killTimer.Cancel();
                }

                SetWorkToRun(work);
                Interlocked.Decrement(ref _waitingWorkCount);

                _runSignal.Set();
            }
            else
            {
                if (EnforceDequeOwnership && Thread.CurrentThread.ManagedThreadId != _thread.ManagedThreadId)
                {
                    _workInbox.Enqueue(work);
                }
                else
                {
                    _waitingWorkPriorityCollection.Set(work, work.WorkPriority);
                }

                CheckIfWorkerIsToBeDisposed();
            }
        }

        /// <summary>
        /// Before WorkerState is set to WorkerStates.ToBeDisposed, together with other atomic states such as CanGetWork,
        /// it ensures the timing and thread safety along the normal execution path.
        /// At the same time, using an idea similar to double-checked locking, after the optimistic check
        /// and atomic state transition, it performs reverification (and draining).
        /// The timing analysis is as follows: 
        /// 
        /// Although it has never occurred, the following sequence is theoretically possible:
        /// 1. This Worker is taken out from _aliveWorkerDic and a work is enqueued.
        /// 2. For some reason, the Worker is removed from _aliveWorkerDic and is about to be disposed.
        /// 3. The work is actually enqueued.
        ///
        /// Another possible sequence:
        /// During work enqueue, due to WorkerCountOutOfRange,
        /// this Worker enters the pending disposal logic (WorkerState.InterlockedValue == WorkerStates.ToBeDisposed),
        /// and after that logic completes, the work is actually enqueued.
        /// This would cause the work to be lost and the thread pool would never terminate.
        ///
        /// Therefore, we perform one more check after the work is actually enqueued.
        /// </summary>
        private void CheckIfWorkerIsToBeDisposed()
        {
            if (_workerState.InterlockedValue == WorkerStates.ToBeDisposed)
            {
                RequeueAllWaitingWork(Work);
            }
        }

        internal List<WorkBase> Steal(int count)
        {
            List<WorkBase> stolenList = null;

            bool isContinue = true;
            while ((stolenList == null || stolenList.Count < count) && isContinue)
            {
                isContinue = false;

                WorkBase stolenWork = Steal();

                if (stolenWork != null)
                {
                    Interlocked.Decrement(ref _waitingWorkCount);
                    stolenWork.Worker = null;
                    if (stolenList == null)
                    {
                        stolenList = s_stolenListCache ?? (s_stolenListCache = new List<WorkBase>());
                        stolenList.Clear();
                    }
                    stolenList.Add(stolenWork);

                    isContinue = true;
                }
            }

            return stolenList;
        }

        internal bool TryStealOne(out WorkBase work)
        {
            work = Steal();
            if (work != null)
            {
                Interlocked.Decrement(ref _waitingWorkCount);
                work.Worker = null;
                return true;
            }
            return false;
        }

        private bool TryPrepareNextWork()
        {
            WorkBase work = null;

            // In most cases, the loop will not iterate more than once.
            while (true)
            {
                if (_powerPool.AliveWorkerCount - _powerPool.LongRunningWorkerCount > _powerPool.PowerPoolOption.MaxThreads)
                {
                    if (WorkerCountOutOfRange(null))
                    {
                        return false;
                    }
                }

                work = Get();
                if (work != null)
                {
                    Interlocked.Decrement(ref _waitingWorkCount);
                }

                if (work == null && _powerPool.AliveWorkerCount <= _powerPool.PowerPoolOption.MaxThreads)
                {
                    List<WorkBase> stolenWorkList = StealWorksFromOtherWorker();
                    SetStolenWorkList(ref work, stolenWorkList, false);
                }

                if (work == null)
                {
                    if (TurnToIdle(ref work))
                    {
                        return false;
                    }
                }

                if (work == null)
                {
                    continue;
                }

                if (_killTimer != null)
                {
                    _killTimer.Cancel();
                }

                SetWorkToRun(work);

                return true;
            }
        }

        private void AssignWork(WorkBase work)
        {
            // In most cases, the loop will not iterate more than once.
            while (true)
            {
                if (_powerPool.AliveWorkerCount - _powerPool.LongRunningWorkerCount > _powerPool.PowerPoolOption.MaxThreads)
                {
                    if (WorkerCountOutOfRange(work))
                    {
                        if (work != null)
                        {
                            Interlocked.Decrement(ref _waitingWorkCount);
                        }
                        return;
                    }
                }

                if (work == null)
                {
                    work = Get();
                }
                if (work != null)
                {
                    Interlocked.Decrement(ref _waitingWorkCount);
                }

                if (work == null && _powerPool.AliveWorkerCount <= _powerPool.PowerPoolOption.MaxThreads)
                {
                    List<WorkBase> stolenWorkList = StealWorksFromOtherWorker();
                    SetStolenWorkList(ref work, stolenWorkList, false);
                }

                if (work == null)
                {
                    if (TurnToIdle(ref work))
                    {
                        return;
                    }
                }

                if (work == null)
                {
                    continue;
                }

                if (_killTimer != null)
                {
                    _killTimer.Cancel();
                }

                SetWorkToRun(work);

                _runSignal.Set();
                break;
            }
        }

        internal bool TryAssignWorkForNewWorker()
        {
            WorkBase work = null;

            List<WorkBase> stolenWorkList = StealWorksFromOtherWorker();
            return SetStolenWorkList(ref work, stolenWorkList, true);
        }

        private List<WorkBase> StealWorksFromOtherWorker()
        {
            Worker worker = null;
            int max = 0;

            // In most cases, the loop will not iterate more than once.
            // WorkStealingLoopMaxStep is automatically calculated from MaxThreads using a logarithmic formula to optimize loop performance for different thread pool sizes.
            // It limits the minimum number of steps for each loop iteration.
            // The number of loop steps will not exceed the length of the worker snapshot.
            // GetNextStartIndex is used to ensure that the starting point of each loop iteration varies as much as possible.
            PowerPoolOption powerPoolOption = _powerPool.PowerPoolOption;
            int workLoopMaxStep = powerPoolOption.WorkLoopMaxStep;
            Worker[] workers = _powerPool._aliveWorkerDic.GetSnapshot();
            int workerCount = workers.Length;
            if (workerCount == 0)
            {
                return null;
            }
            int start = _powerPool._aliveWorkerDic.GetNextStartIndex(workerCount);

            int step = 0;

            while (step < workerCount)
            {
                if (step >= workLoopMaxStep && worker != null)
                {
                    break;
                }
                Worker runningWorker = workers[(start + step) % workerCount];
                ++step;

                if (runningWorker._workerState != WorkerStates.Running || runningWorker.ID == ID)
                {
                    continue;
                }

                int waitingWorkCountTemp = runningWorker.WaitingWorkCount;
                if (waitingWorkCountTemp >= 1 && waitingWorkCountTemp > max)
                {
                    if (!runningWorker._workStealability.TrySet(Constants.WorkStealability.NotAllowed, Constants.WorkStealability.Allowed))
                    {
                        continue;
                    }
                    if (worker != null)
                    {
                        worker._workStealability.InterlockedValue = Constants.WorkStealability.Allowed;
                    }
                    max = waitingWorkCountTemp;
                    worker = runningWorker;
                }
            }

            _powerPool._aliveWorkerDic.ReportStepsTaken(step);

            return StealFromWorker(worker, max);
        }

        private List<WorkBase> StealFromWorker(Worker worker, int max)
        {
            if (worker != null)
            {
                int count = _powerPool.PowerPoolOption.StealOneWorkOnly ? 1 : (max == 1 ? 1 : max / 2);
                List<WorkBase> stolenWorkList = null;
                if (count > 0)
                {
                    stolenWorkList = worker.Steal(count);
                }
                worker._workStealability.InterlockedValue = Constants.WorkStealability.Allowed;
                return stolenWorkList;
            }
            return null;
        }

        private bool SetStolenWorkList(ref WorkBase work, List<WorkBase> stolenWorkList, bool newWorker)
        {
            bool res = false;
            if (stolenWorkList != null)
            {
                foreach (WorkBase stolenWork in stolenWorkList)
                {
                    res = true;
                    if (!newWorker && work == null && stolenWork._canCancel.TrySet(CanCancel.NotAllowed, CanCancel.Allowed))
                    {
                        work = stolenWork;
                        work.Worker = this;
                    }
                    else
                    {
                        SetWork(stolenWork, false);
                    }
                }
            }
            return res;
        }

        private bool TurnToIdle(ref WorkBase work)
        {
            if (_statusPingPongChecker.HasPingedPong)
            {
                work = TryGetWorkAgainOnPingedPong();

                if (work != null)
                {
                    Interlocked.Decrement(ref _waitingWorkCount);
                    return false;
                }
            }

            if (_canGetWork.TrySet(Constants.CanGetWork.ToBeDisabled, Constants.CanGetWork.Allowed))
            {
                work = Get();

                if (work != null)
                {
                    Interlocked.Decrement(ref _waitingWorkCount);

                    _canGetWork.TrySet(Constants.CanGetWork.Allowed, Constants.CanGetWork.ToBeDisabled);

                    return false;
                }
                else
                {
                    _runSignal.Reset();

                    PowerPoolOption powerPoolOption = _powerPool.PowerPoolOption;

                    Interlocked.Decrement(ref _powerPool._runningWorkerCount);
                    _powerPool.InvokeRunningWorkerCountChangedEvent(false);

                    DestroyThreadOption destroyThreadOption = powerPoolOption.DestroyThreadOption;

                    if (destroyThreadOption != null && destroyThreadOption.KeepAliveTime == 0 && _powerPool.IdleWorkerCount >= destroyThreadOption.MinThreads)
                    {
                        _canGetWork.TrySet(Constants.CanGetWork.Disabled, Constants.CanGetWork.ToBeDisabled);

                        List<WorkBase> waitingWorkList = ResetAllWaitingWorkWhenIdle();

                        if (waitingWorkList != null)
                        {
                            _workerState.InterlockedValue = WorkerStates.Idle;
                            Interlocked.Increment(ref _powerPool._idleWorkerCount);

                            foreach (WorkBase workBase in waitingWorkList)
                            {
                                SetWork(workBase, true);
                            }

                            _canGetWork.TrySet(Constants.CanGetWork.Allowed, Constants.CanGetWork.Disabled);
                        }
                        else
                        {
                            TryDisposeSelf(false);
                        }
                    }
                    else
                    {
                        _statusPingPongChecker.StartNewCheck();
                        if (destroyThreadOption != null && _powerPool.IdleWorkerCount >= destroyThreadOption.MinThreads)
                        {
                            SetKillTimer();
                        }

                        _workerState.InterlockedValue = WorkerStates.Idle;
                        Interlocked.Increment(ref _powerPool._idleWorkerCount);

                        List<WorkBase> waitingWorkList = ResetAllWaitingWorkWhenIdle();

                        if (waitingWorkList != null)
                        {
                            foreach (WorkBase workBase in waitingWorkList)
                            {
                                SetWork(workBase, true);
                            }

                            _canGetWork.TrySet(Constants.CanGetWork.Allowed, Constants.CanGetWork.ToBeDisabled);
                        }
                        else
                        {
                            if (_thread != null && !_lastIsBackground)
                            {
                                _thread.IsBackground = true;
                            }
                            _lastIsBackground = true;

                            _canGetWork.TrySet(Constants.CanGetWork.Allowed, Constants.CanGetWork.ToBeDisabled);

                            _powerPool._idleWorkerQueue.Enqueue(this);
                        }
                    }

                    _powerPool.CheckPoolIdle();

                    return true;
                }
            }
            else
            {
                return false;
            }
        }

        /// <summary>
        /// Before WorkerState is set to WorkerStates.Idle, together with other atomic states such as CanGetWork,
        /// it ensures the timing and thread safety along the normal execution path.
        /// At the same time, using an idea similar to double-checked locking, after the optimistic check
        /// and atomic state transition, it performs reverification (and draining).
        /// The timing analysis is as follows: 
        /// 
        /// After a Worker enters the Idle state, before allowing it to acquire a new Work,
        /// a "draining process" is performed.
        /// 
        /// There used to be a race here: a work item could be enqueued after the worker transitioned to Idle.
        /// The "Deque update" expanded the window in which this race can happen compared to before.
        /// Timing before the update:
        /// Path 2: Failed to get a Work; preparing to enter Idle state
        /// Path 2: Before entering, tries to get again; still fails
        /// Path 1: New Work is enqueued
        /// Path 1: Increments the waiting count
        /// Path 1: Changes the Work state (before: Running, after: remains Running)
        /// Path 2: Worker transitions to Idle state
        /// Timing after the update:
        /// Path 1: Increments the waiting count
        /// Path 2: Failed to get a Work; preparing to enter Idle state
        /// Path 2: Before entering, tries to get again; still fails
        /// Path 1: Changes the Work state (before: Running, after: remains Running)
        /// Path 2: Worker transitions to Idle state
        /// Path 1: New Work is enqueued
        /// Therefore, after transitioning to Idle, we must check the waiting count once more.
        /// An ABA is acceptable: even if the count changes to 1 and back to 0 during this period,
        /// it only means the Worker successfully processed that task.
        /// However, if the current count is not 0, we need to re-enqueue the unprocessed Work
        /// until the count returns to 0.
        /// </summary>
        private List<WorkBase> ResetAllWaitingWorkWhenIdle()
        {
            List<WorkBase> workList = null;
            WorkBase work = null;

            while (WaitingWorkCount > 0)
            {
                while ((work = Get()) != null)
                {
                    if (workList == null)
                    {
                        workList = s_detainedListCache ?? (s_detainedListCache = new List<WorkBase>());
                        workList.Clear();
                    }
                    Interlocked.Decrement(ref _waitingWorkCount);
                    work._canCancel.TrySet(CanCancel.Allowed, CanCancel.NotAllowed);
                    workList.Add(work);
                }
            }

            return workList;
        }

        private WorkBase TryGetWorkAgainOnPingedPong()
        {
            // When a Worker experiences a state "ping-pong"
            // (i.e., the time interval since it last entered the Idle state and was then awakened is less than the threshold),
            // perform a limited number of spins to fetch Work before transitioning to Idle.
            WorkBase work = null;
            _statusPingPongChecker.StartSpin();
            while (_statusPingPongChecker.SpinOnce() && work == null)
            {
                work = Get();
            }

            _statusPingPongChecker.HandleSpinRes(work != null);

            return work;
        }

        private void SetWorkToRun(WorkBase work)
        {
            TimeoutOption workTimeoutOption = work.WorkTimeoutOption;
            if (workTimeoutOption == null)
            {
                workTimeoutOption = _powerPool.PowerPoolOption.DefaultWorkTimeoutOption;
            }

            if (workTimeoutOption != null
                && (work.TaskCompletionSource == null || work.IsFirstAsyncWork)
                && work.ExecuteCount == 0)
            {
                if (work.TimeoutTimer == null)
                {
                    work.TimeoutTimer = new DeferredActionTimer();
                }
                if (work.TimeoutTimer != null)
                {
                    work.TimeoutTimer.Set(workTimeoutOption.Duration, () =>
                    {
                        _powerPool.OnWorkTimedOut(_powerPool, new WorkTimedOutEventArgs() { ID = work.ID });
                        if (workTimeoutOption.ShouldStop)
                        {
                            _powerPool.Stop(work.ID, workTimeoutOption.ForceStop);
                        }
                    });
                }
            }

            Work = work;
            LongRunning = work.LongRunning;

            if (_thread != null)
            {
                ThreadPriority threadPriority = work.ThreadPriority;
                if (threadPriority != _lastThreadPriority)
                {
                    _thread.Priority = threadPriority;
                    _lastThreadPriority = threadPriority;
                }
                bool isBackground = work.IsBackground;
                if (isBackground != _lastIsBackground)
                {
                    _thread.IsBackground = isBackground;
                    _lastIsBackground = isBackground;
                }
            }
        }

        internal void TryDisposeSelf(bool isIdle)
        {
            DestroyThreadOption destroyThreadOption = _powerPool.PowerPoolOption.DestroyThreadOption;
            if (destroyThreadOption == null)
            {
                return;
            }
            if (isIdle ? _powerPool.IdleWorkerCount > destroyThreadOption.MinThreads : _powerPool.IdleWorkerCount >= destroyThreadOption.MinThreads)
            {
                // ① There is a possibility that a worker may still obtain and execute work between the 
                // time the _killTimer triggers OnKillTimerElapsed and when CanGetWork is set to Disabled. 
                Spinner.Start(() =>
                {
                    _canGetWork.TrySet(Constants.CanGetWork.Disabled, Constants.CanGetWork.Allowed, out CanGetWork origValue);
                    // If situation ① occurs and _killTimer.Stop() has not yet been executed, the current state 
                    // of CanGetWork will be Disabled, although this is an extremely rare case.
                    // Therefore, SpinUntil will exit either when CanGetWork is successfully set from Allowed to Disabled, 
                    // or if the current state of CanGetWork is already Disabled.
                    return origValue == Constants.CanGetWork.Allowed || origValue == Constants.CanGetWork.Disabled;
                });

                bool stateSet = false;

                if (!isIdle || (stateSet = _workerState.TrySet(WorkerStates.ToBeDisposed, WorkerStates.Idle) == true))
                {
                    if (stateSet)
                    {
                        Interlocked.Decrement(ref _powerPool._idleWorkerCount);
                    }
                    Dispose();
                    // Although reaching this point means that WorkerState has been set from Idle to ToBeDisposed, 
                    // indicating that no work is currently running, there is still a possibility that situation ① has occurred, 
                    // and the work may have finished executing before WorkerState.TrySet was called.
                    // It is also an extremely rare case, but since this case is harmless, just ignore it.
                    return;
                }

                // Reaching this point means that WorkerState was not set from Idle to ToBeDisposed, 
                // indicating that situation ① has occurred and that work is currently running. 
                // Therefore, reset the CanGetWork. This is also an extremely rare case. 
                _canGetWork.TrySet(Constants.CanGetWork.Allowed, Constants.CanGetWork.Disabled);
            }
        }

        private void RemoveSelf()
        {
            if (_workerState.TrySet(WorkerStates.ToBeDisposed, WorkerStates.Idle))
            {
                Interlocked.Decrement(ref _powerPool._idleWorkerCount);
            }
            if (_powerPool._aliveWorkerDic.TryRemove(ID, out _))
            {
                Interlocked.Decrement(ref _powerPool._aliveWorkerCount);
            }
            Kill();
        }

        internal void Kill()
        {
            _killFlag = true;
            _runSignal.Set();
        }

        internal bool DiscardOneWork(out WorkBase discardWork)
        {
            discardWork = null;
            bool res = false;
            WorkBase work = Discard();
            if (work != null)
            {
                Interlocked.Decrement(ref _waitingWorkCount);
                if (work.TaskCompletionSource != null && !work.IsFirstAsyncWork)
                {
                    _powerPool.SetWork(work);
                    res = false;
                }
                else
                {
                    res = true;
                    discardWork = work;
                }
            }
            return res;
        }

        private WorkBase Get()
        {
            if (EnforceDequeOwnership && Thread.CurrentThread.ManagedThreadId == _thread.ManagedThreadId)
            {
                while (_workInbox.TryDequeue(out WorkBase work))
                {
                    _waitingWorkPriorityCollection.Set(work, work.WorkPriority);
                }
            }

            WorkBase waitingWork = _waitingWorkPriorityCollection.Get() as WorkBase;
            while (waitingWork != null && !waitingWork._canCancel.TrySet(CanCancel.NotAllowed, CanCancel.Allowed))
            {
                waitingWork = _waitingWorkPriorityCollection.Get() as WorkBase;
            }
            return waitingWork;
        }

        private WorkBase GetNotCanceledWork()
        {
            WorkBase waitingWork;
            do
            {
                waitingWork = _waitingWorkPriorityCollection.Get() as WorkBase;
            }
            while (WorkCancelNotAllowed(waitingWork));
            if (EnforceDequeOwnership && waitingWork == null)
            {
                do
                {
                    _workInbox.TryDequeue(out waitingWork);
                }
                while (WorkCancelNotAllowed(waitingWork));
            }
            return waitingWork;
        }

        private WorkBase Steal()
        {
            WorkBase waitingWork;
            do
            {
                waitingWork = _waitingWorkPriorityCollection.Steal() as WorkBase;
            }
            while (WorkCancelNotAllowed(waitingWork));
            if (EnforceDequeOwnership && waitingWork == null)
            {
                do
                {
                    _workInbox.TryDequeue(out waitingWork);
                }
                while (WorkCancelNotAllowed(waitingWork));
            }
            return waitingWork;
        }

        private WorkBase Discard()
        {
            WorkBase waitingWork;
            do
            {
                waitingWork = _waitingWorkPriorityCollection.Discard() as WorkBase;
            }
            while (WorkCancelNotAllowed(waitingWork));
            return waitingWork;
        }

        private bool WorkCancelNotAllowed(WorkBase waitingWork)
        {
            return waitingWork != null && waitingWork._canCancel.InterlockedValue == CanCancel.NotAllowed;
        }

        internal bool IsCancellationRequested()
        {
            return Work.ShouldStop;
        }

        /// <summary>
        /// Dispose the instance. 
        /// </summary>
        public void DisposeWithJoin()
        {
            Dispose(true);
            GC.SuppressFinalize(this);
        }

        /// <summary>
        /// Dispose the instance. 
        /// </summary>
        public void Dispose()
        {
            Dispose(false);
            GC.SuppressFinalize(this);
        }

        /// <summary>
        /// Dispose the instance
        /// </summary>
        /// <param name="join"></param>
        protected virtual void Dispose(bool join)
        {
            if (_canDispose.TrySet(Constants.CanDispose.NotAllowed, Constants.CanDispose.Allowed))
            {
                RemoveSelf();

                if (join)
                {
                    Kill();
                    if (_thread != null)
                    {
                        _thread.Join();
                    }
                }

                if (_killTimer != null)
                {
                    _killTimer.Dispose();
                }
            }
        }
    }
}
