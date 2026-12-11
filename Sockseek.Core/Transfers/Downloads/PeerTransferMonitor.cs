using Sockseek.Core.Models;
using Soulseek;
using Sockseek.Core.Transfers.Downloads;
using Microsoft.Extensions.Logging.Abstractions;

namespace Sockseek.Core.Services;

/// <summary>
/// Watches each Soulseek peer-transfer call while it runs. It ends a transfer
/// that has gone stale, and asks the peer where each remotely queued download
/// stands, which is both the position to show and, for a hand-picked file,
/// the confirmation that lets it keep waiting. It also holds the hand-picked
/// files of a peer that cannot serve them for now, and decides when the peer
/// is asked again.
/// </summary>
internal sealed class PeerTransferMonitor
{
    private readonly ActiveDownloadTracker activeDownloads;
    private readonly TimeProvider timeProvider;
    private readonly ILogger<PeerTransferMonitor> logger;
    // Whether our own Soulseek session has failed for good.
    private readonly Func<bool> sessionEnded;
    private readonly object gate = new();
    private readonly Dictionary<Guid, Attempt> attempts = new();
    // Keep recent peer activity after an attempt completes, so queued same-user
    // siblings don't become stale the moment the active transfer leaves tracking.
    private readonly Dictionary<string, PeerActivity> peers = new(StringComparer.Ordinal);
    // Keep one pending wakeup, even if activity arrives between inspecting the
    // deadlines and waiting. Bursts update attempt facts without allocating a
    // completion source or leaving an old timeout armed for every update.
    private readonly SemaphoreSlim deadlinesChanged = new(0, 1);
    // When the scheduler will next look, as far as it knows. Thousands of
    // files can wait at once, and every look visits all of them, so the
    // scheduler is woken only for a deadline earlier than this one.
    private long? scheduledLook;
    // Nicotine+ asks for the position of every queued download at this rate.
    internal static readonly TimeSpan QueuePositionInterval = TimeSpan.FromMinutes(5);
    // Positions due within this time of each other are asked together, so that
    // thousands of queued files do not wake the scheduler one by one.
    private static readonly TimeSpan QueuePositionSlack = TimeSpan.FromSeconds(5);
    // How often a held peer is asked again, as in Nicotine+.
    internal static readonly TimeSpan PeerRetryInterval = TimeSpan.FromMinutes(3);
    // The fewest files asked of a peer whose queue had no room, as in Nicotine+.
    private const int MinQueueFullBatch = 5;
    private readonly Dictionary<string, PeerHold> holds = new(StringComparer.Ordinal);

    public PeerTransferMonitor(
        ActiveDownloadTracker activeDownloads,
        TimeProvider? timeProvider = null,
        ILogger<PeerTransferMonitor>? logger = null,
        Func<bool>? sessionEnded = null)
    {
        this.sessionEnded = sessionEnded ?? (static () => false);
        this.activeDownloads = activeDownloads;
        this.timeProvider = timeProvider ?? TimeProvider.System;
        this.logger = logger ?? NullLogger<PeerTransferMonitor>.Instance;
    }

    // Arms stale detection only for the Soulseek peer-transfer call. Search,
    // setup, fallback, organization, and on-complete work must stay outside this scope.
    // A stale transfer is cancelled as a whole, unless its caller ends the
    // request itself with endStaleRequest and keeps the download.
    internal async Task<T> WatchPeerTransferAsync<T>(
        ActiveDownload download,
        int maxStaleTimeMs,
        Func<PeerTransferActivity, Task<T>> transfer,
        ISoulseekClient? client = null,
        Action<int>? queuePositionChanged = null,
        Action? endStaleRequest = null)
    {
        ArgumentNullException.ThrowIfNull(download);
        ArgumentNullException.ThrowIfNull(transfer);

        var attemptId = BeginPeerTransfer(download, maxStaleTimeMs, client, queuePositionChanged, endStaleRequest);
        try
        {
            return await transfer(new PeerTransferActivity(this, attemptId));
        }
        finally
        {
            CompletePeerTransfer(attemptId);
        }
    }

