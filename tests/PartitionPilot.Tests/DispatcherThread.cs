using System.Runtime.ExceptionServices;
using System.Windows.Threading;

namespace PartitionPilot.Tests;

/// <summary>
/// Runs an async test body on one STA thread with a dispatcher, the way the window runs view models. Without
/// an app, ActivityLog only takes entries on the thread that created it, and code that awaits real I/O would
/// otherwise resume on whichever pool thread finished it and log from there.
/// </summary>
internal static class DispatcherThread
{
    /// <summary>Runs the body with an ActivityLog made on that thread and rethrows whatever it threw.</summary>
    public static void Run(Func<ActivityLog, Task> body)
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                var dispatcher = Dispatcher.CurrentDispatcher;
                SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(dispatcher));
                var frame = new DispatcherFrame();
                var task = body(new ActivityLog());
                task.ContinueWith(_ => frame.Continue = false, TaskScheduler.Default);
                Dispatcher.PushFrame(frame);
                failure = task.Exception?.InnerException;
            }
            catch (Exception ex)
            {
                failure = ex;
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();

        if (failure is not null)
            ExceptionDispatchInfo.Throw(failure);
    }
}
