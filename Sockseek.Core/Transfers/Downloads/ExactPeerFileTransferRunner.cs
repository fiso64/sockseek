using Sockseek.Api;
using TransferFailureReason = Sockseek.Core.Events.TransferFailureReason;
using System.Net.Sockets;
using Soulseek;
using Sockseek.Core.Jobs;
using Sockseek.Core.Models;

using File = System.IO.File;
using Sockseek.Core.Settings;
using Sockseek.Core.Transfers;
using Sockseek.Core.Transfers.Downloads;
using Sockseek.Core.Events;
using Microsoft.Extensions.Logging.Abstractions;

namespace Sockseek.Core.Services;

internal sealed class DownloadCancelledException(OperationCanceledException cause)
    : OperationCanceledException("The download was cancelled.", cause, cause.CancellationToken);


public sealed record ExactFileTransferResult(
    string OutputPath,
    PeerFileTarget Target,
    Guid? TransferId = null,
    int AttemptCount = 0)
{
    // Completed exact-file work without a network transfer came from a local copy.
    public bool Reused => TransferId == null;
}

public enum ExactFileTransferStatus
{
    Completed,
    AlreadyExists,
    ManuallySkipped,
}

public sealed record ExactFileTransferOutcome(
    ExactFileTransferStatus Status,
    ExactFileTransferResult? Result,
    PeerFileTarget Target)
{
    public static ExactFileTransferOutcome Completed(ExactFileTransferResult result)
        => new(ExactFileTransferStatus.Completed, result, result.Target);

    public static ExactFileTransferOutcome ManuallySkipped(PeerFileTarget target)
        => new(ExactFileTransferStatus.ManuallySkipped, null, target);

    public static ExactFileTransferOutcome AlreadyExists(PeerFileTarget target, string outputPath)
        => new(
            ExactFileTransferStatus.AlreadyExists,
            new ExactFileTransferResult(outputPath, target),
            target);
}

public sealed class ExactPeerFileTransferRunner
{
    private readonly ISoulseekClient client;
    private readonly SoulseekClientManager clientManager;
    private readonly ActiveDownloadTracker activeDownloads;
    private readonly DownloadEvents events;
    private readonly PeerTransferMonitor peerTransfers;
    private readonly DownloadFileOperations fileOperations;
    private readonly DownloadSlots slots;
    private readonly ILogger<ExactPeerFileTransferRunner> logger;

    private readonly CancellationToken shutdown;

    internal ExactPeerFileTransferRunner(ISoulseekClient client,
                        SoulseekClientManager clientManager,
                        ActiveDownloadTracker activeDownloads,
                        DownloadEvents events,
                        PeerTransferMonitor peerTransfers,
                        DownloadFileOperations fileOperations,
                        DownloadSlots slots,
                        ILogger<ExactPeerFileTransferRunner>? logger = null, CancellationToken shutdown = default)
    {
        this.shutdown = shutdown;
        this.client = client;
        this.clientManager = clientManager;
        this.activeDownloads = activeDownloads;
        this.events = events;
        this.peerTransfers = peerTransfers;
        this.fileOperations = fileOperations;
        this.slots = slots;
        this.logger = logger ?? NullLogger<ExactPeerFileTransferRunner>.Instance;
    }

    internal static string IncompletePath(string outputPath, bool noIncompleteExt, Guid? selectionId = null)
    {
        if (noIncompleteExt) return outputPath;
        string name = selectionId?.ToString("N") ?? Path.GetFileName(outputPath);
        return Path.Combine(Path.GetDirectoryName(outputPath)!, Utils.FitPathComponent(name + OutputStaging.IncompleteExtension));
    }

    // TODO [ARCHITECTURE]: Split this method. Output staging, the attempt/retry loop and the
    // terminal classification (who cancelled, why it failed) are interleaved
    // through nested lambdas, local functions and three catch blocks.
    public async Task<ExactFileTransferOutcome> DownloadFile(
        PeerFileTarget target,
        string outputPath,
        FileDownloadJob owner,
        TransferSettings transfer,
        string? parentDir,
        int maxStaleTimeMs,
        CancellationToken? ct = null,
        bool publishToDuplicateCache = true,
        Job? parentJob = null,
        bool completeAfterPlacement = false,
        bool allowOverwrite = true,
        bool allowReuse = true)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(owner);
        if (maxStaleTimeMs <= 0)
            throw new ArgumentOutOfRangeException(nameof(maxStaleTimeMs));