    private Guid BeginPeerTransfer(ActiveDownload download, int maxStaleTimeMs, ISoulseekClient? client,
        Action<int>? queuePositionChanged, Action? endStaleRequest)
    {
        Attempt attempt;
        lock (gate)
        {
            string username = download.Target.Username;
            if (!peers.TryGetValue(username, out var peer)) peers.Add(username, peer = new PeerActivity());
            peer.AttemptCount++;
            peer.LastActivityTimestamp = timeProvider.GetTimestamp();
            attempt = new Attempt(Guid.NewGuid(), download, Math.Max(0, maxStaleTimeMs), peer, client, queuePositionChanged, endStaleRequest);
            attempts.Add(attempt.Id, attempt);
            LookByLocked(TimeSpan.FromMilliseconds(attempt.MaxStaleTimeMs));
        }

        return attempt.Id;
    }

    private void ReportState(Guid attemptId, Transfer transfer)
        => ReportActivity(attemptId, transfer);

    private void ReportProgress(Guid attemptId, Transfer transfer)
        => ReportActivity(attemptId, transfer);

    private void CompletePeerTransfer(Guid attemptId)
    {
        lock (gate)
            RemoveAttemptLocked(attemptId);
    }

    private bool RemoveAttemptLocked(Guid attemptId)
    {
        if (!attempts.Remove(attemptId, out var removed)) return false;
        string username = removed.Download.Target.Username;
        if (IsQueuedRemotely(removed)) removed.Peer.Queued--;
        // Preserve completed sibling activity only while this peer has queued work.
        if (--removed.Peer.AttemptCount == 0)
            peers.Remove(username);
        // A file the peer sent made room. One that left its queue unsent did
        // not show any: a refusal must not let the next file ask at once.
        if (removed.Peer.Queued == 0 && removed.Received) PeerHasRoomLocked(username);
        return true;
    }

    /// <summary>
    /// A peer whose hand-picked files are not requested for now. They wait
    /// here together, in the order they came, behind one timer for the peer.
    /// The hold lasts until the peer answers or nothing waits for it any more.
    /// </summary>
    private sealed class PeerHold(PeerWait reason, long started)
    {
        public readonly string Id = Guid.NewGuid().ToString("N")[..8];
        public readonly long Started = started;
        public readonly CancellationTokenSource Stop = new();
        public readonly Queue<TaskCompletionSource> Parked = new();
        public PeerWait Reason = reason;
        /// <summary>How many files to ask for at the next opportunity.</summary>
        public int Batch = 1;

        /// <summary>Whether a file still waits; drops the waits that were cancelled.</summary>
        public bool HasWaiters()
        {
            while (Parked.TryPeek(out var first) && first.Task.IsCompleted) Parked.Dequeue();
            return Parked.Count > 0;
        }

        public void Release(int count)
        {
            while (count > 0 && Parked.TryDequeue(out var wait))
                if (wait.TrySetResult()) count--;
        }
    }

    /// <summary>One hand-picked file's place among the files waiting for its peer.</summary>
    public PeerTurn TurnFor(ISoulseekClient client, string username) => new(this, client, username);

    internal sealed class PeerTurn(PeerTransferMonitor monitor, ISoulseekClient client, string username)
    {
        // The hold this file last waited in, until the peer has its request:
        // released from it, the file asks instead of waiting in it again.
        private PeerHold? releasedBy;
        private Task? wait;

        /// <summary>The wait that <see cref="Hold"/> began, if this file has not taken it yet.</summary>
        public Task? TakeWait()
        {
            lock (monitor.gate)
            {
                var taken = wait;
                wait = null;
                return taken;
            }
        }

        /// <summary>
        /// The wait for this file's turn if its peer is held, else null. Called
        /// when the file's turn to ask has come, so that files in line behind
        /// a refused one find the peer held.
        /// </summary>
        public Task? WaitIfHeld(CancellationToken cancellationToken)
        {
            lock (monitor.gate)
            {
                if (!monitor.holds.TryGetValue(username, out var hold) || hold == releasedBy) return null;
                releasedBy = hold;
                return monitor.ParkLocked(username, hold, cancellationToken);
            }
        }

