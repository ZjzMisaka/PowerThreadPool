using System;
using System.Threading;
using System.Threading.Tasks;
using PowerThreadPool;
using PowerThreadPool.Options;
using PowerThreadPool.Results;
using PowerThreadPool.Works;
using Xunit;

namespace UnitTest
{
    /// <summary>
    /// A work that has already started and then ends by cancellation must be reported as
    /// Failed. In PowerThreadPool, WorkStatus.Canceled only means "canceled before the
    /// work started", so a canceled Task produced by the work logic itself (for example a
    /// TaskCanceledException from an HttpClient timeout) is a failure, not a success.
    /// </summary>
    public class AsyncWorkCancellationTest
    {
        private const int TimeoutMs = 5000;

        /// <summary>
        /// Waits for completion regardless of the final state (canceled/faulted tasks make
        /// Task.Wait throw instead of returning true).
        /// </summary>
        private static bool WaitCompleted(Task task, int millisecondsTimeout = TimeoutMs)
        {
            try
            {
                return task.Wait(millisecondsTimeout);
            }
            catch (AggregateException)
            {
                return true;
            }
        }

        private static void AssertFailedWithTaskCanceled(
            bool? endedSucceeded,
            Exception endedException,
            ExecuteResultBase callbackResult,
            Task outTask)
        {
            Assert.False(endedSucceeded, "WorkEnded must not report a canceled async work as succeeded");
            Assert.IsType<TaskCanceledException>(endedException);
            Assert.NotNull(callbackResult);
            Assert.Equal(WorkStatus.Failed, callbackResult.Status);
            Assert.IsType<TaskCanceledException>(callbackResult.Exception);
            Assert.Throws<TaskCanceledException>(() => outTask.GetAwaiter().GetResult());
        }

        [Fact]
        public void TestNonGenericAsyncWorkCanceledWithoutAwaitIsFailed()
        {
            PowerPool powerPool = new PowerPool();

            bool? endedSucceeded = null;
            Exception endedException = null;
            ExecuteResultBase callbackResult = null;
            powerPool.WorkEnded += (s, e) =>
            {
                endedSucceeded = e.IsSucceeded;
                endedException = e.Exception;
            };

            powerPool.QueueWorkItem(async () =>
            {
                throw new OperationCanceledException();
            }, out Task task, new Action<ExecuteResultBase>(res => callbackResult = res));

            Assert.True(WaitCompleted(task), "out Task did not complete");
            powerPool.Wait();

            AssertFailedWithTaskCanceled(endedSucceeded, endedException, callbackResult, task);
            Assert.Equal(0, powerPool.AsyncWorkCount);
        }

        [Fact]
        public void TestNonGenericAsyncWorkCanceledAfterAwaitIsFailed()
        {
            PowerPool powerPool = new PowerPool();

            bool? endedSucceeded = null;
            Exception endedException = null;
            ExecuteResultBase callbackResult = null;
            powerPool.WorkEnded += (s, e) =>
            {
                endedSucceeded = e.IsSucceeded;
                endedException = e.Exception;
            };

            powerPool.QueueWorkItem(async () =>
            {
                await Task.Delay(10);
                throw new TaskCanceledException();
            }, out Task task, new Action<ExecuteResultBase>(res => callbackResult = res));

            Assert.True(WaitCompleted(task), "out Task did not complete");
            powerPool.Wait();

            AssertFailedWithTaskCanceled(endedSucceeded, endedException, callbackResult, task);
        }

        [Fact]
        public void TestNonGenericAsyncWorkAwaitingCanceledOperationIsFailed()
        {
            // Simulates an HttpClient timeout: the awaited operation is canceled by a
            // timeout token, so the work's Task ends up canceled.
            PowerPool powerPool = new PowerPool();

            bool? endedSucceeded = null;
            Exception endedException = null;
            ExecuteResultBase callbackResult = null;
            powerPool.WorkEnded += (s, e) =>
            {
                endedSucceeded = e.IsSucceeded;
                endedException = e.Exception;
            };

            powerPool.QueueWorkItem(async () =>
            {
                using (CancellationTokenSource cts = new CancellationTokenSource(10))
                {
                    await Task.Delay(TimeoutMs, cts.Token);
                }
            }, out Task task, new Action<ExecuteResultBase>(res => callbackResult = res));

            Assert.True(WaitCompleted(task), "out Task did not complete");
            powerPool.Wait();

            AssertFailedWithTaskCanceled(endedSucceeded, endedException, callbackResult, task);
        }

