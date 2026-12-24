using System.Collections.Concurrent;
using System.Net;
using Microsoft.Extensions.Logging.Abstractions;
using Sockseek.Core.Diagnostics;
using Sockseek.Core.IO;
using Sockseek.Core.Services;
using Sockseek.Core.Sharing;
using Sockseek.Core.Snapshots;
using Soulseek;

namespace Sockseek.Core.Transfers.Uploads;

public enum UploadTransferState
{
    Queued,
    Initializing,
    InProgress,
    Completed,
    Cancelled,
    Failed,
    Interrupted,
}

public enum UploadFailureReason
{
    None,
    NotShared,
    Unavailable,
    InvalidOffset,
    Denied,
    InternalFailure,
    ConnectionFailed,
    TimedOut,
}

public enum UploadCancellationSource
{
    None,
    User,
    Peer,
    DaemonShutdown,
    CatalogInvalidation,
}

public enum UploadAdmissionRejection
{
    None,
    InvalidRequest,
    Denied,
    NotShared,
    /// <summary>The whole shared folder is missing or empty, such as on an unmounted drive.</summary>
    FolderUnavailable,
    Unavailable,
}

public sealed record UploadAttemptSnapshot(
    Guid AttemptId,
    int Number,
    DateTimeOffset StartedAtUtc,
    DateTimeOffset? FinishedAtUtc,
    long BytesTransferred,
    double BytesPerSecond);

public sealed record UploadTransferSnapshot(
    Guid TransferId,
    long Revision,
    string Username,
    string RemotePath,
    long SizeBytes,
    DateTimeOffset RequestedAtUtc,
    UploadTransferState State,
    UploadFailureReason FailureReason,
    UploadCancellationSource CancellationSource,
    long BytesTransferred,
    double BytesPerSecond,
    DateTimeOffset? LastProgressAtUtc,
    UploadAttemptSnapshot? Attempt,
    DateTimeOffset? FinishedAtUtc,
    TransferFileMetadataSnapshot? File = null,
    string? GroupRef = null,
    string? GroupDisplayPath = null,
    string? FailureMessage = null);

public sealed record UploadCoordinatorAdmission(
    UploadAdmissionResultKind Kind,
    Guid? TransferId,
    UploadAdmissionRejection Rejection);

public enum UploadProtocolOutcome
{
    Completed,
    /// <summary>The peer declined the transfer because it already holds the complete file.</summary>
    PeerHasFile,
    /// <summary>The peer declined the transfer because it no longer wants the file.</summary>
    PeerDeclined,
    Cancelled,
    Failed,
}

public interface IUploadProtocolInvoker
{
    Task<UploadProtocolOutcome> UploadAsync(
        string username,
        string remotePath,
        long sizeBytes,
        Func<long, Task<Stream>> streamFactory,
        Action initializingCompleted,
        Action<long, double> progress,
        CancellationToken cancellationToken);

    /// <summary>Completes once uploads can reach peers: they need the server session to find them.</summary>
    Task WaitForSessionAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    bool HasSession => true;

    /// <summary>Tells a peer that a file failed, without offering it, so that it asks again. Never throws.</summary>
    Task ReportFailedAsync(string username, string remotePath, long sizeBytes) => Task.CompletedTask;

    /// <summary>The server's average upload speed for this account, in bytes per second; 0 while unknown.</summary>
    int ServerUploadSpeed => 0;

    Task RefreshServerUploadSpeedAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}