        /// <summary>
        /// Holds the peer's hand-picked files after it could not serve this
        /// one, which waits with the others from this moment. A peer whose
        /// queue is full is asked for a few files when ours have left its
        /// queue, as Nicotine+ does; one that is offline or unreachable is
        /// tried with a single file every <see cref="PeerRetryInterval"/>,
        /// for as long as files wait for it.
        /// </summary>
        public void Hold(PeerWait reason, CancellationToken cancellationToken)
        {
            lock (monitor.gate)
            {
                if (!monitor.holds.TryGetValue(username, out var hold))
                {
                    monitor.holds.Add(username, hold = new PeerHold(reason, monitor.timeProvider.GetTimestamp()));
                    monitor.logger.LogDebug("Peer hold {HoldId} started: {Reason}", hold.Id, reason);
                    _ = monitor.RunHoldAsync(client, username, hold);
                }
                hold.Reason = reason;
                hold.Batch = reason == PeerWait.QueueFull
                    ? Math.Max(MinQueueFullBatch, monitor.peers.GetValueOrDefault(username)?.Queued ?? 0) : 1;
                releasedBy = hold;
                wait = monitor.ParkLocked(username, hold, cancellationToken);
            }
        }

        /// <summary>The peer has this file's request: a later failure is a new one.</summary>
        public void PeerHasRequest()
        {
            lock (monitor.gate) releasedBy = null;
        }
    }

    private Task ParkLocked(string username, PeerHold hold, CancellationToken cancellationToken)
    {
        var parked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        hold.Parked.Enqueue(parked);
        return WaitAsync();

        async Task WaitAsync()
        {
            using var registration = cancellationToken.Register(() =>
            {
                parked.TrySetCanceled(cancellationToken);
                lock (gate)
                {
                    if (holds.GetValueOrDefault(username) == hold && !hold.HasWaiters())
                        EndHoldLocked(username, hold, "no files wait");
                }
            });
            await parked.Task.ConfigureAwait(false);
        }
    }

    private void EndHoldLocked(string username, PeerHold hold, string outcome)
    {
        if (holds.GetValueOrDefault(username) != hold) return;
        holds.Remove(username);
        hold.Stop.Cancel();
        hold.Release(int.MaxValue);
        logger.LogDebug("Peer hold {HoldId} ended after {Duration}: {Outcome}",
            hold.Id, timeProvider.GetElapsedTime(hold.Started), outcome);
    }

    /// <summary>The peer replied to a request, whatever its answer: it is not unreachable.</summary>
    public void PeerAnswered(string username)
    {
        lock (gate) PeerAnsweredLocked(username);
    }

    // Files waiting for room in the peer's queue keep waiting.
    private void PeerAnsweredLocked(string username)
    {
        if (holds.TryGetValue(username, out var hold) && (hold.Reason != PeerWait.QueueFull || !hold.HasWaiters()))
            EndHoldLocked(username, hold, "the peer answered");
    }

    // Our files left the peer's queue, or one finished: there may be room.
    private void PeerHasRoomLocked(string username)
    {
        if (holds.TryGetValue(username, out var hold) && hold.Reason == PeerWait.QueueFull)
            hold.Release(hold.Batch);
    }

    private async Task RunHoldAsync(ISoulseekClient client, string username, PeerHold hold)
    {
        await Task.Yield();
        var stop = hold.Stop.Token;
        try
        {
            bool firstLook = true;
            while (true)
            {
                bool offline;
                lock (gate) offline = hold.Reason == PeerWait.Offline;
                // A peer reported offline may be back already: the hold's first
                // look at it has no pause. Every later one has.
                if (!firstLook || !offline) await Task.Delay(PeerRetryInterval, timeProvider, stop).ConfigureAwait(false);
                firstLook = false;
                if (!client.State.HasFlag(SoulseekClientStates.LoggedIn))
                {
                    // While our own session is down nothing can be asked. Once it
                    // has failed for good, the files end with its error.
                    if (!sessionEnded()) continue;
                    lock (gate) EndHoldLocked(username, hold, "our session ended");
                    return;
                }
                lock (gate)
                {
                    if (stop.IsCancellationRequested) return;
                    if (!hold.HasWaiters())
                    {
                        EndHoldLocked(username, hold, "no files wait");
                        return;
                    }
                    offline = hold.Reason == PeerWait.Offline;
                }
                if (offline && await IsOnlineAsync(client, username, stop).ConfigureAwait(false) != true) continue;

                lock (gate)
                {
                    if (stop.IsCancellationRequested) return;
                    // Files waiting for room wait on while ours are still in the peer's queue.
                    if (hold.Reason != PeerWait.QueueFull || (peers.GetValueOrDefault(username)?.Queued ?? 0) == 0)
                        hold.Release(hold.Batch);
                }
            }
        }
        catch (Exception) when (stop.IsCancellationRequested)
        {
            // The hold ended.
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Peer hold {HoldId} failed", hold.Id);
            lock (gate) EndHoldLocked(username, hold, "failed");
        }
    }

