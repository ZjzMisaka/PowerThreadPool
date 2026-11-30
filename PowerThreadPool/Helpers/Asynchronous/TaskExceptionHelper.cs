using System;
using System.Threading.Tasks;

namespace PowerThreadPool.Helpers.Asynchronous
{
    /// <summary>
    /// Extracts the exception that represents the outcome of a task.
    /// </summary>
    internal static class TaskExceptionHelper
    {
        internal static Exception GetException(Task task)
        {
            if (task.IsCanceled)
            {
                return new TaskCanceledException(task);
            }

            return task.Exception?.InnerException;
        }
    }
}
