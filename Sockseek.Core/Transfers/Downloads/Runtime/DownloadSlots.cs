using System.Collections.Concurrent;
using System.Runtime.ExceptionServices;
using Sockseek.Core.Jobs;

namespace Sockseek.Core.Transfers.Downloads;

/// <summary>Which pool limits a job.</summary>
internal enum SlotNeed
{
    /// <summary>A container: its members wait, it does not.</summary>
    None,
    /// <summary>A job that has to find its source. It keeps the slot until it ends.</summary>
    Job,
    /// <summary>A job whose source is fixed. It keeps the slot only while asking the peer.</summary>
    PeerRequest,
}

/// <summary>
/// A place in one pool, which its holder may give up early and take again.
/// A place can be reserved ahead of use: reservations are served in the order
/// they were made, so work that starts together still asks in source order.
/// </summary>
internal sealed class WorkSlot(SemaphoreSlim pool) : IDisposable
{
    private readonly object gate = new();
    // The wait for the pool. It is never cancelled, only abandoned: an
    // abandoned wait returns its place as soon as it is granted.
    private Task? pendingWait;
    private bool held;

    /// <summary>Takes a place in line without waiting for it.</summary>
    public void Reserve()
    {
        lock (gate)
            if (!held) pendingWait ??= pool.WaitAsync();
    }

    public async ValueTask AcquireAsync(CancellationToken cancellationToken)
    {
        while (true)
        {
            Task wait;
            lock (gate)
            {
                if (held) return;
                wait = pendingWait ??= pool.WaitAsync();
            }
            try { await wait.WaitAsync(cancellationToken).ConfigureAwait(false); }
            catch (OperationCanceledException)
            {
                Release();
                throw;
            }
            lock (gate)
            {
                if (pendingWait != wait) continue;
                pendingWait = null;
                held = true;
                return;
            }
        }
    }