    /// <summary>Whether the server reports the peer online, or null if it could not be asked.</summary>
    private static async Task<bool?> IsOnlineAsync(ISoulseekClient client, string username, CancellationToken cancellationToken)
    {
        try
        {
            var status = await client.GetUserStatusAsync(username, cancellationToken).ConfigureAwait(false);
            return status.Presence != UserPresence.Offline;
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            return null;
        }
    }

    public async Task RunAsync(CancellationToken cancellationToken)
    {
        // The scheduler owns one reschedulable timer. Racing Task.Delay against
        // activity leaves the losing delays alive until their original deadlines.
        using var timer = timeProvider.CreateTimer(
            static state => ((PeerTransferMonitor)state!).SignalDeadlinesChanged(),
            this, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                var delay = GetDelayUntilNextStaleCheck();

                if (delay <= TimeSpan.Zero)
                {
                    RunDueChecks();
                    continue;
                }

                timer.Change(delay ?? Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
                await deadlinesChanged.WaitAsync(cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                DownloadLogMessages.ComponentFailed(
                    logger,
                    ex,
                    "stale-download-scheduler",
                    null);
                await Task.Delay(TimeSpan.FromSeconds(1), timeProvider, cancellationToken);
            }
        }
    }

    /// <summary>Ends what has gone stale and asks the queue positions that are due. Returns how many it ended.</summary>
    internal int RunDueChecks()
    {
        int ended = CancelStaleDownloads();
        RequestDueQueuePositions();
        return ended;
    }

    public int CancelStaleDownloads()
    {
        var now = timeProvider.GetTimestamp();
        List<Attempt> expired = [];
        lock (gate)
        {
            foreach (var attempt in attempts.Values)
            {
                // A hand-picked file can wait in its peer’s queue: its position
                // requests decide whether it still does. Automated jobs need the
                // deadline to release the slot and try another candidate.
                if (CanWaitInQueue(attempt) || !IsStale(attempt, now)) continue;
                expired.Add(attempt);
            }
            foreach (var attempt in expired) RemoveAttemptLocked(attempt.Id);
        }

        foreach (var attempt in expired) Cancel(attempt, requestOnly: true);
        return expired.Count;
    }

    // Every remotely queued download reports its place in the peer's queue:
    // once on entering it, then at Nicotine+'s rate.
    internal void RequestDueQueuePositions()
    {
        var now = timeProvider.GetTimestamp();
        List<Attempt> due = [];
        lock (gate)
        {
            foreach (var attempt in attempts.Values)
            {
                if (QueuePositionDelay(attempt, now) is not { } delay || delay > QueuePositionSlack) continue;
                attempt.QueueRequestPending = true;
                due.Add(attempt);
            }
        }
        foreach (var attempt in due) _ = RequestQueuePositionAsync(attempt);
    }

    /// <summary>Time until this attempt next asks for its queue position, if it will.</summary>
    private TimeSpan? QueuePositionDelay(Attempt attempt, long now)
    {
        if (attempt.QueueRequestPending || attempt.Client == null || attempt.QueuePositionChanged == null
            || !IsQueuedRemotely(attempt)) return null;
        return attempt.LastQueueRequestTimestamp is { } last
            ? QueuePositionInterval - timeProvider.GetElapsedTime(last, now) : TimeSpan.Zero;
    }

    private static bool CanWaitInQueue(Attempt attempt)
        => attempt.Download.Owner.IsHandPicked && attempt.Client != null && IsQueuedRemotely(attempt);

    private static bool IsQueuedRemotely(Attempt attempt)
    {
        const TransferStates queued = TransferStates.Queued | TransferStates.Remotely;
        return (attempt.State & queued) == queued;
    }

    // One request serves both purposes: the answer is the position to show,
    // and for a hand-picked file it also confirms that the peer still queues it.
    // A file whose peer does not answer, and has sent nothing else for the
    // stale time either, has lost its place: it waits for a peer that went
    // offline, and fails otherwise. While our own session is down nobody can
    // be asked, and silence says nothing.
    private async Task RequestQueuePositionAsync(Attempt attempt)
    {
        int? position = null;
        bool asked = attempt.Client!.State.HasFlag(SoulseekClientStates.LoggedIn);
        try
        {
            if (asked)
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(attempt.Download.Cts.Token);
                timeout.CancelAfter(TimeSpan.FromMilliseconds(attempt.MaxStaleTimeMs));
                var target = attempt.Download.Target;
                int place = await attempt.Client!.GetDownloadPlaceInQueueAsync(target.Username, target.Filename, timeout.Token)
                    .ConfigureAwait(false);
                if (place >= 0) position = place;
            }
        }
        catch (Exception ex)
        {
            // Most peers never answer this; the trace would only repeat the call site.
            logger.LogDebug("Could not read the queue position for transfer {TransferId}: {Failure}",
                attempt.Download.TransferId, $"{ex.GetType().Name}: {ex.Message}");
        }

        bool lost = false;
        bool report = false;
        lock (gate)
        {
            if (!attempts.ContainsKey(attempt.Id)) return;
            attempt.QueueRequestPending = false;
            var now = timeProvider.GetTimestamp();
            attempt.LastQueueRequestTimestamp = now;
            LookByLocked(QueuePositionInterval);
            if (IsQueuedRemotely(attempt))
            {
                report = position.HasValue;
                // Only a hand-picked file's wait depends on the peer's answer.
                if (CanWaitInQueue(attempt))
                {
                    if (position.HasValue) attempt.LastOwnActivityTimestamp = now;
                    else lost = asked && IsStale(attempt, now);
                }
            }
        }
        if (report) attempt.QueuePositionChanged?.Invoke(position!.Value);
        if (!lost) return;

        bool peerOffline;
        try
        {
            peerOffline = attempt.EndStaleRequest != null
                && await IsOnlineAsync(attempt.Client, attempt.Download.Target.Username, attempt.Download.Cts.Token)
                    .ConfigureAwait(false) == false;
        }
        catch (OperationCanceledException) { return; }
        lock (gate)
        {
            // The peer may have sent something while the server was asked.
            if (!attempts.ContainsKey(attempt.Id) || !CanWaitInQueue(attempt)
                || !IsStale(attempt, timeProvider.GetTimestamp()) || attempt.Download.Cts.IsCancellationRequested)
                return;
            RemoveAttemptLocked(attempt.Id);
        }
        Cancel(attempt, requestOnly: peerOffline);
    }