        // Interactive selections settle filename collisions with the finished bytes. So does
        // a track downloaded on its own: its name is whatever the peer called the file, so a
        // file already at that path says nothing about being the same track. Inside a folder
        // download the path does identify the file, and an existing one is kept.
        bool handPicked = owner.IsHandPicked || parentJob?.IsHandPicked == true;
        bool selectionLayout = handPicked || owner is SongJob && parentJob is not DirectoryDownloadJob;
        CancellationToken cancellationToken = ct ?? CancellationToken.None;
        // The slot covers asking the peer and nothing else: every wait below
        // gives it up, and each request takes it again. A file in a fan-out
        // arrives with its place in line already reserved.
        using var requestSlot = owner.RequestSlot ?? slots.NewPeerRequestSlot();
        requestSlot.Reserve();
        using var outputClaim = await fileOperations.ClaimOutputPathAsync(
            outputPath,
            cancellationToken,
            beforeWaiting: requestSlot.Release).ConfigureAwait(false);

        var transferId = TransferIds.New();
        string directory = Path.GetDirectoryName(outputPath)!;
        string incompleteOutputPath = IncompletePath(outputPath, transfer.NoIncompleteExt, handPicked ? transferId : null);
        try
        {
            // Decided before the peer is asked, and while disconnected: a file
            // that exists or was already fetched needs no transfer.
            var reused = await fileOperations.TryReuseAsync(target, outputPath, owner.Id, owner.WorkflowId,
                publishToDuplicateCache, allowOverwrite, allowReuse, owner as SongJob, selectionLayout, incompleteOutputPath);
            if (reused != null) return reused;
        }
        catch (DownloadDestinationException ex)
        {
            events.RaiseTransferFailed(transferId, owner, target, outputPath, 0, target.Size ?? 0, 0,
                TransferFailureReason.LocalStorageError, ex);
            throw;
        }
        if (!clientManager.IsConnectedAndLoggedIn) requestSlot.Release();
        await clientManager.WaitUntilReadyAsync(cancellationToken);

        // The file is opened when the peer starts to send it: one waiting in a
        // queue holds no handle and leaves nothing on disk. A destination that
        // looked free above is therefore only known to be writable at that point.
        DownloadFileOperations.DownloadOutput? output = null;
        ExactFileTransferOutcome? reusedAtOpen = null;
        DownloadDestinationException? openFailure = null;
        async Task<Stream> OpenOutputAsync()
        {
            if (output != null) return output.Stream;
            try
            {
                // The wait may have been long: the same file can have arrived meanwhile.
                var prepared = await fileOperations.PrepareAsync(target, outputPath, incompleteOutputPath, owner.Id, owner.WorkflowId,
                    publishToDuplicateCache, allowOverwrite, allowReuse, owner as SongJob, selectionLayout);
                if (prepared.Reused != null)
                {
                    reusedAtOpen = prepared.Reused;
                    throw new OperationCanceledException("The file no longer needs to be transferred.");
                }
                output = prepared.Output!;
                incompleteOutputPath = output.Path;
                return output.Stream;
            }
            catch (DownloadDestinationException ex)
            {
                openFailure = ex;
                throw;
            }
        }
        int attemptCount = 0;
        Guid currentAttemptId = Guid.Empty;
        Guid waitedAttemptId = Guid.Empty;
        long totalBytes = target.Size ?? 0;
        long lastProgressPublished = long.MinValue;
        // Whether the peer has answered the current request. One that could not
        // be reached is not asked again at once, by this file or the next.
        bool peerAnswered = false;
        var peerTurn = peerTransfers.TurnFor(client, target.Username);