    /// <summary>Gives the place up. Releasing a slot that holds none does nothing, so every party that may hold it can.</summary>
    public void Release()
    {
        Task? abandoned;
        lock (gate)
        {
            abandoned = pendingWait;
            pendingWait = null;
            if (held)
            {
                held = false;
                pool.Release();
            }
        }
        abandoned?.ContinueWith(static (_, state) => ((SemaphoreSlim)state!).Release(), pool,
            CancellationToken.None, TaskContinuationOptions.OnlyOnRanToCompletion | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    public void Dispose() => Release();
}

/// <summary>
/// The limits on download work.
/// <para>
/// Job slots bound automated jobs, each from its search to its finished file.
/// A job waiting for its turn to search keeps its slot, so the search queue
/// stays short and searches from other lists and from people are not starved.
/// </para>
/// <para>
/// Peer-request slots bound what is being asked of peers at once: a file
/// request until the peer accepts or queues it, and a folder listing. Nothing
/// holds one while it waits in a peer's queue or receives a file. Peers pace
/// that, as in other Soulseek clients. Files are asked for in the order they
/// were started, so one chosen later is asked for after those before it.
/// </para>
/// <para>
/// Lists' passes over the disk take turns in a slot of their own.
/// </para>
/// </summary>
internal sealed class DownloadSlots(int concurrentJobs) : IDisposable
{
    private readonly SemaphoreSlim jobs = new(concurrentJobs);
    private readonly SemaphoreSlim peerRequests = new(concurrentJobs);
    private readonly SemaphoreSlim diskPasses = new(1);

    public WorkSlot NewSlot(SlotNeed need)
        => new(need == SlotNeed.Job ? jobs : peerRequests);

    public WorkSlot NewPeerRequestSlot() => new(peerRequests);

    /// <summary>Lists' passes over the disk take turns; they wait for no peer and no connection.</summary>
    public WorkSlot NewDiskPassSlot() => new(diskPasses);

    public async Task<T> WithPeerRequestSlotAsync<T>(CancellationToken cancellationToken, Func<Task<T>> action)
    {
        using var slot = NewPeerRequestSlot();
        await slot.AcquireAsync(cancellationToken).ConfigureAwait(false);
        return await action().ConfigureAwait(false);
    }

    /// <summary>
    /// Runs <paramref name="action"/> for every file of one folder at once, so
    /// that all are visible at once. Each file's place in the peer-request
    /// line is reserved in source order and is its <see cref="FileDownloadJob.RequestSlot"/>
    /// while it runs. One file's failure does not stop the others; the first
    /// is rethrown at the end.
    /// </summary>
    public Task ForEachFileAsync<T>(IEnumerable<T> items, Func<T, FileDownloadJob> file, Func<T, Task> action)
    {
        var running = new Running();
        foreach (T item in items as IReadOnlyList<T> ?? items.ToList())
        {
            var job = file(item);
            var slot = NewPeerRequestSlot();
            slot.Reserve();
            running.Start(async () =>
            {
                job.RequestSlot = slot;
                try { await action(item).ConfigureAwait(false); }
                finally
                {
                    job.RequestSlot = null;
                    slot.Release();
                }
            });
        }
        return running.WaitAsync();
    }

    /// <summary>
    /// Runs <paramref name="action"/> for every job of a list.
    /// <para>
    /// An item that needs a job slot starts when it has one, in source order,
    /// so jobs still waiting to search cost nothing. One stopped before its
    /// turn still runs, without a slot, to record that.
    /// </para>
    /// <para>
    /// An item that needs a peer-request slot starts at once, so that it is
    /// visible at once, with its place in line reserved in source order. It
    /// waits for the slot when it asks the peer.
    /// </para>
    /// The slot passed to the action is released when the action ends, or
    /// earlier by the action itself. Items that need none start at once. One
    /// item's failure does not stop the others; the first is rethrown at the end.
    /// </summary>
    public async Task ForEachAsync<T>(
        IEnumerable<T> items,
        Func<T, SlotNeed> need,
        Func<T, CancellationToken> stop,
        Func<T, WorkSlot?, Task> action)
    {
        var all = items as IReadOnlyList<T> ?? items.ToList();
        var needs = new SlotNeed[all.Count];
        List<T>? jobLane = null;
        for (int index = 0; index < all.Count; index++)
        {
            needs[index] = need(all[index]);
            if (needs[index] == SlotNeed.Job) (jobLane ??= []).Add(all[index]);
        }

        // The job lane starts at the first job's position, so that a job ahead
        // of a container takes its slot before that container's members.
        var running = new Running();
        for (int index = 0; index < all.Count; index++)
        {
            T item = all[index];
            if (needs[index] == SlotNeed.None)
            {
                running.Start(() => action(item, null));
            }
            else if (needs[index] == SlotNeed.PeerRequest)
            {
                var slot = NewPeerRequestSlot();
                slot.Reserve();
                running.Start(async () =>
                {
                    try { await action(item, slot).ConfigureAwait(false); }
                    finally { slot.Release(); }
                });
            }
            else if (jobLane is { } jobItems)
            {
                jobLane = null;
                running.Start(() => RunLaneAsync(jobItems, jobs, stop, action, running));
            }
        }

        await running.WaitAsync().ConfigureAwait(false);
    }

    private static async Task RunLaneAsync<T>(
        List<T> lane,
        SemaphoreSlim pool,
        Func<T, CancellationToken> stop,
        Func<T, WorkSlot?, Task> action,
        Running running)
    {
        foreach (T item in lane)
        {
            var slot = new WorkSlot(pool);
            bool stopped = false;
            try
            {
                // A free place is not taken for an item that was already stopped.
                var token = stop(item);
                stopped = token.IsCancellationRequested;
                if (!stopped) await slot.AcquireAsync(token).ConfigureAwait(false);
            }
            // A job that has already ended may have disposed its token source.
            catch (Exception e) when (e is OperationCanceledException or ObjectDisposedException) { stopped = true; }

            if (stopped)
            {
                await running.RunAsync(() => action(item, null)).ConfigureAwait(false);
                continue;
            }
            running.Start(async () =>
            {
                try { await action(item, slot).ConfigureAwait(false); }
                finally { slot.Release(); }
            });
        }
    }

    /// <summary>Runs <paramref name="action"/> for every item as it arrives, without a limit.</summary>
    public static async Task RunAllAsync<T>(
        IAsyncEnumerable<T> source,
        Func<T, Task> action,
        CancellationToken cancellationToken)
    {
        var running = new Running();
        ExceptionDispatchInfo? producerFailure = null;
        try
        {
            await foreach (T item in source.WithCancellation(cancellationToken).ConfigureAwait(false))
                running.Start(() => action(item));
        }
        catch (Exception exception)
        {
            producerFailure = ExceptionDispatchInfo.Capture(exception);
        }

        try { await running.WaitAsync().ConfigureAwait(false); }
        finally { producerFailure?.Throw(); }
    }

    public void Dispose()
    {
        jobs.Dispose();
        peerRequests.Dispose();
        diskPasses.Dispose();
    }

    /// <summary>Counts started work instead of keeping a task for every item.</summary>
    private sealed class Running
    {
        private readonly ConcurrentQueue<ExceptionDispatchInfo> failures = new();
        private readonly TaskCompletionSource done = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int count = 1;

        public void Start(Func<Task> work)
        {
            Interlocked.Increment(ref count);
            _ = RunCountedAsync(work);
        }

        private async Task RunCountedAsync(Func<Task> work)
        {
            try { await RunAsync(work).ConfigureAwait(false); }
            finally { Leave(); }
        }

        public async Task RunAsync(Func<Task> work)
        {
            try { await work().ConfigureAwait(false); }
            catch (Exception exception) { failures.Enqueue(ExceptionDispatchInfo.Capture(exception)); }
        }

        public async Task WaitAsync()
        {
            Leave();
            await done.Task.ConfigureAwait(false);
            if (failures.TryPeek(out var failure)) failure.Throw();
        }

        private void Leave()
        {
            if (Interlocked.Decrement(ref count) == 0) done.SetResult();
        }
    }
}