    private void Cancel(Attempt attempt, bool requestOnly)
    {
        var download = attempt.Download;
        if (requestOnly && attempt.EndStaleRequest is { } endRequest)
        {
            // The request may have ended on its own meanwhile.
            try { endRequest(); } catch (ObjectDisposedException) { }
            return;
        }
        download.MarkStaleCancelled(attempt.MaxStaleTimeMs);
        try { download.Cts.Cancel(); } catch (Exception ex) { logger.LogDebug(ex, "Stale transfer {TransferId} cancellation failed", download.TransferId); }
        activeDownloads.TryRemove(download.TransferId, out _);
    }

    private void ReportActivity(Guid attemptId, Transfer transfer)
    {
        Attempt? attempt;
        bool askPosition = false;

        lock (gate)
        {
            if (!attempts.TryGetValue(attemptId, out attempt))
                return;

            attempt.Download.Transfer = transfer;

            var stateChanged = attempt.State != transfer.State;
            var bytesChanged = attempt.BytesTransferred != transfer.BytesTransferred;
            bool wasQueued = IsQueuedRemotely(attempt);

            attempt.State = transfer.State;
            attempt.BytesTransferred = transfer.BytesTransferred;
            if (stateChanged)
            {
                string username = attempt.Download.Target.Username;
                bool queued = IsQueuedRemotely(attempt);
                if (queued || IsInProgress(attempt.State)) PeerAnsweredLocked(username);
                attempt.Received |= IsInProgress(attempt.State);
                if (queued != wasQueued)
                {
                    attempt.Peer.Queued += queued ? 1 : -1;
                    if (attempt.Peer.Queued == 0 && !transfer.State.HasFlag(TransferStates.Completed))
                        PeerHasRoomLocked(username);
                }
            }
            // Each wait in the peer's queue asks for its position afresh.
            if (stateChanged && !IsQueuedRemotely(attempt)) attempt.LastQueueRequestTimestamp = null;

            if (stateChanged || bytesChanged)
            {
                var now = timeProvider.GetTimestamp();
                attempt.LastOwnActivityTimestamp = now;
                attempt.Peer.LastActivityTimestamp = now;
                // Activity only moves deadlines later, so the scheduler need not
                // look. A new state can bring one: the stale time counts again
                // for a file that left its queue, and one that entered asks now.
                if (stateChanged)
                {
                    LookByLocked(TimeSpan.FromMilliseconds(attempt.MaxStaleTimeMs));
                    askPosition = QueuePositionDelay(attempt, now) <= TimeSpan.Zero;
                }
            }
        }

        if (askPosition) _ = AskOnceQueuedAsync(attempt);
    }