        PeerTransferMonitor.PeerTransferActivity? staleActivity = null;
        var transferOptions = new TransferOptions(
            disposeOutputStreamOnCompletion: false,
            stateChanged: (state) =>
            {
                if (state.Transfer.Size is { } negotiatedSize && negotiatedSize > 0)
                {
                    totalBytes = negotiatedSize;
                    owner.FileSize = negotiatedSize;
                }
                // The peer can finish before local writes, placement, or an attempt retry.
                // Only the owner of the output publishes the download’s terminal state.
                if (state.Transfer.State.HasFlag(TransferStates.Completed))
                {
                    owner.BytesTransferred = state.Transfer.BytesTransferred;
                    if (owner.BytesTransferred > 0)
                        events.RaiseDownloadProgress(transferId, owner, target, outputPath,
                            owner.BytesTransferred, totalBytes, state.Transfer.AverageSpeed);
                    staleActivity?.ReportState(state.Transfer);
                    return;
                }
                events.RaiseDownloadStateChanged(
                    transferId,
                    owner,
                    target,
                    outputPath,
                    state.Transfer.State,
                    state.Transfer.BytesTransferred,
                    totalBytes,
                    state.Transfer.AverageSpeed);
                // After the event: a queue position asked for now is reported after the queued state.
                staleActivity?.ReportState(state.Transfer);
                // The peer has the request: it now sends the file or keeps it queued.
                // The next file in line asks once the monitor knows of this one.
                if (state.Transfer.State.HasFlag(TransferStates.Queued | TransferStates.Remotely)
                    || (state.Transfer.State & (TransferStates.Initializing | TransferStates.InProgress)) != 0)
                {
                    peerAnswered = true;
                    peerTurn.PeerHasRequest();
                    requestSlot.Release();
                }
            },
            progressUpdated: (progress) =>
            {
                staleActivity?.ReportProgress(progress.Transfer);
                owner.BytesTransferred = progress.Transfer.BytesTransferred;
                // Soulseek reports every network read. Keep liveness and byte
                // tracking exact, but don't rebuild public/persistent state for
                // every chunk. State transitions publish final progress as well.
                long now = Environment.TickCount64;
                if (lastProgressPublished != long.MinValue && now - lastProgressPublished < 250
                    && progress.Transfer.BytesTransferred != totalBytes)
                    return;
                lastProgressPublished = now;
                events.RaiseDownloadProgress(
                    transferId,
                    owner,
                    target,
                    outputPath,
                    progress.Transfer.BytesTransferred,
                    totalBytes,
                    progress.Transfer.AverageSpeed);
            }
        );

        ActiveDownload? activeDownload = null;
        async ValueTask DeleteIncompleteDownloadAfterFailureAsync()
        {
            // Nothing was written unless the peer started sending.
            if (output == null) return;
            try
            {
                // A close that fails, as on a full disk, must not keep the partial file.
                try { await output.DisposeAsync(); }
                catch (IOException) { }
                await fileOperations.DeleteIncompleteAsync(
                    incompleteOutputPath, CleanupRootForIncompletePath(incompleteOutputPath, parentDir));
            }
            catch (Exception ex)
            {
                DownloadLogMessages.CleanupFailed(
                    logger,
                    "incomplete-transfer",
                    ex.GetType().Name);
            }
        }

        void CancelAttempt(TransferCancellationReason reason)
        {
            // A file that was still waiting for its turn has asked no peer.
            if (currentAttemptId == Guid.Empty) return;
            events.RaiseTransferAttemptCancelled(transferId, currentAttemptId, Math.Max(attemptCount, 1),
                owner, target, outputPath, reason);
        }

        void FailTransfer(TransferFailureReason reason, Exception exception)
            => events.RaiseTransferFailed(transferId, owner, target, outputPath, owner.BytesTransferred,
                totalBytes, Math.Max(attemptCount, 1), reason, exception);

        void CancelTransfer(TransferCancellationReason reason)
        {
            CancelAttempt(reason);
            events.RaiseTransferCancelled(transferId, owner, target, outputPath, owner.BytesTransferred,
                totalBytes, Math.Max(attemptCount, 1), reason);
        }