public sealed class SoulseekUploadProtocolInvoker(
    SoulseekClientManager manager, ILogger? logger = null) : IUploadProtocolInvoker
{
    public Task WaitForSessionAsync(CancellationToken cancellationToken) => manager.WaitUntilReadyAsync(cancellationToken);

    public bool HasSession => manager.IsConnectedAndLoggedIn;

    public async Task ReportFailedAsync(string username, string remotePath, long sizeBytes)
    {
        if (manager.Client is not { } client)
            return;
        try
        {
            // Soulseek.NET cannot send the message by itself, only after an
            // upload fails: this one does before the peer is offered the file.
            await client.UploadAsync(username, remotePath, sizeBytes,
                _ => Task.FromException<Stream>(new IOException("The file is unavailable.")),
                options: new TransferOptions(slotAwaiter: (_, _) =>
                    Task.FromException(new IOException("The file is unavailable.")))).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            logger?.LogDebug(exception, "Reported an upload as failed to its peer");
        }
    }

    private int serverUploadSpeed;

    public int ServerUploadSpeed => Volatile.Read(ref serverUploadSpeed);

    public async Task RefreshServerUploadSpeedAsync(CancellationToken cancellationToken)
    {
        try
        {
            // The server does not answer a request sent while login is still being set up.
            await manager.WaitUntilReadyAsync(cancellationToken).ConfigureAwait(false);
            if (manager.Client is not { } client || manager.LoggedInUsername is not { } username)
                return;
            UserStatistics statistics = await client.GetUserStatisticsAsync(username, cancellationToken).ConfigureAwait(false);
            Volatile.Write(ref serverUploadSpeed, Math.Max(0, statistics.AverageSpeed));
            logger?.LogDebug("Server reports this account's average upload speed as {BytesPerSecond} B/s", statistics.AverageSpeed);
        }
        catch (Exception exception)
        {
            // The last known speed stays advertised; the next login or upload asks again.
            logger?.LogDebug(exception, "Could not read this account's upload speed from the server");
        }
    }

    public async Task<UploadProtocolOutcome> UploadAsync(
        string username,
        string remotePath,
        long sizeBytes,
        Func<long, Task<Stream>> streamFactory,
        Action initializingCompleted,
        Action<long, double> progress,
        CancellationToken cancellationToken)
    {
        ISoulseekClient client = manager.Client
            ?? throw new InvalidOperationException("Soulseek client is unavailable.");
        // TODO [UPSTREAM-BUG]: Upgrade when Soulseek.NET releases its upload-linger fix
        // (cf30b1bc + c97972ca). In 10.0.2, MaximumLingerTime does not interrupt
        // the final read: a peer keeping the connection open can retain this slot
        // until transfer inactivity timeout or cancellation. Do not force an early
        // socket close here or infer receiver success merely from bytes written.
        // After upgrading, verify that a receiver holding its socket open no longer
        // keeps an upload slot beyond MaximumLingerTime.
        var options = new TransferOptions(
            stateChanged: change =>
            {
                if (change.Transfer.State.HasFlag(TransferStates.InProgress))
                    initializingCompleted();
            },
            progressUpdated: update => progress(
                update.Transfer.BytesTransferred,
                update.Transfer.AverageSpeed),
            seekInputStreamAutomatically: false,
            disposeInputStreamOnCompletion: true);

        Transfer transfer;
        try
        {
            transfer = await client.UploadAsync(
                username,
                remotePath,
                sizeBytes,
                streamFactory,
                options: options,
                cancellationToken: cancellationToken).ConfigureAwait(false);
        }
        catch (TransferRejectedException rejected) when (rejected.Message.EndsWith("Complete", StringComparison.Ordinal))
        {
            // The official client answers "Complete" for a file it has in full.
            // TODO [UPSTREAM-BUG]: Soulseek.NET 10.0.2 still tells the peer the upload
            // failed after any rejection, which makes some clients ask again.
            // That message cannot be suppressed from here.
            return UploadProtocolOutcome.PeerHasFile;
        }
        catch (TransferRejectedException rejected) when (rejected.Message.EndsWith("Cancelled", StringComparison.Ordinal))
        {
            // Clients answer "Cancelled" for a file that is not in their download
            // queue any more. They cannot withdraw a queued request beforehand.
            return UploadProtocolOutcome.PeerDeclined;
        }
        if (transfer.State.HasFlag(TransferStates.Succeeded))
        {
            // The final average is calculated at terminal transition, after the
            // library's last progress callback (notably for very short files).
            progress(transfer.BytesTransferred, transfer.AverageSpeed);
            if (transfer.BytesTransferred > transfer.StartOffset && double.IsFinite(transfer.AverageSpeed)
                && transfer.AverageSpeed > 0)
                _ = ReportUploadSpeedAsync(client, (int)Math.Min(int.MaxValue, Math.Ceiling(transfer.AverageSpeed)), cancellationToken);
            return UploadProtocolOutcome.Completed;
        }
        if (transfer.State.HasFlag(TransferStates.Cancelled)
            || cancellationToken.IsCancellationRequested)
            return UploadProtocolOutcome.Cancelled;
        return UploadProtocolOutcome.Failed;
    }

    private async Task ReportUploadSpeedAsync(ISoulseekClient client, int speed, CancellationToken cancellationToken)
    {
        // Reporting a completed transfer's measured speed must not hold its slot
        // or turn a successful upload into a failure if the server disconnects.
        try
        {
            await client.SendUploadSpeedAsync(speed, cancellationToken).ConfigureAwait(false);
            await RefreshServerUploadSpeedAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        catch (Exception exception)
        {
            if (logger is not null) UploadLogMessages.SpeedReportFailed(logger, exception);
        }
    }

}

/// <summary>
/// Owns accepted upload lifecycle, stream validation, and the sole transition
/// from Sockseek's queue into Soulseek.NET.
/// </summary>
public sealed class UploadCoordinator : IAsyncDisposable
{
    public static readonly TimeSpan AdmissionDeadline = TimeSpan.FromSeconds(5);
    // Soulseek.NET only notices a peer that stopped reading after its 5-minute
    // connection timeout. The downloader re-requests a failed file, so a stalled
    // slot is released sooner.
    public static readonly TimeSpan DefaultStallTimeout = TimeSpan.FromSeconds(60);
    // Soulseek.NET can wait without limit before the first byte (seen in production
    // for hours). Nicotine+ gives up after its 45-second transfer response and
    // 20-second connection waits plus a 60-second idle limit, and asks again later.
    // TODO [UPSTREAM-BUG]: Report to Soulseek.NET (as of 10.0.2, unchanged on master): a peer
    // message connection's write lock leaked. A process dump showed UploadFromStreamAsync
    // waiting in Connection.WriteInternalAsync on WriteSemaphore for hours, with no other
    // write pending on that connection. Every later write to that peer waits on it, and the
    // client has no public way to drop one peer's connection, so retries here fail too.
    public static readonly TimeSpan DefaultStartTimeout = TimeSpan.FromMinutes(2);
    // A peer we cannot reach never receives the failure notice that makes it ask
    // again, so the upload is queued again on its behalf.
    public static readonly TimeSpan DefaultConnectRetryDelay = TimeSpan.FromMinutes(3);
    public const int ConnectRetries = 3;
    public const string PeerAlreadyHasFile = "The peer already had the whole file, so nothing was sent.";
    public const string PeerDeclinedFile = "The peer no longer wanted the file.";

    private readonly object sync = new();
    private readonly IShareCatalogProvider catalogs;
    private readonly IUploadProtocolInvoker protocol;
    private readonly PeerRestrictionPolicy restrictions;
    private readonly UploadScheduler scheduler;
    private readonly TimeSpan shutdownGrace;
    private readonly TimeSpan stallTimeout;
    private readonly TimeSpan startTimeout;
    private readonly TimeSpan connectRetryDelay;
    private readonly CancellationTokenSource lifetime = new();
    private readonly Dictionary<(string Username, RemotePathKey Path), CancellationTokenSource> pendingRetries = [];
    private readonly ILogger<UploadCoordinator> logger;
    private readonly Dictionary<Guid, Work> work = [];
    // The folder card each peer's requests for a folder join, until it has been
    // finished for longer than folderRunGrace. Requests for several folders at
    // once interleave on the wire; each folder still keeps one card.
    private readonly Dictionary<(string Username, string Directory), FolderRun> folderRuns = [];
    private readonly TimeSpan folderRunGrace;
    private int folderRunSweepAt = MinimumFolderRunSweep;
    private const int MinimumFolderRunSweep = 256;
    public static readonly TimeSpan DefaultFolderRunGrace = TimeSpan.FromMinutes(5);
    private readonly ConcurrentDictionary<Guid, Task> activeTasks = [];
    private volatile bool stopping;
    private int measuredUploadSpeed;

    public UploadCoordinator(
        IShareCatalogProvider catalogs,
        SoulseekClientManager manager,
        PeerRestrictionPolicy restrictions,
        UploadScheduler scheduler,
        ILogger<UploadCoordinator>? logger = null)
        : this(
            catalogs,
            new SoulseekUploadProtocolInvoker(manager, logger),
            restrictions,
            scheduler,
            shutdownGrace: null,
            logger)
    {
    }

    public UploadCoordinator(
        IShareCatalogProvider catalogs,
        IUploadProtocolInvoker protocol,
        PeerRestrictionPolicy restrictions,
        UploadScheduler scheduler,
        TimeSpan? shutdownGrace = null,
        ILogger<UploadCoordinator>? logger = null,
        TimeSpan? stallTimeout = null,
        TimeSpan? connectRetryDelay = null,
        TimeSpan? folderRunGrace = null,
        TimeSpan? startTimeout = null)
    {
        this.catalogs = catalogs ?? throw new ArgumentNullException(nameof(catalogs));
        this.protocol = protocol ?? throw new ArgumentNullException(nameof(protocol));
        this.restrictions = restrictions ?? throw new ArgumentNullException(nameof(restrictions));
        this.scheduler = scheduler ?? throw new ArgumentNullException(nameof(scheduler));
        this.logger = logger ?? NullLogger<UploadCoordinator>.Instance;
        this.shutdownGrace = shutdownGrace ?? TimeSpan.FromSeconds(10);
        if (this.shutdownGrace <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(shutdownGrace));
        this.stallTimeout = stallTimeout ?? DefaultStallTimeout;
        this.startTimeout = startTimeout ?? DefaultStartTimeout;
        this.connectRetryDelay = connectRetryDelay ?? DefaultConnectRetryDelay;
        this.folderRunGrace = folderRunGrace ?? DefaultFolderRunGrace;
    }

    public event Action<UploadTransferSnapshot>? TransferChanged;
    public event Action? QueueChanged;

    private ShareScope? scope;

    /// <summary>
    /// The current share settings. The catalog may come from an earlier scan:
    /// its listings stay until the next one, but a file those settings no
    /// longer share is not uploaded (as in Nicotine+).
    /// </summary>
    public ShareScope? Scope
    {
        get => Volatile.Read(ref scope);
        set => Volatile.Write(ref scope, value);
    }

    private bool IsShared(ShareCatalogResolvedFile file) => Scope?.Covers(file) ?? true;

    public void SetSlots(int slots)
    {
        Dispatch(scheduler.SetSlots(slots));
        PublishQueueChanged();
    }

    // Like Nicotine+, the server's average for this account: known from login,
    // and what peers see in our user statistics. An account the server has no
    // speed for yet advertises its last completed upload. A configured limit is
    // not evidence of available bandwidth.
    public int AdvertisedUploadSpeed
        => protocol.ServerUploadSpeed is > 0 and int server ? server : Volatile.Read(ref measuredUploadSpeed);

    public Task RefreshServerUploadSpeedAsync(CancellationToken cancellationToken = default)
        => protocol.RefreshServerUploadSpeedAsync(cancellationToken);

    public ValueTask<UploadCoordinatorAdmission> AdmitAsync(
        string username,
        IPEndPoint? endpoint,
        string remotePath,
        CancellationToken cancellationToken = default)
        => AdmitAsync(username, endpoint, remotePath, retryOf: null, cancellationToken);

    private async ValueTask<UploadCoordinatorAdmission> AdmitAsync(
        string username,
        IPEndPoint? endpoint,
        string remotePath,
        Work? retryOf,
        CancellationToken cancellationToken)
    {
        string peerHash = LogIdentity.PeerHash(username ?? "");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(AdmissionDeadline);
        try
        {
            if (string.IsNullOrWhiteSpace(username)
                || string.IsNullOrWhiteSpace(remotePath))
            {
                return Rejected(UploadAdmissionRejection.InvalidRequest, peerHash);
            }

            string exactUsername = PeerUsername.Validate(username);
            if (restrictions.IsUploadAccessBlocked(exactUsername, endpoint))
                return Rejected(UploadAdmissionRejection.Denied, peerHash);

            RemotePathKey pathKey;
            try
            {
                pathKey = RemotePathKey.Create(remotePath);
            }
            catch (ArgumentException)
            {
                return Rejected(UploadAdmissionRejection.InvalidRequest, peerHash);
            }

            ShareCatalogResolvedFile? resolved = await ResolveCurrentAsync(
                pathKey,
                deadline.Token).ConfigureAwait(false);
            if (resolved is null)
            {
                return Rejected(
                    catalogs.TryAcquire(out var unavailableLease)
                        ? DisposeAndReturn(unavailableLease, UploadAdmissionRejection.NotShared)
                        : UploadAdmissionRejection.Unavailable,
                    peerHash);
            }
            if (!IsShared(resolved))
                return Rejected(UploadAdmissionRejection.NotShared, peerHash);
            // The catalog keeps a deleted or changed file until the next rescan.
            // "File not shared." stops the peer asking again for it.
            try
            {
                OpenShared(resolved).Dispose();
            }
            catch (SharedFileOpenException)
            {
                return Rejected(IsFolderUnavailable(resolved)
                    ? UploadAdmissionRejection.FolderUnavailable
                    : UploadAdmissionRejection.NotShared, peerHash);
            }

            var request = new UploadAdmissionRequest(
                TransferIds.New(),
                exactUsername,
                // Catalog lookup may fold case; the peer matches the transfer
                // against the exact filename it requested on the wire.
                remotePath,
                pathKey,
                resolved.File.SizeBytes,
                DateTimeOffset.UtcNow);
            string directoryPath = ContainingDirectory(resolved.File.RemotePath);
            TransferFileMetadataSnapshot fileMetadata = ToTransferFileMetadata(resolved.File);
            Work? item = null;
            UploadAdmissionResult admitted;
            lock (sync)
            {
                if (stopping)
                    return Rejected(UploadAdmissionRejection.Unavailable, peerHash);
                request = request with { RequestedAtUtc = DateTimeOffset.UtcNow };
                // The peer asked again itself: our retry would repeat its request,
                // possibly after this one has already completed.
                if (retryOf is null && pendingRetries.Remove((exactUsername, pathKey), out var superseded))
                    superseded.Cancel();
                admitted = scheduler.Admit(request);
                if (admitted.Kind == UploadAdmissionResultKind.Accepted)
                {
                    FolderRun? run = JoinFolderRun(exactUsername, directoryPath, retryOf?.GroupRef);
                    // A retry stays on the folder card of the upload it repeats.
                    string groupRef = retryOf?.GroupRef ?? run!.GroupRef;
                    item = new Work(
                        request,
                        endpoint,
                        resolved.File.ModifiedAtUtc,
                        fileMetadata,
                        groupRef,
                        directoryPath)
                    {
                        Retry = retryOf is null ? 0 : retryOf.Retry + 1,
                        Run = run,
                    };
                    work.Add(request.TransferId, item);
                }
            }
            if (admitted.Kind == UploadAdmissionResultKind.Duplicate)
            {
                SharingTelemetry.RecordUploadDuplicate();
                UploadLogMessages.Duplicate(
                    logger,
                    admitted.Entry!.TransferId,
                    peerHash);
                return new UploadCoordinatorAdmission(
                    admitted.Kind,
                    admitted.Entry!.TransferId,
                    UploadAdmissionRejection.None);
            }
            if (item is null)
                throw new InvalidOperationException("An accepted upload is missing its transfer state.");
            PublishQueueChanged();
            Publish(item);
            UploadLogMessages.Accepted(
                logger,
                request.TransferId,
                peerHash,
                request.SizeBytes);
            Dispatch(admitted.Grants);
            return new UploadCoordinatorAdmission(
                UploadAdmissionResultKind.Accepted,
                request.TransferId,
                UploadAdmissionRejection.None);
        }
        catch (OperationCanceledException) when (
            deadline.IsCancellationRequested
            && !cancellationToken.IsCancellationRequested)
        {
            return Rejected(UploadAdmissionRejection.Unavailable, peerHash);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            UploadLogMessages.AdmissionFailed(logger, exception, peerHash);
            return Rejected(UploadAdmissionRejection.Unavailable, peerHash);
        }
    }

    public UploadQueueRuntimeSnapshot GetQueueSnapshot()
        => scheduler.GetRuntimeSnapshot();

    public (int TotalSlots, int QueuedFiles, bool HasFreeSlot) GetPeerCapacity(string username)
        => scheduler.GetPeerCapacity(username);

    public UploadQueueEstimate GetQueueEstimate(string username, string remotePath)
    {
        try
        {
            string exactUsername = PeerUsername.Validate(username);
            _ = RemotePathKey.Create(remotePath);
            return scheduler.Estimate(exactUsername, remotePath);
        }
        catch (ArgumentException)
        {
            return new UploadQueueEstimate(
                null,
                scheduler.GetRuntimeSnapshot().QueueRevision);
        }
    }

    public UploadQueueEstimate GetQueueEstimate(Guid transferId)
        => scheduler.Estimate(transferId);

    public UploadQueuePage GetNewestQueuePage(
        DateTimeOffset? beforeRequestedAtUtc,
        Guid? beforeTransferId,
        int limit,
        string? username = null,
        DateTimeOffset? fromUtc = null,
        DateTimeOffset? toUtc = null)
        => scheduler.GetNewestPage(
            beforeRequestedAtUtc,
            beforeTransferId,
            limit,
            username,
            fromUtc,
            toUtc);

    public UploadTransferSnapshot? GetTransfer(Guid transferId)
    {
        lock (sync)
            return work.TryGetValue(transferId, out Work? item)
                ? Snapshot(item)
                : null;
    }

    /// <summary>
    /// Releases coordinator presentation state after a terminal transfer has
    /// been exposed live and handed to durable history.
    /// </summary>
    public bool Forget(Guid transferId)
    {
        Work? removed;
        lock (sync)
        {
            if (!work.TryGetValue(transferId, out removed)
                || !IsTerminal(removed.State))
            {
                return false;
            }
            work.Remove(transferId);
        }
        removed.Cancellation.Dispose();
        return true;
    }

    public IReadOnlyList<UploadTransferSnapshot> Snapshot()
    {
        lock (sync)
            return work.Values.Select(Snapshot).ToArray();
    }

    public bool Cancel(
        Guid transferId,
        UploadCancellationSource source = UploadCancellationSource.User)
    {
        Work? item;
        lock (sync)
        {
            if (!work.TryGetValue(transferId, out item) || IsTerminal(item.State))
                return false;
            item.CancellationSource = source;
        }
        // Cancellation callbacks are owned by the protocol library. Never run
        // them while holding the coordinator lock: a synchronous callback may
        // re-enter progress or terminal arbitration.
        item.RequestCancellation();

        UploadSchedulerMutationResult mutation = scheduler.CancelQueued(transferId);
        if (mutation.Removed is not null)
        {
            PublishQueueChanged();
            Terminalize(item, UploadTransferState.Cancelled, UploadFailureReason.None);
            Dispatch(mutation.Grants);
        }
        return true;
    }

    private void Dispatch(IReadOnlyList<UploadSchedulerGrant> grants)
    {
        foreach (var grant in grants)
        {
            Task? task;
            lock (sync)
            {
                if (stopping)
                {
                    task = null;
                }
                else
                {
                    task = Task.Run(() => RunGrantAsync(grant));
                    activeTasks[grant.Entry.TransferId] = task;
                }
            }
            if (task is null)
            {
                InterruptUndispatchedGrants([grant]);
                continue;
            }
            _ = task.ContinueWith(
                (completed, state) =>
                {
                    _ = completed.Exception;
                    activeTasks.TryRemove((Guid)state!, out Task? _);
                },
                grant.Entry.TransferId,
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        }
    }

    private void InterruptUndispatchedGrants(
        IReadOnlyList<UploadSchedulerGrant> grants)
    {
        var pending = new Queue<UploadSchedulerGrant>(grants);
        while (pending.TryDequeue(out UploadSchedulerGrant? grant))
        {
            Work? item;
            lock (sync)
            {
                work.TryGetValue(grant.Entry.TransferId, out item);
                if (item is not null)
                    item.CancellationSource = UploadCancellationSource.DaemonShutdown;
            }
            if (item is not null)
            {
                item.RequestCancellation();
                Terminalize(
                    item,
                    UploadTransferState.Interrupted,
                    UploadFailureReason.None);
            }
            UploadSchedulerMutationResult mutation =
                scheduler.Terminalize(grant.Entry.TransferId);
            if (mutation.Removed is not null)
                PublishQueueChanged();
            foreach (UploadSchedulerGrant next in mutation.Grants)
                pending.Enqueue(next);
        }
    }

    private async Task RunGrantAsync(UploadSchedulerGrant grant)
    {
        Work? found;
        lock (sync)
        {
            if (!work.TryGetValue(grant.Entry.TransferId, out found))
                return;
        }
        Work item = found;
        bool cancelled;
        lock (sync)
        {
            cancelled = item.Cancellation.IsCancellationRequested;
            if (!cancelled)
            {
                item.State = UploadTransferState.Initializing;
                item.Attempt = new MutableAttempt(TransferAttemptIds.New(), DateTimeOffset.UtcNow);
                item.Revision++;
            }
        }
        if (cancelled)
        {
            Terminalize(
                item,
                stopping ? UploadTransferState.Interrupted : UploadTransferState.Cancelled,
                UploadFailureReason.None);
            UploadSchedulerMutationResult mutation =
                scheduler.Terminalize(item.Request.TransferId);
            PublishQueueChanged();
            Dispatch(mutation.Grants);
            return;
        }
        Publish(item);

        // Cancelled when the transfer does not start in time, then when bytes stop moving.
        var stall = CancellationTokenSource.CreateLinkedTokenSource(item.Cancellation.Token);
        lock (sync)
            item.Stall = stall;
        bool Stalled() => stall.IsCancellationRequested && !item.Cancellation.IsCancellationRequested;
        bool retry = false;
        OpenedSharedFile? opened = null;
        try
        {
            // Without the server no peer can be reached: the upload waits for it
            // in its slot rather than failing, and the start timeout begins after.
            await protocol.WaitForSessionAsync(item.Cancellation.Token).ConfigureAwait(false);
            stall.CancelAfter(startTimeout);
            if (restrictions.IsUploadAccessBlocked(item.Request.Username, item.Endpoint))
                throw new UploadDomainException(UploadFailureReason.Denied);

            ShareCatalogResolvedFile? current = await ResolveCurrentAsync(
                item.Request.RemotePathKey,
                stall.Token).ConfigureAwait(false);
            EnsureSameFile(item, current);
            if (!IsShared(current!))
                throw new UploadDomainException(UploadFailureReason.NotShared);
            // Like Nicotine+, open the file before contacting the peer: a file
            // that fails only after the peer connected makes it queue the file again.
            try
            {
                opened = OpenShared(current!);
            }
            catch (SharedFileOpenException) when (IsFolderUnavailable(current!))
            {
                // The peer asks again, and admission then answers that it can
                // retry later. Not awaited: it must not hold this slot.
                _ = protocol.ReportFailedAsync(item.Request.Username, item.Request.RemotePath, item.Request.SizeBytes);
                throw;
            }
            OpenedSharedFile file = opened;

            UploadProtocolOutcome outcome = await protocol.UploadAsync(
                item.Request.Username,
                item.Request.RemotePath,
                item.Request.SizeBytes,
                startOffset => Task.FromResult(UploadStream(item, file, startOffset)),
                () => SetInProgress(item),
                (bytes, speed) => SetProgress(item, bytes, speed),
                stall.Token).ConfigureAwait(false);

            bool peerHasFile;
            lock (sync)
            {
                bool resumedAtEnd = item.Request.SizeBytes > 0
                    && item.Attempt is { BytesTransferred: 0 } attempt && attempt.StartOffset >= item.Request.SizeBytes;
                peerHasFile = outcome == UploadProtocolOutcome.PeerHasFile
                    || outcome == UploadProtocolOutcome.Completed && resumedAtEnd;
                if (peerHasFile)
                    item.CancellationSource = UploadCancellationSource.Peer;
            }
            if (peerHasFile)
            {
                // A client that holds every byte declines the transfer, or asks
                // to resume at its end, often again and again. Nothing is
                // uploaded, so this is neither a completed upload nor a failure.
                Terminalize(item, UploadTransferState.Cancelled, UploadFailureReason.None, PeerAlreadyHasFile);
            }
            else if (outcome == UploadProtocolOutcome.PeerDeclined)
            {
                lock (sync)
                    item.CancellationSource = UploadCancellationSource.Peer;
                Terminalize(item, UploadTransferState.Cancelled, UploadFailureReason.None, PeerDeclinedFile);
            }
            else if (outcome == UploadProtocolOutcome.Completed)
            {
                Terminalize(item, UploadTransferState.Completed, UploadFailureReason.None);
            }
            else if (Stalled())
            {
                retry = TerminalizeStalled(item);
            }
            else if (outcome == UploadProtocolOutcome.Cancelled
                     || item.Cancellation.IsCancellationRequested)
            {
                lock (sync)
                {
                    if (!stopping
                        && item.CancellationSource == UploadCancellationSource.None)
                    {
                        item.CancellationSource = UploadCancellationSource.Peer;
                    }
                }
                Terminalize(
                    item,
                    stopping ? UploadTransferState.Interrupted : UploadTransferState.Cancelled,
                    UploadFailureReason.None);
            }
            else
            {
                Terminalize(item, UploadTransferState.Failed, UploadFailureReason.InternalFailure);
            }
        }
        catch (OperationCanceledException) when (item.Cancellation.IsCancellationRequested)
        {
            Terminalize(
                item,
                stopping ? UploadTransferState.Interrupted : UploadTransferState.Cancelled,
                UploadFailureReason.None);
        }
        catch (Exception) when (Stalled())
        {
            retry = TerminalizeStalled(item);
        }
        catch (Exception exception)
        {
            // Soulseek wraps failures from the stream factory. Classify the
            // original cause and retain its explanation for live/history readers.
            UploadFailureReason reason = UploadFailureReason.InternalFailure;
            bool offline = false;
            for (Exception? cause = exception; cause is not null; cause = cause.InnerException)
            {
                offline |= cause is UserOfflineException;
                if (cause is UploadDomainException domain) { reason = domain.Reason; break; }
                if (cause is SharedFileOpenException) { reason = UploadFailureReason.Unavailable; break; }
                if (cause is TimeoutException) reason = UploadFailureReason.TimedOut;
                else if (cause is TransferRejectedException) reason = UploadFailureReason.Denied;
                else if (reason == UploadFailureReason.InternalFailure
                    && cause is ConnectionException or UserEndPointException or UserOfflineException
                        or UserNotFoundException or System.Net.Sockets.SocketException or OperationCanceledException)
                    reason = UploadFailureReason.ConnectionFailed;
            }
            // The server session dropped meanwhile, which the library reports as
            // misuse: the peer was never reached, like a failed connection.
            if (reason == UploadFailureReason.InternalFailure && !protocol.HasSession)
                reason = UploadFailureReason.ConnectionFailed;
            UploadTransferState failedDuring;
            lock (sync)
                failedDuring = item.State;
            // Only a peer that never answered: one that refused or went offline
            // does not want the file now.
            retry = failedDuring == UploadTransferState.Initializing
                && reason is UploadFailureReason.ConnectionFailed or UploadFailureReason.TimedOut
                && !offline
                && item.Retry < ConnectRetries;
            Terminalize(item, UploadTransferState.Failed, reason, exception.GetBaseException().Message, exception);
        }
        finally
        {
            // The protocol disposes a stream it received; this covers one it never asked for.
            if (opened is not null)
                await opened.DisposeAsync().ConfigureAwait(false);
            lock (sync)
                item.Stall = null;
            stall.Dispose();
            if (retry)
                ScheduleRetry(item);
            UploadSchedulerMutationResult mutation =
                scheduler.Terminalize(item.Request.TransferId);
            if (mutation.Removed is not null)
                PublishQueueChanged();
            Dispatch(mutation.Grants);
        }
    }

    private static bool IsFolderUnavailable(ShareCatalogResolvedFile file)
        => ShareScanner.ProbeRoot(file.Root.LocalPath) is not null;

    private static OpenedSharedFile OpenShared(ShareCatalogResolvedFile current)
        => SafeSharedFileOpener.Open(
            current.Root.LocalPath,
            current.File.RelativePath,
            new SharedFileFingerprint(current.File.SizeBytes, current.File.ModifiedAtUtc));

    private Stream UploadStream(Work item, OpenedSharedFile opened, long startOffset)
    {
        if (startOffset < 0 || startOffset > item.Request.SizeBytes)
            throw new UploadDomainException(UploadFailureReason.InvalidOffset);
        opened.Stream.Position = startOffset;
        lock (sync)
        {
            if (item.Attempt is not null)
                item.Attempt.StartOffset = startOffset;
        }
        return new ExactLengthReadStream(opened.Stream, item.Request.SizeBytes);
    }

    private async ValueTask<ShareCatalogResolvedFile?> ResolveCurrentAsync(
        RemotePathKey path,
        CancellationToken cancellationToken)
    {
        if (!catalogs.TryAcquire(out IShareCatalogLease? lease) || lease is null)
            return null;
        await using (lease.ConfigureAwait(false))
            return await lease.Reader.ResolveFileAsync(path, cancellationToken).ConfigureAwait(false);
    }

    private static void EnsureSameFile(Work item, ShareCatalogResolvedFile? current)
    {
        if (current is null)
            throw new UploadDomainException(UploadFailureReason.NotShared);
        if (current.File.SizeBytes != item.Request.SizeBytes
            || current.File.ModifiedAtUtc != item.ExpectedModifiedAtUtc)
        {
            throw new UploadDomainException(UploadFailureReason.Unavailable);
        }
    }

    private void SetInProgress(Work item)
    {
        lock (sync)
        {
            if (item.State != UploadTransferState.Initializing)
                return;
            item.State = UploadTransferState.InProgress;
            item.Revision++;
            // Resuming at the end sends nothing; the library settles that case.
            if ((item.Attempt?.StartOffset ?? 0) < item.Request.SizeBytes)
                ArmStallTimer(item);
        }
        Publish(item);
    }

    // Called under the coordinator lock. Timer changes are throttled: progress
    // arrives for every written chunk.
    private void ArmStallTimer(Work item)
    {
        if (item.Stall is not { } stall)
            return;
        long now = Environment.TickCount64;
        if (item.StallArmedAt != long.MinValue && now - item.StallArmedAt < 1000)
            return;
        item.StallArmedAt = now;
        stall.CancelAfter(stallTimeout);
    }

    /// <summary>Fails a transfer that did not start or stopped moving; one that never started is asked again.</summary>
    private bool TerminalizeStalled(Work item)
    {
        bool started;
        lock (sync)
            started = item.State == UploadTransferState.InProgress;
        Terminalize(item, UploadTransferState.Failed, UploadFailureReason.TimedOut, started
            ? $"The upload stalled: no progress for {stallTimeout.TotalSeconds:0} seconds."
            : $"The transfer did not start within {startTimeout.TotalSeconds:0} seconds.");
        // Soulseek.NET tells the peer that a cancelled upload was denied, which does
        // not make it ask again. Like Nicotine+, also say that the upload failed.
        // Not awaited: it must not hold this slot.
        if (started)
            _ = protocol.ReportFailedAsync(item.Request.Username, item.Request.RemotePath, item.Request.SizeBytes);
        return !started && item.Retry < ConnectRetries;
    }

    private void ScheduleRetry(Work item)
    {
        var key = (item.Request.Username, item.Request.RemotePathKey);
        CancellationTokenSource pending;
        CancellationToken stoppedToken;
        lock (sync)
        {
            if (stopping)
                return;
            stoppedToken = lifetime.Token;
            pending = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
            if (pendingRetries.Remove(key, out var replaced))
                replaced.Cancel();
            pendingRetries[key] = pending;
        }
        CancellationToken stopped = pending.Token;
        string peerHash = LogIdentity.PeerHash(item.Request.Username);
        UploadLogMessages.RetryScheduled(logger, item.Request.TransferId, peerHash,
            (long)connectRetryDelay.TotalSeconds, item.Retry + 1, ConnectRetries);
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(connectRetryDelay, stopped).ConfigureAwait(false);
                lock (sync)
                {
                    if (!pendingRetries.TryGetValue(key, out var current) || current != pending)
                        return;
                    pendingRetries.Remove(key);
                }
                // Admission applies current restrictions and shares.
                await AdmitAsync(item.Request.Username, item.Endpoint, item.Request.RemotePath,
                    item, stoppedToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stopped.IsCancellationRequested)
            {
            }
            finally
            {
                pending.Dispose();
            }
        }, CancellationToken.None);
    }

    private void SetProgress(Work item, long bytes, double speed)
    {
        bool publish;
        bool reachedEnd;
        lock (sync)
        {
            if (IsTerminal(item.State))
                return;
            reachedEnd = item.BytesTransferred < item.Request.SizeBytes && bytes >= item.Request.SizeBytes;
            // The library also reports the start offset, and the position again
            // when a transfer fails: neither is data sent.
            if (bytes > Math.Max(item.BytesTransferred, item.Attempt?.StartOffset ?? 0))
            {
                item.LastProgressAtUtc = DateTimeOffset.UtcNow;
                if (bytes >= item.Request.SizeBytes)
                    // Every byte is written; the peer closing the connection is
                    // left to the library's own completion handling.
                    item.Stall?.CancelAfter(Timeout.InfiniteTimeSpan);
                else
                    ArmStallTimer(item);
            }
            item.BytesTransferred = Math.Clamp(bytes, 0, item.Request.SizeBytes);
            item.BytesPerSecond = double.IsFinite(speed) ? Math.Max(0, speed) : 0;
            if (item.Attempt is not null)
            {
                item.Attempt.BytesTransferred = Math.Max(0, item.BytesTransferred - item.Attempt.StartOffset);
                item.Attempt.BytesPerSecond = item.BytesPerSecond;
            }
            item.Revision++;
            long now = Environment.TickCount64;
            publish = item.LastProgressPublished == long.MinValue
                || now - item.LastProgressPublished >= 250
                || reachedEnd;
            if (publish) item.LastProgressPublished = now;
        }
        // Track every chunk; publish at human-visible cadence. Terminalization
        // always publishes the latest byte totals, including partial failures.
        if (reachedEnd) UploadLogMessages.AllBytesReported(logger, item.Request.TransferId);
        if (publish) Publish(item);
    }

    private bool Terminalize(
        Work item,
        UploadTransferState state,
        UploadFailureReason failure,
        string? failureMessage = null,
        Exception? exception = null)
    {
        UploadTransferState previousState;
        lock (sync)
        {
            if (IsTerminal(item.State))
                return false;
            previousState = item.State;
            item.State = state;
            if (state == UploadTransferState.Completed && item.Attempt?.BytesTransferred > 0 && item.BytesPerSecond > 0)
                Volatile.Write(ref measuredUploadSpeed, (int)Math.Min(int.MaxValue, Math.Ceiling(item.BytesPerSecond)));
            item.FailureReason = failure;
            item.FailureMessage = failureMessage;
            item.FinishedAtUtc = DateTimeOffset.UtcNow;
            if (item.Run is { } run && --run.Unfinished == 0)
                run.FinishedAtTick = Environment.TickCount64;
            if (item.Attempt is not null)
                item.Attempt.FinishedAtUtc = item.FinishedAtUtc;
            item.Revision++;
        }
        Publish(item);
        SharingTelemetry.RecordUploadTerminal(
            state,
            item.Attempt?.BytesTransferred ?? 0);
        var finished = item.FinishedAtUtc.Value;
        var started = item.Attempt?.StartedAtUtc ?? finished;
        long queuedMs = (long)(started - item.Request.RequestedAtUtc).TotalMilliseconds;
        long activeMs = (long)(finished - started).TotalMilliseconds;
        long sent = item.Attempt?.BytesTransferred ?? 0;
        string peerHash = LogIdentity.PeerHash(item.Request.Username);
        if (state == UploadTransferState.Failed)
            UploadLogMessages.Failed(logger, exception, item.Request.TransferId, peerHash, failure, previousState, sent, queuedMs, activeMs);
        else
            UploadLogMessages.Terminal(logger, item.Request.TransferId, peerHash, state, sent, queuedMs, activeMs);
        return true;
    }

    private void Publish(Work item)
    {
        UploadTransferSnapshot snapshot = Snapshot(item);
        Action<UploadTransferSnapshot>? handlers = TransferChanged;
        if (handlers is null)
            return;
        foreach (Action<UploadTransferSnapshot> handler in Delegate.EnumerateInvocationList(handlers))
        {
            try
            {
                handler(snapshot);
            }
            catch
            {
                // Observability and history projections cannot affect a peer
                // transfer or scheduler accounting.
            }
        }
    }

    private void PublishQueueChanged()
    {
        Action? handlers = QueueChanged;
        if (handlers is null)
            return;
        foreach (Action handler in Delegate.EnumerateInvocationList(handlers))
        {
            try
            {
                handler();
            }
            catch
            {
                // Runtime summary observers are non-authoritative.
            }
        }
    }

    private UploadTransferSnapshot Snapshot(Work item)
    {
        lock (sync)
        {
            return new UploadTransferSnapshot(
                item.Request.TransferId,
                item.Revision,
                item.Request.Username,
                item.Request.RemotePath,
                item.Request.SizeBytes,
                item.Request.RequestedAtUtc,
                item.State,
                item.FailureReason,
                item.CancellationSource,
                item.BytesTransferred,
                item.BytesPerSecond,
                item.LastProgressAtUtc,
                item.Attempt is null
                    ? null
                    : new UploadAttemptSnapshot(
                        item.Attempt.AttemptId,
                        1,
                        item.Attempt.StartedAtUtc,
                        item.Attempt.FinishedAtUtc,
                        item.Attempt.BytesTransferred,
                        item.Attempt.BytesPerSecond),
                item.FinishedAtUtc,
                item.File,
                item.GroupRef,
                item.GroupDisplayPath,
                item.FailureMessage);
        }
    }

    private static TransferFileMetadataSnapshot ToTransferFileMetadata(
        ShareCatalogFile file)
    {
        int? Attribute(int type)
            => file.Attributes.FirstOrDefault(attribute => attribute.Type == type)?.Value;

        return new TransferFileMetadataSnapshot(
            FileName(file.RemotePath),
            file.SizeBytes,
            file.Extension,
            Attribute((int)FileAttributeType.BitRate),
            Attribute((int)FileAttributeType.BitDepth),
            Attribute((int)FileAttributeType.SampleRate),
            Attribute((int)FileAttributeType.Length));
    }

    private static string FileName(string remotePath)
    {
        int separator = Math.Max(remotePath.LastIndexOf('\\'), remotePath.LastIndexOf('/'));
        return separator < 0 ? remotePath : remotePath[(separator + 1)..];
    }

    private static string ContainingDirectory(string remotePath)
    {
        int separator = Math.Max(remotePath.LastIndexOf('\\'), remotePath.LastIndexOf('/'));
        return separator < 0 ? "" : remotePath[..separator];
    }

    /// <summary>
    /// The folder card an admitted request joins: the peer's current one for the
    /// folder, or a new one. A folder card is one download of the folder, not every
    /// request for it throughout daemon history. Called under <see cref="sync"/>.
    /// </summary>
    private FolderRun? JoinFolderRun(string username, string directory, string? retryGroupRef)
    {
        long now = Environment.TickCount64;
        var key = (username, directory);
        if (!folderRuns.TryGetValue(key, out FolderRun? run) || !run.IsOpen(now, folderRunGrace))
        {
            // A retry of an expired card keeps that card without reopening it to others.
            if (retryGroupRef is not null)
                return null;
            run = new FolderRun("upload-run:" + Guid.NewGuid().ToString("D"));
            folderRuns[key] = run;
            if (folderRuns.Count >= folderRunSweepAt)
            {
                // Amortized: finished folders are dropped once the map doubles.
                foreach (var (closedKey, closed) in folderRuns)
                    if (!closed.IsOpen(now, folderRunGrace))
                        folderRuns.Remove(closedKey);
                folderRunSweepAt = Math.Max(MinimumFolderRunSweep, folderRuns.Count * 2);
            }
        }
        else if (retryGroupRef is not null && retryGroupRef != run.GroupRef)
            return null;
        run.Unfinished++;
        return run;
    }

    private sealed class FolderRun(string groupRef)
    {
        public string GroupRef { get; } = groupRef;
        public int Unfinished { get; set; }
        public long FinishedAtTick { get; set; }
        public bool IsOpen(long now, TimeSpan grace)
            => Unfinished > 0 || now - FinishedAtTick < grace.TotalMilliseconds;
    }

    private static bool IsTerminal(UploadTransferState state)
        => state is UploadTransferState.Completed
            or UploadTransferState.Cancelled
            or UploadTransferState.Failed
            or UploadTransferState.Interrupted;

    private UploadCoordinatorAdmission Rejected(
        UploadAdmissionRejection rejection,
        string peerHash)
    {
        SharingTelemetry.RecordUploadRejected(rejection);
        UploadLogMessages.Rejected(logger, peerHash, rejection);
        return new(UploadAdmissionResultKind.Rejected, null, rejection);
    }

    private static UploadAdmissionRejection DisposeAndReturn(
        IShareCatalogLease? lease,
        UploadAdmissionRejection rejection)
    {
        lease?.Dispose();
        return rejection;
    }

    public async ValueTask DisposeAsync()
    {
        Work[] snapshot;
        lock (sync)
        {
            if (stopping)
                return;
            stopping = true;
            snapshot = work.Values.Where(item => !IsTerminal(item.State)).ToArray();
        }
        lifetime.Cancel();

        foreach (var item in snapshot.Where(
                     item => item.State == UploadTransferState.Queued))
        {
            lock (sync)
                item.CancellationSource = UploadCancellationSource.DaemonShutdown;
            item.RequestCancellation();
            UploadSchedulerMutationResult mutation =
                scheduler.CancelQueued(item.Request.TransferId);
            if (mutation.Removed is not null)
            {
                PublishQueueChanged();
                Terminalize(item, UploadTransferState.Interrupted, UploadFailureReason.None);
            }
            Dispatch(mutation.Grants);
        }

        try
        {
            await Task.WhenAll(activeTasks.Values).WaitAsync(shutdownGrace)
                .ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            Work[] active;
            lock (sync)
                active = work.Values.Where(item => !IsTerminal(item.State)).ToArray();
            foreach (var item in active)
            {
                lock (sync)
                    item.CancellationSource = UploadCancellationSource.DaemonShutdown;
                item.RequestCancellation();
            }

            try
            {
                TimeSpan cancellationWait = shutdownGrace < TimeSpan.FromSeconds(1)
                    ? shutdownGrace
                    : TimeSpan.FromSeconds(1);
                await Task.WhenAll(activeTasks.Values)
                    .WaitAsync(cancellationWait)
                    .ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                // Forced terminal arbitration below is idempotent. Late
                // callbacks cannot release scheduler accounting twice.
            }
        }
        foreach (var item in snapshot)
        {
            if (!Terminalize(
                    item,
                    UploadTransferState.Interrupted,
                    UploadFailureReason.None))
            {
                continue;
            }

            // Forced shutdown owns both terminal state and slot accounting.
            // A late protocol callback may repeat this operation, but scheduler
            // terminalization is idempotent and cannot release twice.
            UploadSchedulerMutationResult mutation =
                scheduler.Terminalize(item.Request.TransferId);
            if (mutation.Removed is not null)
                PublishQueueChanged();
            InterruptUndispatchedGrants(mutation.Grants);
        }
        lifetime.Dispose();
    }

    private sealed class Work(
        UploadAdmissionRequest request,
        IPEndPoint? endpoint,
        DateTimeOffset expectedModifiedAtUtc,
        TransferFileMetadataSnapshot file,
        string groupRef,
        string groupDisplayPath)
    {
        public UploadAdmissionRequest Request { get; } = request;
        public IPEndPoint? Endpoint { get; } = endpoint;
        public DateTimeOffset ExpectedModifiedAtUtc { get; } = expectedModifiedAtUtc;
        public TransferFileMetadataSnapshot File { get; } = file;
        public string GroupRef { get; } = groupRef;
        public string GroupDisplayPath { get; } = groupDisplayPath;
        public CancellationTokenSource Cancellation { get; } = new();
        public long LastProgressPublished { get; set; } = long.MinValue;
        /// <summary>How many times this file was queued again after the peer could not be reached.</summary>
        public int Retry { get; init; }
        /// <summary>The folder card this upload keeps open while unfinished.</summary>
        public FolderRun? Run { get; init; }
        public CancellationTokenSource? Stall { get; set; }
        public long StallArmedAt { get; set; } = long.MinValue;
        public void RequestCancellation()
        {
            // Cancellation runs outside the coordinator lock. A terminal
            // persistence acknowledgement can retire and dispose this work first.
            try { Cancellation.Cancel(); }
            catch (ObjectDisposedException) { }
        }
        public UploadTransferState State { get; set; } = UploadTransferState.Queued;
        public UploadFailureReason FailureReason { get; set; }
        public string? FailureMessage { get; set; }
        public UploadCancellationSource CancellationSource { get; set; }
        public long BytesTransferred { get; set; }
        public double BytesPerSecond { get; set; }
        public DateTimeOffset? LastProgressAtUtc { get; set; }
        public MutableAttempt? Attempt { get; set; }
        public DateTimeOffset? FinishedAtUtc { get; set; }
        public long Revision { get; set; } = 1;
    }

    private sealed class MutableAttempt(
        Guid attemptId,
        DateTimeOffset startedAtUtc)
    {
        public Guid AttemptId { get; } = attemptId;
        public long StartOffset { get; set; }
        public DateTimeOffset StartedAtUtc { get; } = startedAtUtc;
        public DateTimeOffset? FinishedAtUtc { get; set; }
        public long BytesTransferred { get; set; }
        public double BytesPerSecond { get; set; }
    }

    private sealed class UploadDomainException(UploadFailureReason reason) : Exception(reason switch
    {
        UploadFailureReason.Denied => "Upload access was denied.",
        UploadFailureReason.InvalidOffset => "The peer requested an invalid resume offset.",
        UploadFailureReason.NotShared => "The file is no longer shared.",
        UploadFailureReason.Unavailable => "The shared file changed or is unavailable.",
        _ => "The upload failed.",
    })
    {
        public UploadFailureReason Reason { get; } = reason;
    }
}