    // A peer that sends at once passes through the queued state on its way:
    // ask only if the file is still queued when the report has returned.
    private async Task AskOnceQueuedAsync(Attempt attempt)
    {
        await Task.Yield();
        lock (gate)
        {
            if (!attempts.ContainsKey(attempt.Id)
                || QueuePositionDelay(attempt, timeProvider.GetTimestamp()) is not { } delay || delay > TimeSpan.Zero)
                return;
            attempt.QueueRequestPending = true;
        }
        await RequestQueuePositionAsync(attempt).ConfigureAwait(false);
    }

    /// <summary>Wakes the scheduler if it would otherwise look later than <paramref name="delay"/> from now.</summary>
    private void LookByLocked(TimeSpan delay)
    {
        long deadline = timeProvider.GetTimestamp() + (long)(delay.TotalSeconds * timeProvider.TimestampFrequency);
        if (scheduledLook is { } scheduled && scheduled <= deadline) return;
        scheduledLook = deadline;
        if (deadlinesChanged.CurrentCount == 0)
            deadlinesChanged.Release();
    }

    private TimeSpan? GetDelayUntilNextStaleCheck()
    {
        TimeSpan? nextDelay = null;

        lock (gate)
        {
            // This scan includes all facts published before taking the gate.
            // Consume their pending notification; later activity retains a wake.
            deadlinesChanged.Wait(0);
            var now = timeProvider.GetTimestamp();
            scheduledLook = null;
            if (attempts.Count == 0)
                return null;

            foreach (var attempt in attempts.Values)
            {
                if (QueuePositionDelay(attempt, now) is { } positionDelay && (nextDelay == null || positionDelay < nextDelay))
                    nextDelay = positionDelay;
                if (CanWaitInQueue(attempt)) continue;
                var referenceTimestamp = GetReferenceTimestamp(attempt);
                var elapsed = timeProvider.GetElapsedTime(referenceTimestamp, now);
                var remaining = TimeSpan.FromMilliseconds(attempt.MaxStaleTimeMs) - elapsed;

                if (nextDelay == null || remaining < nextDelay)
                    nextDelay = remaining;
            }

            if (nextDelay < TimeSpan.Zero) nextDelay = TimeSpan.Zero;
            if (nextDelay is { } delay)
                scheduledLook = now + (long)(delay.TotalSeconds * timeProvider.TimestampFrequency);
        }

        return nextDelay;
    }

