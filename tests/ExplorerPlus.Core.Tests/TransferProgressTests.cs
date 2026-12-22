using System.Windows.Threading;
using ExplorerPlus.App.Services;

namespace ExplorerPlus.Core.Tests;

public class TransferProgressTests
{
    [Fact]
    public void Overall_progress_counts_finished_running_and_waiting_jobs() => RunSta(() =>
    {
        TransferJob? first = null, second = null;
        var firstDone = new TaskCompletionSource();
        var secondDone = new TaskCompletionSource();
        var reports = 0;
        void Count() => reports++;
        TransferQueue.Progressed += Count;
        try
        {
            // no known disk: they run one after the other
            _ = TransferQueue.Enqueue("a", "", [null], job => { first = job; return firstDone.Task; });
            _ = TransferQueue.Enqueue("b", "", [null], job => { second = job; return secondDone.Task; });
            PumpUntil(() => first is not null);
            Assert.Null(second);
            Assert.Equal(0, TransferQueue.Overall);

            first!.Report(0.5, false);
            Assert.Equal(0.25, TransferQueue.Overall, 3);
            first.Report(0.2, false);
            Assert.Equal(0.25, TransferQueue.Overall, 3);
            Assert.False(TransferQueue.HasErrors);
            first.Report(0.8, true);
            Assert.True(TransferQueue.HasErrors);
            Assert.Equal(3, reports);

            firstDone.SetResult();
            PumpUntil(() => second is not null);
            Assert.Equal(0.5, TransferQueue.Overall, 3);
            Assert.True(TransferQueue.HasErrors);

            secondDone.SetResult();
            PumpUntil(() => TransferQueue.Jobs.Count == 0);
            Assert.Equal(0, TransferQueue.Overall);
            Assert.False(TransferQueue.HasErrors);
        }
        finally
        {
            TransferQueue.Progressed -= Count;
            firstDone.TrySetResult();
            secondDone.TrySetResult();
        }
    });

    private static void PumpUntil(Func<bool> done)
    {
        var until = DateTime.UtcNow.AddSeconds(10);
        while (!done())
        {
            Assert.True(DateTime.UtcNow < until, "timed out");
            var frame = new DispatcherFrame();
            Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, () => frame.Continue = false);
            Dispatcher.PushFrame(frame);
        }
    }

    private static void RunSta(Action action)
    {
        Exception? error = null;
        var thread = new Thread(() =>
        {
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
            try { action(); }
            catch (Exception ex) { error = ex; }
            finally { Dispatcher.CurrentDispatcher.InvokeShutdown(); }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (error is not null) throw new Xunit.Sdk.XunitException(error.ToString());
    }
}