        try
        {
            using var downloadCts = ct != null
                ? CancellationTokenSource.CreateLinkedTokenSource((CancellationToken)ct)
                : new CancellationTokenSource();

            owner.UpdateActivity(JobActivityPhase.Downloading);
            owner.FileSize = target.Size;
            activeDownload = new ActiveDownload(transferId, owner, target, outputPath, downloadCts, parentJob);
            activeDownloads.TryAdd(activeDownload);

            events.RaiseDownloadStarted(transferId, owner, target, outputPath);

            int maxRetries = checked(transfer.UnknownErrorRetries + 1);
            bool correctedSize = false;
            while (true)
            {
                // A hand-picked file has no other source: while its peer is
                // held it waits with the peer's other files. A file that just
                // failed is waiting already. Any other looks with the slot in
                // hand, so that files in line behind a refused one find the
                // peer held.
                while (owner.IsHandPicked)
                {
                    var wait = peerTurn.TakeWait();
                    if (wait == null)
                    {
                        await requestSlot.AcquireAsync(downloadCts.Token);
                        wait = peerTurn.WaitIfHeld(downloadCts.Token);
                        if (wait == null) break;
                    }
                    requestSlot.Release();
                    events.RaiseDownloadWaitingForPeer(transferId, owner, target, outputPath);
                    await wait;
                }
                // The turn to ask can come hours after the last look at our own session.
                if (!clientManager.IsConnectedAndLoggedIn)
                {
                    requestSlot.Release();
                    await clientManager.WaitUntilReadyAsync(downloadCts.Token);
                }
                try
                {
                    await requestSlot.AcquireAsync(downloadCts.Token);
                    // Ends this request alone when the peer has gone silent.
                    using var request = CancellationTokenSource.CreateLinkedTokenSource(downloadCts.Token);
                    var requestToken = request.Token;
                    peerAnswered = false;
                    // Asking again after waiting for the peer continues the attempt
                    // that waited: however long the wait, it is one attempt.
                    if (waitedAttemptId != Guid.Empty) currentAttemptId = waitedAttemptId;
                    else
                    {
                        attemptCount++;
                        currentAttemptId = TransferAttemptIds.New();
                    }
                    waitedAttemptId = Guid.Empty;
                    events.RaiseTransferAttemptStarted(
                        transferId,
                        currentAttemptId,
                        attemptCount,
                        owner,
                        target,
                        outputPath,
                        incompleteOutputPath);
                    var completed = await peerTransfers.WatchPeerTransferAsync(
                        activeDownload,
                        maxStaleTimeMs,
                        async activity =>
                        {
                            staleActivity = activity;
                            try
                            {
                                // Resume from the same peer to preserve progress. We accept that
                                // a same-size replacement at this path can mix two revisions.
                                long startOffset = output?.Stream.Position ?? 0;
                                // Like Nicotine+, a fresh request takes the size the peer starts
                                // sending with: Soulseek.NET rejects any other size without telling
                                // the peer, which then holds its upload slot for us until it gives up.
                                // A resumed request keeps the size its bytes belong to.
                                return await client.DownloadAsync(target.Username, target.Filename,
                                    OpenOutputAsync,
                                    startOffset > 0 ? target.Size : null,
                                    startOffset: startOffset,
                                    options: transferOptions,
                                    cancellationToken: requestToken);
                            }
                            catch (OperationCanceledException) when (requestToken.IsCancellationRequested
                                && !downloadCts.IsCancellationRequested && reusedAtOpen == null)
                            {
                                throw new TimeoutException(
                                    $"Peer '{target.Username}' sent nothing for {maxStaleTimeMs / 1000} seconds.");
                            }
                            catch (Exception) when (openFailure != null)
                            {
                                // The transport wraps what the open threw; callers act on the original.
                                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(openFailure);
                                throw;
                            }
                            catch (Exception ex) when (ex is not OperationCanceledException && FailureReason(ex) == TransferFailureReason.Denied)
                            {
                                throw new TransferRejectedException($"Peer '{target.Username}' refused the download. {DownloadOutcomes.FailureMessage(ex)}", ex);
                            }
                            finally
                            {
                                staleActivity = null;
                            }
                        }, client, position => events.RaiseDownloadQueuePosition(
                            transferId, owner, target, outputPath, position),
                        // A hand-picked file whose peer has gone silent waits for the peer.
                        endStaleRequest: owner.IsHandPicked ? request.Cancel : null);
                    requestSlot.Release();
                    if (completed.Size is { } completedSize && completedSize != target.Size)
                    {
                        // Some peers announce a malformed zero size, of which nothing is read.
                        if (completedSize <= 0 && target.Size > 0)
                            throw new TransferSizeMismatchException(
                                $"Transfer aborted: the remote size of {completedSize} does not match expected size {target.Size}",
                                target.Size.Value, completedSize);
                        target = target.WithSize(completedSize);
                        owner.FileSize = totalBytes = completedSize;
                    }
                    long received = output?.Stream.Position ?? 0;
                    if (target.Size is >= 0 && received != target.Size.Value)
                        throw new EndOfStreamException(
                            $"Received {received} of {target.Size.Value} expected bytes.");
                    // The transport opens the output before any transfer can succeed.
                    await output!.DisposeAsync();
                    events.RaiseTransferAttemptCompleted(
                        transferId,
                        currentAttemptId,
                        attemptCount,
                        owner,
                        target,
                        outputPath);
                    break;
                }
                catch (Exception e) when (e is not OperationCanceledException && reusedAtOpen == null)
                {
                    var sizeChange = e as TransferSizeMismatchException;
                    bool correctSize = !correctedSize && sizeChange is { RemoteSize: > 0 }
                        && sizeChange.RemoteSize != target.Size;
                    if (correctSize) maxRetries = checked(maxRetries + 1);
                    // A request our own lost session ended says nothing about the
                    // peer: a hand-picked file asks again when we are back.
                    bool sessionLost = owner.IsHandPicked && !clientManager.IsConnectedAndLoggedIn
                        && IsRetryableTransferFailure(e);
                    bool canRetry = correctSize || sessionLost || IsRetryableTransferFailure(e)
                        && attemptCount < maxRetries;
                    // Ordinary retries are for a transfer the peer had begun.
                    PeerWait? wait = !correctSize && !sessionLost && owner.IsHandPicked
                        ? PeerMayServeLater(e, retriesLeft: canRetry && peerAnswered) : null;
                    // TODO: Think about a back-off for a peer that answers but whose
                    // transfers always fail. It is asked again every interval, and
                    // sooner whenever it answers, for as long as files wait. Nicotine+
                    // does the same.
                    if (wait is { } reason)
                    {
                        peerTurn.Hold(reason, downloadCts.Token);
                        waitedAttemptId = currentAttemptId;
                    }
                    else if (e is TransferRejectedException)
                        peerTransfers.PeerAnswered(target.Username);
                    canRetry |= wait != null;
                    // Given up only now, so that the next file in line finds the peer held.
                    requestSlot.Release();

                    DownloadLogMessages.TransferAttemptFailed(
                        logger,
                        FailureReason(e) is TransferFailureReason.PeerFailure or TransferFailureReason.LocalStorageError ? e : null,
                        transferId,
                        attemptCount,
                        maxRetries,
                        owner.Id,
                        $"{e.GetType().Name}: {e.Message}");
                    events.RaiseTransferAttemptFailed(
                        transferId,
                        currentAttemptId,
                        attemptCount,
                        owner,
                        target,
                        outputPath,
                        e, FailureReason(e));
                    events.RaiseDownloadAttemptFailed(transferId, owner, target, outputPath, incompleteOutputPath, attemptCount, maxRetries, e);
                    // The attempt has ended: a later cancellation is not its end.
                    currentAttemptId = Guid.Empty;

                    if (!canRetry)
                        throw;

                    if (correctSize)
                    {
                        // A resumed request found the file changed. Like Nicotine+, treat
                        // a positive negotiated size as newer and discard partial data:
                        // resuming it could mix two versions of the remote file.
                        // Soulseek.NET throws before opening the stream, so this
                        // needs a new request. Allow one correction independently
                        // of network retries; a repeatedly changing file must fail.
                        // TODO [UPSTREAM-BUG]: Soulseek.NET also rejects malformed zero sizes
                        // from some peers. Nicotine retains the known size in that
                        // case; we need upstream negotiation support to do so safely.
                        target = target.WithSize(sizeChange!.RemoteSize);
                        owner.FileSize = totalBytes = sizeChange.RemoteSize;
                        if (output != null) await fileOperations.ResetPartialAsync(output.Stream);
                        owner.BytesTransferred = 0;
                        lastProgressPublished = long.MinValue;
                        correctedSize = true;
                    }
                }
            }
        }
        catch (Exception) when (reusedAtOpen != null)
        {
            // The file is in place without this request: the request ends, and
            // the download is complete with the copy that was found.
            activeDownloads.TryRemove(transferId, out _);
            CancelAttempt(TransferCancellationReason.OwningJob);
            string reusedPath = reusedAtOpen.Result!.OutputPath;
            long reusedBytes = File.Exists(reusedPath) ? new FileInfo(reusedPath).Length : totalBytes;
            owner.BytesTransferred = reusedBytes;
            // A caller that completes the transfer itself gets it as its own, like a sent file.
            if (completeAfterPlacement && reusedAtOpen.Status == ExactFileTransferStatus.Completed)
                return ExactFileTransferOutcome.Completed(
                    new ExactFileTransferResult(reusedPath, target, transferId, Math.Max(attemptCount, 1)));
            events.RaiseTransferCompleted(transferId, owner, target, reusedPath, reusedBytes, Math.Max(attemptCount, 1));
            return reusedAtOpen;
        }
        catch (OperationCanceledException) when (activeDownload?.IsStaleCancelled == true)
        {
            await DeleteIncompleteDownloadAfterFailureAsync();

            var staleException = new StaleDownloadException(
                target,
                activeDownload.StaleMaxStaleTimeMs ?? maxStaleTimeMs);
            events.RaiseDownloadAttemptFailed(transferId, owner, target, outputPath, incompleteOutputPath, Math.Max(attemptCount, 1), Math.Max(attemptCount, 1), staleException);
            CancelAttempt(TransferCancellationReason.Stale);
            FailTransfer(TransferFailureReason.Stale, staleException);
            throw staleException;
        }
        catch (Exception ex)
        {
            bool stopped = ex is OperationCanceledException && shutdown.IsCancellationRequested
                && activeDownload?.UserCancelled != true
                && owner.CancellationSource == JobCancellationSource.None
                && (parentJob is null || parentJob.CancellationSource == JobCancellationSource.None);
            await DeleteIncompleteDownloadAfterFailureAsync();

            if (activeDownloads.TryRemove(transferId, out var ad) && ad.IsManuallySkipped)
            {
                CancelTransfer(TransferCancellationReason.ManualSkip);
                return ExactFileTransferOutcome.ManuallySkipped(target);
            }

            if (ex is OperationCanceledException cancelled
                && (activeDownload?.Cts.IsCancellationRequested == true || ct?.IsCancellationRequested == true))
            {
                // A cancelled token alone does not say who asked. Only an explicit
                // request on this transfer or its jobs is the user's.
                bool requested = activeDownload?.UserCancelled == true
                    || IsUserRequest(owner.CancellationSource) || IsUserRequest(parentJob?.CancellationSource);
                CancelTransfer(stopped ? TransferCancellationReason.DaemonShutdown
                    : requested ? TransferCancellationReason.Requested : TransferCancellationReason.OwningJob);
                if (ct?.IsCancellationRequested != true)
                    throw new DownloadCancelledException(cancelled);
            }
            else
            {
                if (ex is OperationCanceledException)
                {
                    events.RaiseTransferAttemptFailed(
                        transferId,
                        currentAttemptId,
                        Math.Max(attemptCount, 1),
                        owner,
                        target,
                        outputPath,
                        ex, FailureReason(ex));
                }
                FailTransfer(FailureReason(ex), ex);
            }

            throw;
        }