        [Fact]
        public void TestNonGenericAsyncWorkReturningCanceledTaskIsFailed()
        {
            PowerPool powerPool = new PowerPool();

            bool? endedSucceeded = null;
            Exception endedException = null;
            ExecuteResultBase callbackResult = null;
            powerPool.WorkEnded += (s, e) =>
            {
                endedSucceeded = e.IsSucceeded;
                endedException = e.Exception;
            };

            CancellationToken canceled = new CancellationToken(true);
            powerPool.QueueWorkItem(
                () => Task.FromCanceled(canceled),
                out Task task,
                new Action<ExecuteResultBase>(res => callbackResult = res));

            Assert.True(WaitCompleted(task), "out Task did not complete");
            powerPool.Wait();

            AssertFailedWithTaskCanceled(endedSucceeded, endedException, callbackResult, task);
        }

        [Fact]
        public void TestGenericAsyncWorkCanceledWithoutAwaitIsFailed()
        {
            PowerPool powerPool = new PowerPool();

            bool? endedSucceeded = null;
            Exception endedException = null;
            ExecuteResult<int> callbackResult = null;
            powerPool.WorkEnded += (s, e) =>
            {
                endedSucceeded = e.IsSucceeded;
                endedException = e.Exception;
            };

            powerPool.QueueWorkItem<int>(async () =>
            {
                throw new OperationCanceledException();
#pragma warning disable CS0162
                return 1;
#pragma warning restore CS0162
            }, out Task<ExecuteResult<int>> task, new Action<ExecuteResult<int>>(res => callbackResult = res));

            Assert.True(WaitCompleted(task), "out Task did not complete");
            powerPool.Wait();

            AssertFailedWithTaskCanceled(endedSucceeded, endedException, callbackResult, task);
            Assert.Equal(0, powerPool.AsyncWorkCount);
        }

        [Fact]
        public void TestGenericAsyncWorkCanceledAfterAwaitIsFailed()
        {
            // The failure reason must be the cancellation exception itself,
            // not the AggregateException that Task.Result throws for a canceled task.
            PowerPool powerPool = new PowerPool();

            bool? endedSucceeded = null;
            Exception endedException = null;
            ExecuteResult<int> callbackResult = null;
            powerPool.WorkEnded += (s, e) =>
            {
                endedSucceeded = e.IsSucceeded;
                endedException = e.Exception;
            };

            powerPool.QueueWorkItem<int>(async () =>
            {
                using (CancellationTokenSource cts = new CancellationTokenSource(10))
                {
                    await Task.Delay(TimeoutMs, cts.Token);
                }
#pragma warning disable CS0162
                return 1;
#pragma warning restore CS0162
            }, out Task<ExecuteResult<int>> task, new Action<ExecuteResult<int>>(res => callbackResult = res));

            Assert.True(WaitCompleted(task), "out Task did not complete");
            powerPool.Wait();

            AssertFailedWithTaskCanceled(endedSucceeded, endedException, callbackResult, task);
        }

        [Fact]
        public void TestAsyncWorkCanceledRaisesErrorOccurred()
        {
            PowerPool powerPool = new PowerPool(new PowerPoolOption { ShouldStoreResult = true });

            Exception errorException = null;
            WorkID errorId = null;
            powerPool.ErrorOccurred += (s, e) =>
            {
                errorException = e.Exception;
                errorId = e.ID;
            };

            WorkID id = powerPool.QueueWorkItem(async () =>
            {
                await Task.Delay(10);
                throw new OperationCanceledException();
            }, out Task task);

            Assert.True(WaitCompleted(task), "out Task did not complete");
            powerPool.Wait();

            Assert.IsType<TaskCanceledException>(errorException);
            Assert.Equal(id, errorId);
            Assert.Equal(WorkStatus.Failed, powerPool.Fetch(id).Status);
        }

        [Fact]
        public void TestAsyncWorkHandlingCancellationItselfStillSucceeds()
        {
            // The work observes the cancellation and returns normally:
            // it really did succeed, so it must not be reported as failed.
            PowerPool powerPool = new PowerPool();

            bool? endedSucceeded = null;
            ExecuteResultBase callbackResult = null;
            powerPool.WorkEnded += (s, e) => endedSucceeded = e.IsSucceeded;

            powerPool.QueueWorkItem(async () =>
            {
                try
                {
                    await Task.Delay(10);
                    throw new OperationCanceledException();
                }
                catch (OperationCanceledException)
                {
                }
            }, out Task task, new Action<ExecuteResultBase>(res => callbackResult = res));

            Assert.True(WaitCompleted(task), "out Task did not complete");
            powerPool.Wait();

            Assert.True(endedSucceeded, "a work that handled cancellation itself must still succeed");
            Assert.NotNull(callbackResult);
            Assert.Equal(WorkStatus.Succeeded, callbackResult.Status);
            task.GetAwaiter().GetResult();
        }
    }
}