internal static partial class UploadLogMessages
{
    [LoggerMessage(4318, LogLevel.Debug, "Upload {TransferId}: all file bytes reported; awaiting transfer completion")]
    public static partial void AllBytesReported(ILogger logger, Guid transferId);

    [LoggerMessage(4319, LogLevel.Debug, "Upload {TransferId}: peer hash {PeerHash} could not be reached; queueing it again in {DelaySeconds} s (retry {Retry} of {Retries})")]
    public static partial void RetryScheduled(ILogger logger, Guid transferId, string peerHash, long delaySeconds, int retry, int retries);

    [LoggerMessage(4316, LogLevel.Debug, "Could not report measured upload speed to the Soulseek server")]
    public static partial void SpeedReportFailed(ILogger logger, Exception exception);

    [LoggerMessage(4315, LogLevel.Error, "Upload admission failed for peer hash {PeerHash}")]
    public static partial void AdmissionFailed(ILogger logger, Exception exception, string peerHash);

    [LoggerMessage(
        EventId = 4310,
        EventName = "upload.accepted",
        Level = LogLevel.Information,
        Message = "Accepted upload {TransferId} for peer hash {PeerHash} ({SizeBytes} bytes)")]
    public static partial void Accepted(
        ILogger logger, Guid transferId, string peerHash, long sizeBytes);