        long completedBytes;
        long PublishOutput(DownloadFileOperations.Cache cache)
        {
            if (selectionLayout)
            {
                var placed = cache.PlaceFile(incompleteOutputPath, outputPath, directory);
                if (placed.Matched && !DownloadFileOperations.PathEquals(incompleteOutputPath, placed.Path))
                    Utils.DeleteFileAndParentsIfEmpty(incompleteOutputPath, directory);
                outputPath = placed.Path;
            }
            else
            {
                cache.InvalidatePath(outputPath);
                Utils.MoveAndDeleteParent(incompleteOutputPath, outputPath, directory);
            }
            if (publishToDuplicateCache) cache.Publish(outputPath, target, owner.WorkflowId);
            return !completeAfterPlacement && File.Exists(outputPath)
                ? new FileInfo(outputPath).Length : target.Size ?? owner.BytesTransferred;
        }
        try
        {
            completedBytes = await fileOperations.WithCacheAsync(PublishOutput);
        }
        catch (Exception ex)
        {
            activeDownloads.TryRemove(transferId, out _);
            try
            {
                await fileOperations.DeleteIncompleteAsync(incompleteOutputPath, Path.GetDirectoryName(outputPath));
            }
            catch (Exception cleanupEx)
            {
                DownloadLogMessages.CleanupFailed(
                    logger,
                    "finalization-incomplete-transfer",
                    cleanupEx.GetType().Name);
            }

            var finalizationException = new DownloadDestinationException(
                $"Failed to rename incomplete file from '{incompleteOutputPath}' to '{outputPath}'.",
                ex);
            FailTransfer(TransferFailureReason.LocalStorageError, finalizationException);
            throw finalizationException;
        }

