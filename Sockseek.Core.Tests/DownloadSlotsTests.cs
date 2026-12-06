using Sockseek.Core.Transfers.Downloads;

namespace Tests.Core;

[TestClass]
public sealed class DownloadSlotsTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);

    [TestMethod]
    public async Task ForEachAsync_StartsSlotItemsInOrderAsSlotsAreGivenUp()
    {
        using var slots = new DownloadSlots(2);
        var started = new List<int>();
        var waiting = new SemaphoreSlim(0);
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        Task run = slots.ForEachAsync(
            Enumerable.Range(0, 6),
            item => item == 5 ? SlotNeed.None : SlotNeed.Job,
            _ => CancellationToken.None,
            async (item, slot) =>
            {
                lock (started) started.Add(item);
                waiting.Release();
                // Like a group whose search is over: it stops counting but is not done.
                if (item is 0 or 1) slot!.Release();
                await finish.Task;
                if (item == 0) throw new InvalidOperationException("expected");
            });

        // The item that needs no slot, the two that gave theirs up, and the two that took them over.
        for (int i = 0; i < 5; i++) Assert.IsTrue(await waiting.WaitAsync(Timeout));
        lock (started) CollectionAssert.AreEqual(new[] { 0, 1, 2, 3, 5 }, started.ToArray());

        finish.SetResult();
        var exception = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => run.WaitAsync(Timeout));
        Assert.AreEqual("expected", exception.Message);
        lock (started) CollectionAssert.AreEqual(new[] { 0, 1, 2, 3, 5, 4 }, started.ToArray());
    }

    [TestMethod]
    public async Task ForEachAsync_StartsPeerRequestsAtOnceAndServesThemInOrder()
    {
        using var slots = new DownloadSlots(1);
        var started = new CountdownEvent(5);
        var asked = new List<int>();
        var proceed = Enumerable.Range(0, 5)
            .Select(_ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).ToArray();
        var asking = new SemaphoreSlim(0);
        var firstAsks = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        Task run = slots.ForEachAsync(
            Enumerable.Range(0, 5),
            _ => SlotNeed.PeerRequest,
            _ => CancellationToken.None,
            async (item, slot) =>
            {
                started.Signal();
                // One gives its place up before asking, as a file found on disk does.
                if (item == 1) return;
                // The first is slow to ask, and keeps the place it was started with.
                if (item == 0) await firstAsks.Task;
                await slot!.AcquireAsync(CancellationToken.None);
                lock (asked) asked.Add(item);
                asking.Release();
                await proceed[item].Task;
            });

        Assert.IsTrue(started.Wait(Timeout), "Every item is started, and so visible, before any has a slot.");
        firstAsks.SetResult();
        foreach (int item in new[] { 0, 2, 3, 4 })
        {
            Assert.IsTrue(await asking.WaitAsync(Timeout));
            lock (asked) Assert.AreEqual(item, asked[^1]);
            proceed[item].SetResult();
        }
        await run.WaitAsync(Timeout);
        Assert.AreEqual(4, asked.Count);
    }

    [TestMethod]
    public async Task DiskPasses_TakeTurnsWithEachOtherOnly()
    {
        using var slots = new DownloadSlots(1);
        using var request = slots.NewPeerRequestSlot();
        await request.AcquireAsync(CancellationToken.None);

        using var pass = slots.NewDiskPassSlot();
        await pass.AcquireAsync(CancellationToken.None).AsTask().WaitAsync(Timeout);
        using var second = slots.NewDiskPassSlot();
        Task waits = second.AcquireAsync(CancellationToken.None).AsTask();
        Assert.IsFalse(waits.IsCompleted);
        pass.Release();
        await waits.WaitAsync(Timeout);
    }

    [TestMethod]
    public async Task RunAllAsync_ReportsItsSourceFailureOnceStartedWorkHasEnded()
    {
        var started = new SemaphoreSlim(0);
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int finished = 0;
        async IAsyncEnumerable<int> Source()
        {
            yield return 0;
            yield return 1;
            await Task.Yield();
            throw new InvalidOperationException("source");
        }

        Task run = DownloadSlots.RunAllAsync(Source(), async item =>
        {
            started.Release();
            await finish.Task;
            Interlocked.Increment(ref finished);
            if (item == 0) throw new InvalidOperationException("item");
        }, CancellationToken.None);

        for (int i = 0; i < 2; i++) Assert.IsTrue(await started.WaitAsync(Timeout));
        finish.SetResult();
        var exception = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => run.WaitAsync(Timeout));
        Assert.AreEqual("source", exception.Message);
        Assert.AreEqual(2, finished);
    }

    [TestMethod]
    public async Task ForEachAsync_RunsAnItemStoppedBeforeItsTurnWithoutASlot()
    {
        using var slots = new DownloadSlots(1);
        using var stopSecond = new CancellationTokenSource();
        var firstStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finishFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondRan = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var withSlot = new bool[4];

        Task run = slots.ForEachAsync(
            Enumerable.Range(0, 4),
            _ => SlotNeed.Job,
            // The last was stopped before the run, and finds a place free at its turn.
            item => item == 1 ? stopSecond.Token : new CancellationToken(canceled: item == 3),
            async (item, slot) =>
            {
                withSlot[item] = slot != null;
                if (item == 1) secondRan.SetResult();
                if (item != 0) return;
                firstStarted.SetResult();
                await finishFirst.Task;
            });

        await firstStarted.Task.WaitAsync(Timeout);
        stopSecond.Cancel();
        await secondRan.Task.WaitAsync(Timeout);
        finishFirst.SetResult();
        await run.WaitAsync(Timeout);

        CollectionAssert.AreEqual(new[] { true, false, true, false }, withSlot);
    }
}