    private bool IsStale(Attempt attempt, long now)
        => timeProvider.GetElapsedTime(GetReferenceTimestamp(attempt), now).TotalMilliseconds >= attempt.MaxStaleTimeMs;

    private static long GetReferenceTimestamp(Attempt attempt)
        // Queued siblings share activity; an active transfer must make its own progress.
        => IsInProgress(attempt.State) ? attempt.LastOwnActivityTimestamp
            : Math.Max(attempt.LastOwnActivityTimestamp, attempt.Peer.LastActivityTimestamp);

    private void SignalDeadlinesChanged()
    {
        lock (gate)
        {
            if (deadlinesChanged.CurrentCount == 0)
                deadlinesChanged.Release();
        }
    }

    private static bool IsInProgress(TransferStates? state)
        => state is { } value && (value & TransferStates.InProgress) == TransferStates.InProgress;

    internal readonly struct PeerTransferActivity
    {
        private readonly PeerTransferMonitor coordinator;
        private readonly Guid attemptId;

        internal PeerTransferActivity(PeerTransferMonitor coordinator, Guid attemptId)
        {
            this.coordinator = coordinator;
            this.attemptId = attemptId;
        }

        public void ReportState(Transfer transfer)
            => coordinator.ReportState(attemptId, transfer);

        public void ReportProgress(Transfer transfer)
            => coordinator.ReportProgress(attemptId, transfer);
    }

    private sealed class PeerActivity
    {
        public int AttemptCount { get; set; }
        /// <summary>How many of our files wait in this peer's queue.</summary>
        public int Queued { get; set; }
        public long LastActivityTimestamp { get; set; }
    }

    private sealed class Attempt
    {
        public Attempt(Guid id, ActiveDownload download, int maxStaleTimeMs, PeerActivity peer, ISoulseekClient? client,
            Action<int>? queuePositionChanged, Action? endStaleRequest)
        {
            QueuePositionChanged = queuePositionChanged;
            EndStaleRequest = endStaleRequest;
            Id = id;
            Download = download;
            MaxStaleTimeMs = maxStaleTimeMs;
            Peer = peer;
            Client = client;
            LastOwnActivityTimestamp = peer.LastActivityTimestamp;
        }

        public bool QueueRequestPending { get; set; }
        /// <summary>Whether the peer started to send the file.</summary>
        public bool Received { get; set; }
        public long? LastQueueRequestTimestamp { get; set; }
        public Action<int>? QueuePositionChanged { get; }
        public Action? EndStaleRequest { get; }
        public ISoulseekClient? Client { get; }
        public PeerActivity Peer { get; }
        public Guid Id { get; }
        public ActiveDownload Download { get; }
        public int MaxStaleTimeMs { get; }
        public long LastOwnActivityTimestamp { get; set; }
        public TransferStates? State { get; set; }
        public long? BytesTransferred { get; set; }
    }
}

/// <summary>Why a peer that could not serve a hand-picked file is worth waiting for.</summary>
internal enum PeerWait
{
    Offline,
    /// <summary>Online, but no connection could be made.</summary>
    Unreachable,
    /// <summary>The peer's own queue limits refused the file.</summary>
    QueueFull,
}

public sealed class StaleDownloadException : TimeoutException
{
    private const string MessagePrefix = "Download attempt became stale after ";

    public StaleDownloadException(PeerFileTarget target, int maxStaleTimeMs)
        : base(
            $"{MessagePrefix}{maxStaleTimeMs}ms without peer transfer activity: " +
            $"{target.Username}\\{PeerIdentityValidator.ToDisplayText(target.Filename)}")
    {
        Target = target;
        MaxStaleTimeMs = maxStaleTimeMs;
    }

    public StaleDownloadException(FileCandidate candidate, int maxStaleTimeMs)
        : this(candidate.Target, maxStaleTimeMs)
    {
    }

    public PeerFileTarget Target { get; }
    public int MaxStaleTimeMs { get; }

    public static bool IsStaleFailureMessage(string? message)
        => message?.StartsWith(MessagePrefix, StringComparison.Ordinal) == true;
}