        var result = new ExactFileTransferResult(outputPath, target, transferId, Math.Max(attemptCount, 1));
        activeDownloads.TryRemove(transferId, out _);

        if (target.Size is > 0)
            owner.BytesTransferred = target.Size.Value;

        if (!completeAfterPlacement)
        {
            events.RaiseTransferCompleted(
                transferId,
                owner,
                target,
                outputPath,
                completedBytes,
                Math.Max(attemptCount, 1));
        }

        return ExactFileTransferOutcome.Completed(result);
    }

    private static bool IsUserRequest(JobCancellationSource? source)
        => source is JobCancellationSource.UserRequestedJob or JobCancellationSource.UserRequestedWorkflow
            or JobCancellationSource.UserRequestedAllJobs;

    private static TransferFailureReason FailureReason(Exception exception)
    {
        var reason = TransferFailureReason.PeerFailure;
        for (Exception? cause = exception; cause != null; cause = cause.InnerException)
        {
            if (cause is DownloadDestinationException) return TransferFailureReason.LocalStorageError;
            if (cause is TransferRejectedException) return TransferFailureReason.Denied;
            if (cause is TimeoutException or SocketException { SocketErrorCode: SocketError.TimedOut })
                return TransferFailureReason.TimedOut;
            if (cause is TransferSizeMismatchException) return TransferFailureReason.FileChanged;
            if (cause is ConnectionException or UserOfflineException or UserEndPointException
                or UserNotFoundException or OperationCanceledException or SocketException)
                reason = TransferFailureReason.ConnectionFailed;
        }
        return reason;
    }

    /// <summary>Why a failed attempt should wait for the peer instead of ending the download, if it should.</summary>
    private static PeerWait? PeerMayServeLater(Exception exception, bool retriesLeft)
    {
        for (Exception? cause = exception; cause is not null; cause = cause.InnerException)
        {
            if (cause is UserOfflineException) return PeerWait.Offline;
            // The peer's own queue limits, in the words clients send them.
            if (cause is TransferRejectedException && (cause.Message.Contains("Too many files", StringComparison.OrdinalIgnoreCase)
                || cause.Message.Contains("Too many megabytes", StringComparison.OrdinalIgnoreCase)
                || cause.Message.Contains("User limit of", StringComparison.OrdinalIgnoreCase)
                || cause.Message.Contains("Pending shutdown", StringComparison.OrdinalIgnoreCase)))
                return PeerWait.QueueFull;
        }
        return !retriesLeft && IsRetryableTransferFailure(exception)
            && FailureReason(exception) is TransferFailureReason.ConnectionFailed or TransferFailureReason.TimedOut
            ? PeerWait.Unreachable : null;
    }

    private static bool IsRetryableTransferFailure(Exception exception)
    {
        // Soulseek.NET wraps stream/open failures. Retrying the same unavailable
        // file, permissions or size contract cannot recover a network interruption.
        for (Exception? cause = exception; cause is not null; cause = cause.InnerException)
        {
            if (cause is OperationCanceledException or FileNotFoundException or DirectoryNotFoundException
                or UnauthorizedAccessException or UserNotFoundException or TransferRejectedException
                or TransferSizeMismatchException or TransferStreamException or StaleDownloadException or DownloadDestinationException)
                return false;
        }
        return true;
    }

    private static string CleanupRootForIncompletePath(string path, string? parentDir)
    {
        if (string.IsNullOrWhiteSpace(parentDir))
            return "";

        var stagingRoot = Path.Join(parentDir, OutputStaging.DirectoryName);
        return Utils.IsInDirectory(path, stagingRoot, strict: true)
            ? stagingRoot
            : parentDir;
    }
}