    [LoggerMessage(
        EventId = 4311,
        EventName = "upload.duplicate",
        Level = LogLevel.Debug,
        Message = "Coalesced duplicate upload {TransferId} for peer hash {PeerHash}")]
    public static partial void Duplicate(
        ILogger logger, Guid transferId, string peerHash);

    [LoggerMessage(
        EventId = 4312,
        EventName = "upload.rejected",
        Level = LogLevel.Debug,
        Message = "Rejected upload request for peer hash {PeerHash}: {Rejection}")]
    public static partial void Rejected(
        ILogger logger, string peerHash, UploadAdmissionRejection rejection);

    [LoggerMessage(
        EventId = 4313,
        EventName = "upload.terminal",
        Level = LogLevel.Information,
        Message = "Upload {TransferId}: {State} ({BytesTransferred} bytes sent, queued {QueuedMs} ms, active {ActiveMs} ms, peer hash {PeerHash})")]
    public static partial void Terminal(
        ILogger logger, Guid transferId, string peerHash, UploadTransferState state,
        long bytesTransferred, long queuedMs, long activeMs);

    [LoggerMessage(
        EventId = 4314,
        EventName = "upload.failed",
        Level = LogLevel.Error,
        Message = "Upload {TransferId} for peer hash {PeerHash} failed during {PreviousState}: {FailureReason} ({BytesTransferred} bytes sent, queued {QueuedMs} ms, active {ActiveMs} ms)")]
    public static partial void Failed(
        ILogger logger, Exception? exception, Guid transferId, string peerHash, UploadFailureReason failureReason, UploadTransferState previousState,
        long bytesTransferred, long queuedMs, long activeMs);
}
