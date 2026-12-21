using Sockseek.Api;
using TransferFailureReason = Sockseek.Core.Events.TransferFailureReason;
using Sockseek.Core.Transfers.Downloads;
using Sockseek.Core.Jobs;
using Sockseek.Core.Models;
using Sockseek.Core.Services;
using Sockseek.Core.Settings;
using Sockseek.Core.Diagnostics;

namespace Sockseek.Core;

internal sealed class SongDownloadExecutor
{
    private readonly DownloadExecutionContext context;
    private readonly JobOrchestrator jobs;
    private readonly SongDownloadFallbackRunner fallbackRunner;
    private readonly ILogger<SongDownloadExecutor> logger;

    public SongDownloadExecutor(DownloadExecutionContext context, JobOrchestrator jobs)
    {
        this.context = context;
        this.jobs = jobs;
        logger = context.LoggerFactory.CreateLogger<SongDownloadExecutor>();
        fallbackRunner = new SongDownloadFallbackRunner(context);
    }

    public async Task<JobOutcome> ProcessSongDownload(
        SongJob job,
        Job downloadOwner,
        FileManager organizer,
        CancellationToken parentToken)
    {
        var config = job.Config;

        // If ResolvedTarget is set, pre-populate Candidates so search is skipped.
        if (job.ResolvedTarget != null && job.Candidates == null)
            job.Candidates = new List<FileCandidate> { job.ResolvedTarget };

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(job.Cts!.Token);
        return await DownloadSong(job, downloadOwner, config, organizer, cts, () => jobs.CancellationSourceFor(job, parentToken));
    }

    public async Task<JobOutcome> CommitAndFinalizeSong(
        SongJob song,
        Job parentJob,
        JobOutcome outcome,
        JobContext jobCtx,
        FileManager organizer,
        bool finalizePlacement,
        bool updateIndexes)
    {
        DownloadExecutorCoordinator.ApplyPreCommitOutcomeMetadata(song, outcome);
        if (outcome.TerminalOutcome != JobTerminalOutcome.Cancelled)
            outcome = await PlaceSongAndCompleteTransfer(song, parentJob, outcome, jobCtx, organizer, finalizePlacement);
        else
            outcome = await RunOnCompleteIfApplicable(parentJob, song, jobCtx, outcome);

        outcome = DownloadExecutorCoordinator.OutcomeWithCurrentMetadata(song, outcome);
        JobOutcomeCommitter.Commit(song, outcome);

        if (updateIndexes)
        {
            DownloadLogMessages.JobDecision(
                logger,
                song.Id,
                "updating output indexes",
                (jobCtx.IndexEditor is null ? 0 : 1) + (jobCtx.PlaylistEditor is null ? 0 : 1));
            context.UpdateOutputs(song, jobCtx);
        }

        return outcome;
    }

    public async Task<JobOutcome> RunOnCompleteIfApplicable(Job job, SongJob? song, JobContext ctx, JobOutcome outcome)
    {
        if (outcome.SkipReason == JobSkipReason.AlreadyExists && !string.IsNullOrEmpty(outcome.DownloadPath)
            && OnCompleteExecutor.HasUnfinishedExport(job, song, ctx))
            outcome = JobOutcome.Done(outcome.DownloadPath, reused: true);
        if (!OnCompleteExecutor.HasApplicableCommand(job, song, outcome))
            return outcome;

        var activityJob = song ?? job;
        activityJob.UpdateActivity(JobActivityPhase.RunningOnComplete);
        return await OnCompleteExecutor.ExecuteAsync(
            job,
            song,
            ctx,
            outcome,
            context.Events,
            logger,
            context.Runtime.Token);
    }

    public async Task<JobOutcome> DownloadEmbeddedSong(
        SongJob song,
        Job parentJob,
        DownloadSettings config,
        FileManager organizer,
        CancellationTokenSource groupCts,
        bool cancelGroupOnFail)
    {
        if (song.LifecycleState != JobLifecycleState.Pending) return JobOutcome.NoChange();

        song.WorkflowId = parentJob.WorkflowId;
        song.Config = config;
        song.Cts = CancellationTokenSource.CreateLinkedTokenSource(context.Runtime.Token, groupCts.Token);
        context.RegisterJob(song, parentJob);

        JobOutcome outcome = JobOutcome.NoChange();
        try
        {
            outcome = await DownloadSong(
                song,
                parentJob,
                config,
                organizer,
                song.Cts,
                () => CancellationSourceForEmbeddedSong(song, parentJob, groupCts));

            if (cancelGroupOnFail && ShouldCancelGroupOnEmbeddedOutcome(outcome))
            {
                JobOutcomeCommitter.Commit(song, outcome);
                await groupCts.CancelAsync();
                throw new OperationCanceledException();
            }

            var finalOutcome = await CommitAndFinalizeSong(
                song,
                parentJob,
                outcome,
                context.Ctx(parentJob),
                organizer,
                finalizePlacement: true,
                updateIndexes: false);

            if (cancelGroupOnFail && ShouldCancelGroupOnEmbeddedOutcome(finalOutcome))
            {
                await groupCts.CancelAsync();
                throw new OperationCanceledException();
            }

            return finalOutcome;
        }
        catch (OperationCanceledException) when (!groupCts.IsCancellationRequested
            && song.Cts.IsCancellationRequested
            && song.TerminalOutcome == JobTerminalOutcome.Cancelled)
        {
            // User cancelled only this embedded song; keep the album/group parent running.
            return JobOutcome.Cancelled(JobOrchestrator.CancellationSourceForDerivedCancellation(song));
        }
        catch (OperationCanceledException) when (!groupCts.IsCancellationRequested && cancelGroupOnFail)
        {
            await groupCts.CancelAsync();
            throw;
        }
        finally
        {
            context.Events.RaiseJobExecutionCompleted(song);
        }
    }

    private async Task<JobOutcome> PlaceSongAndCompleteTransfer(
        SongJob song,
        Job parentJob,
        JobOutcome outcome,
        JobContext jobCtx,
        FileManager organizer,
        bool finalizePlacement)
    {
        var finalization = await context.OutputFinalizer.FinalizeSongPlacementAsync(
            song,
            parentJob,
            outcome,
            organizer,
            finalizePlacement,
            allowOverwrite: !song.Config.Skip.SkipExisting);
        if (finalization.OrganizationException != null)
        {
            var error = finalization.OrganizationException;
            var reason = error.InnerException is { } cause && DownloadDestinationException.IsFileError(cause)
                ? TransferFailureReason.LocalStorageError : TransferFailureReason.Finalization;
            FailReceivedTransfer(song, error, reason);
            return finalization.Outcome;
        }

        var postProcessOutcome = DownloadExecutorCoordinator.OutcomeWithCurrentMetadata(song, finalization.Outcome);
        // Organization can replace the transfer's staging path. Publish the
        // same updated path that the job commits. If an album moves the file
        // later, it republishes the transfer's path.
        await CompleteReceivedTransferAsync(song, postProcessOutcome.DownloadPath);

        postProcessOutcome = await RunOnCompleteIfApplicable(parentJob, song, jobCtx, postProcessOutcome);
        DownloadExecutorCoordinator.ApplyPreCommitOutcomeMetadata(song, postProcessOutcome);

        return postProcessOutcome;
    }

    private async Task<JobOutcome> DownloadSong(
        SongJob song,
        Job job,
        DownloadSettings config,
        FileManager organizer,
        CancellationTokenSource cts,
        Func<JobCancellationSource> cancellationSource)
    {
        if (song.LifecycleState != JobLifecycleState.Pending) return JobOutcome.NoChange();

        try
        {
            await context.ClientManager.WaitUntilReadyAsync(cts.Token);
            cts.Token.ThrowIfCancellationRequested();
            return await SearchAndDownloadSong(song, job, config, organizer, cts);
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            DownloadLogMessages.JobDecision(logger, song.Id, "cancelled");
            return JobOutcome.Cancelled(cancellationSource());
        }
        catch (Exception ex)
        {
            DownloadLogMessages.ComponentFailed(
                logger,
                ex,
                "song-download",
                song.Id);
            return DownloadOutcomes.ExceptionFailure(JobFailureReason.Other, ex);
        }
    }

    /// <summary>
    /// Searches for candidates for <paramref name="song"/> then downloads the best one.
    /// Returns an explicit outcome for expected domain failures; unexpected infrastructure
    /// exceptions still bubble after the exact-file runner exhausts its transfer
    /// retry budget.
    /// </summary>
    private async Task<JobOutcome> SearchAndDownloadSong(
        SongJob song,
        Job job,
        DownloadSettings config,
        FileManager organizer,
        CancellationTokenSource cts)
    {
        bool searched = false;
        HashSet<string>? blockedFiles = null, blockedDirectories = null;
        Exception? lastDownloadException = null;
        // The user gave up on a source.
        bool manuallySkipped = false;
        PeerFileIdentity? skippedFastTarget = null;

        void RememberBlockedDestination(DownloadPreparationException ex)
        {
            if (ex.IsDirectory)
                (blockedDirectories ??= new(DownloadFileOperations.PathComparer)).Add(ex.BlockedPath);
            else
                (blockedFiles ??= new(DownloadFileOperations.PathComparer)).Add(ex.BlockedPath);
            lastDownloadException = ex;
        }

        bool DestinationIsBlocked(string destination)
        {
            if (blockedFiles == null && blockedDirectories == null) return false;
            string path = Path.GetFullPath(destination);
            if (blockedFiles?.Contains(ExactPeerFileTransferRunner.IncompletePath(path, config.Transfer.NoIncompleteExt)) == true) return true;
            if (blockedDirectories != null)
                for (var directory = Path.GetDirectoryName(path); directory != null; directory = Path.GetDirectoryName(directory))
                    if (blockedDirectories.Contains(directory)) return true;
            return false;
        }

        if (song.ExactTarget is { } exactTarget && song.Candidates == null)
            return await DownloadExactSongTarget(song, job, config, organizer, cts, exactTarget);

        // Skip search if candidates are pre-set (ResolvedTarget / direct download).
        if (song.Candidates == null)
        {

            if (!config.Search.FastSearch)
            {
                searched = true;
                await context.Runtime.Searcher.SearchSong(song, config.Search, cts.Token);
            }
            else
            {
                // Fast-search: start the search as a background task and race it against a
                // provisional download of the first qualifying candidate.
                // The search concurrency slot is held by SearchSong internally; cancelling
                // searchCts causes SearchSong to return and release it naturally.
                using var searchCts = CancellationTokenSource.CreateLinkedTokenSource(cts.Token);

                int fastCandidateClaimed = 0;
                var fastDownloadStarted = new TaskCompletionSource<(
                    FileCandidate Candidate,
                    Task<ExactFileTransferOutcome?> Download)>(
                        TaskCreationOptions.RunContinuationsAsynchronously);

                searched = true;
                var searchTask = context.Runtime.Searcher.SearchSong(song, config.Search, searchCts.Token,
                    onFastSearchCandidate: fc =>
                    {
                        if (Interlocked.CompareExchange(ref fastCandidateClaimed, 1, 0) != 0)
                            return;

                        DownloadLogMessages.JobDecision(
                            logger,
                            song.Id,
                            "fast search provisional download started");
                        async Task<ExactFileTransferOutcome?> DownloadCandidateAsync()
                        {
                            try
                            {
                                var target = OutputFinalizer.GetInitialDownloadTarget(config, song, organizer, fc.Target);

                                // Use the main job CTS for the download so cancelling the search doesn't kill the download.
                                return await DownloadExactFileAsync(fc.Target, target.Path, target.PublishToDuplicateCache, song, job, config, cts.Token);
                            }
                            catch (DownloadPreparationException ex)
                            {
                                RememberBlockedDestination(ex);
                                return null;
                            }
                            catch { return null; }
                        }
                        Task<ExactFileTransferOutcome?> download = DownloadCandidateAsync();
                        fastDownloadStarted.TrySetResult((fc, download));
                    });

                Task first = await Task.WhenAny(searchTask, fastDownloadStarted.Task);
                (FileCandidate Candidate, Task<ExactFileTransferOutcome?> Download)? provisional = null;
                if (first == fastDownloadStarted.Task)
                {
                    provisional = await fastDownloadStarted.Task;
                }
                else
                {
                    await searchTask;
                    if (fastDownloadStarted.Task.IsCompletedSuccessfully)
                        provisional = fastDownloadStarted.Task.Result;
                }

                if (provisional is { } started)
                {
                    var fastDownload = await started.Download;
                    if (fastDownload?.Status == ExactFileTransferStatus.Completed
                        && fastDownload.Result != null)
                    {
                        // Fast download won - cancel the search.
                        await searchCts.CancelAsync();
                        try { await searchTask; } catch (OperationCanceledException) { }

                        var result = fastDownload.Result;
                        if (result.TransferId is Guid transferId)
                        {
                            context.TransfersAwaitingPlacement[song.Id] = new ReceivedTransfer(
                                transferId,
                                result.AttemptCount,
                                result.Target,
                                result.Target.Filename,
                                result.OutputPath);
                        }
                        DownloadLogMessages.JobDecision(
                            logger,
                            song.Id,
                            "fast search provisional download succeeded");
                        return JobOutcome.Done(result.OutputPath, started.Candidate, reused: result.Reused);
                    }

                    if (fastDownload?.Status == ExactFileTransferStatus.ManuallySkipped)
                    {
                        manuallySkipped = true;
                        skippedFastTarget = started.Candidate.Target.Identity;
                        DownloadLogMessages.JobDecision(
                            logger,
                            song.Id,
                            "fast search provisional download skipped");
                    }
                    else if (fastDownload?.Status == ExactFileTransferStatus.AlreadyExists)
                    {
                        await searchCts.CancelAsync();
                        try { await searchTask; } catch (OperationCanceledException) { }
                        return JobOutcome.AlreadyExists(fastDownload.Result?.OutputPath);
                    }
                    else
                    {
                        DownloadLogMessages.JobDecision(
                            logger,
                            song.Id,
                            "fast search provisional download failed");
                    }

                    await searchTask;
                }
                else
                {
                    await searchTask;
                }
            }
        }

        // An explicit manual choice cannot fall back to another source. Keep
        // discovery options intact for a still-open group selection.
        IReadOnlyList<FileCandidate>? candidates = song.DownloadBehavior == DownloadBehavior.Manual
            && song.ResolvedTarget is { } selected ? [selected] : song.Candidates;

        if (candidates == null || candidates.Count == 0)
        {
            var fallbackOutcome = await fallbackRunner.TryRunAsync(song, config, organizer, cts.Token);
            if (fallbackOutcome != null)
                return fallbackOutcome;

            DownloadLogMessages.JobDecision(logger, song.Id, "no suitable candidates", 0);
            return searched
                ? DownloadOutcomes.NoMatchingDiscovery(song, "song candidates")
                : DownloadOutcomes.NoMatchingCandidates();
        }

        // Preserve fixed targets, including tracks inside an already selected album.
        bool fixedTarget = song.ResolvedTarget != null || song.ExactTarget != null;
        // Lazy: a peer's failures here reorder or drop its later files.
        var attempts = fixedTarget
            ? candidates
            : context.PeerFailures.ForAutomaticSelection(song.WorkflowId, candidates,
                candidate => candidate.Username, config.Search);

        // Try candidates in order until one succeeds.
        int failedSources = 0, seenSources = 0;
        string? lastPeer = null;
        bool sourcesLeft = false;
        using var remaining = attempts.GetEnumerator();
        while (remaining.MoveNext())
        {
            var candidate = remaining.Current;
            seenSources++;
            if (candidate.Target.Identity == skippedFastTarget) continue;
            ExactFileTransferOutcome download;
            try
            {
                var target = OutputFinalizer.GetInitialDownloadTarget(config, song, organizer, candidate.Target);
                if (DestinationIsBlocked(target.Path)) continue;
                song.ActiveCandidate = candidate;
                // A track has one source; the album it belongs to may have another folder.
                song.UpdateActivity(JobActivityPhase.Downloading,
                    canTryNext: job is AlbumJob ? job.CanTryNext : candidates.Count > seenSources);
                // Transfer start is reported by the exact peer-file runner.
                download = await DownloadExactFileAsync(candidate.Target, target.Path, target.PublishToDuplicateCache, song, job, config, cts.Token);
            }
            catch (DownloadPreparationException ex)
            {
                RememberBlockedDestination(ex);
                lastPeer = null;
                continue;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                if (!context.ClientManager.IsConnectedAndLoggedIn)
                    throw;

                lastDownloadException = ex;
                lastPeer = candidate.Username;
                failedSources++;
                DownloadLogMessages.JobDecision(
                    logger,
                    song.Id,
                    "candidate download failed",
                    failedSources);
                if (failedSources >= config.Transfer.MaxDownloadRetries)
                {
                    sourcesLeft = remaining.MoveNext();
                    break;
                }

                continue;
            }
            finally
            {
                song.ActiveCandidate = null;
            }

            if (download.Status == ExactFileTransferStatus.ManuallySkipped)
            {
                DownloadLogMessages.JobDecision(
                    logger,
                    song.Id,
                    "candidate manually skipped",
                    failedSources + 1);
                manuallySkipped = true;
                continue;
            }

            if (download.Status == ExactFileTransferStatus.AlreadyExists)
                return JobOutcome.AlreadyExists(download.Result?.OutputPath);

            var result = download.Result
                ?? throw new InvalidOperationException($"Completed download outcome missing result for '{candidate.Username}\\{candidate.Filename}'.");
            if (result.TransferId is Guid transferId)
            {
                context.TransfersAwaitingPlacement[song.Id] = new ReceivedTransfer(
                    transferId,
                    result.AttemptCount,
                    candidate.Target,
                    result.Target.Filename,
                    result.OutputPath);
            }
            DownloadLogMessages.JobDecision(
                logger,
                song.Id,
                "candidate download succeeded",
                failedSources + 1);
            return JobOutcome.Done(result.OutputPath, candidate, reused: result.Reused);
        }

        if (lastDownloadException != null)
        {
            var summary = DownloadOutcomes.FailureMessage(lastDownloadException);
            if (failedSources > 1 && lastPeer != null)
                summary += $" Tried {failedSources} file sources. The last was from '{lastPeer}'.";
            var reason = fixedTarget ? JobFailureReason.DownloadFailed
                : sourcesLeft ? JobFailureReason.OutOfDownloadRetries
                : JobFailureReason.AllDownloadsFailed;
            return JobOutcome.Failed(reason, summary, ExceptionText.Detail(lastDownloadException));
        }

        return manuallySkipped ? JobOutcome.Skipped(JobSkipReason.Manual) : DownloadOutcomes.NoMatchingCandidates();
    }

    // The one way this executor downloads an exact file. Completion is deferred:
    // the song is finished only after its output has been organized.
    private Task<ExactFileTransferOutcome> DownloadExactFileAsync(
        PeerFileTarget target, string path, bool publishToDuplicateCache, SongJob song, Job parentJob,
        DownloadSettings config, CancellationToken cancellationToken)
        => context.Runtime.ExactFileTransfers.DownloadFile(
            target,
            path,
            song,
            config.Transfer,
            config.Output.ParentDir,
            config.Search.MaxStaleTime,
            ct: cancellationToken,
            publishToDuplicateCache: publishToDuplicateCache,
            parentJob: DownloadParentFor(song, parentJob),
            completeAfterPlacement: true,
            allowOverwrite: !config.Skip.SkipExisting,
            allowReuse: config.Skip.SkipExisting);

    private async Task<JobOutcome> DownloadExactSongTarget(
        SongJob song,
        Job parentJob,
        DownloadSettings config,
        FileManager organizer,
        CancellationTokenSource cts,
        PeerFileTarget target)
    {
        var destination = OutputFinalizer.GetInitialDownloadTarget(config, song, organizer, target);
        song.UpdateActivity(JobActivityPhase.Downloading);

        var download = await DownloadExactFileAsync(target, destination.Path, destination.PublishToDuplicateCache, song, parentJob, config, cts.Token);

        if (download.Status == ExactFileTransferStatus.ManuallySkipped)
            return JobOutcome.Skipped(JobSkipReason.Manual);
        if (download.Status == ExactFileTransferStatus.AlreadyExists)
            return JobOutcome.AlreadyExists(download.Result?.OutputPath);

        var result = download.Result
            ?? throw new InvalidOperationException(
                $"Completed exact download outcome missing result for "
                + $"'{target.Username}\\{PeerIdentityValidator.ToDisplayText(target.Filename)}'.");
        if (result.TransferId is Guid transferId)
        {
            context.TransfersAwaitingPlacement[song.Id] = new ReceivedTransfer(
                transferId,
                result.AttemptCount,
                target,
                target.Filename,
                result.OutputPath);
        }

        return JobOutcome.Done(result.OutputPath, downloadSource: SongDownloadSource.Soulseek, reused: result.Reused);
    }

    internal ValueTask<bool> CompleteReceivedTransfersAsync(IEnumerable<FileDownloadJob> files)
        => context.Runtime.Files.WithCacheAsync(_ =>
        {
            foreach (var song in files.OfType<SongJob>()) CompleteReceivedTransfer(song, song.DownloadPath);
            return true;
        });

    private ValueTask<bool> CompleteReceivedTransferAsync(SongJob song, string? finalPath)
        => context.Runtime.Files.WithCacheAsync(_ => { CompleteReceivedTransfer(song, finalPath); return true; });

    private void CompleteReceivedTransfer(SongJob song, string? finalPath)
    {
        if (!context.TransfersAwaitingPlacement.TryRemove(song.Id, out var pending))
            return;

        var resolvedPath = string.IsNullOrWhiteSpace(finalPath) ? pending.InitialOutputPath : finalPath;
        long size = pending.Target?.Size ?? song.BytesTransferred;
        if (pending.Target is null)
        {
            // A fallback download has no announced size: the produced file is the measure.
            size = System.IO.File.Exists(resolvedPath) ? new FileInfo(resolvedPath).Length : 0;
            song.FileSize = size;
            song.BytesTransferred = size;
        }
        context.Events.RaiseTransferCompleted(pending.Subject(song), resolvedPath, size, pending.AttemptCount);
    }

    private void FailReceivedTransfer(SongJob song, Exception exception, TransferFailureReason reason)
    {
        if (!context.TransfersAwaitingPlacement.TryRemove(song.Id, out var pending))
            return;

        bool peer = pending.Target is not null;
        context.Events.RaiseTransferFailed(pending.Subject(song), pending.InitialOutputPath,
            peer ? song.BytesTransferred : 0, pending.Target?.Size ?? 0, pending.AttemptCount, reason, exception);
    }

    private static bool ShouldCancelGroupOnEmbeddedOutcome(JobOutcome outcome)
        // Existing output is a successful result, not a reason to cancel the
        // album's remaining independent files.
        => outcome.TerminalOutcome is JobTerminalOutcome.Failed or JobTerminalOutcome.PartialSuccess
            || outcome.TerminalOutcome == JobTerminalOutcome.Skipped
                && outcome.SkipReason != JobSkipReason.AlreadyExists;

    private JobCancellationSource CancellationSourceForEmbeddedSong(
        SongJob song,
        Job parentJob,
        CancellationTokenSource groupCts)
    {
        if (song.CancellationSource != JobCancellationSource.None)
            return song.CancellationSource;
        if (context.Runtime.IsCancellationRequested)
            return JobCancellationSource.InternalEngine;
        if (parentJob.Cts?.IsCancellationRequested == true || groupCts.IsCancellationRequested)
            return JobCancellationSource.ParentJob;

        return JobCancellationSource.InternalEngine;
    }

    private static Job? DownloadParentFor(SongJob song, Job job)
        => ReferenceEquals(song, job) ? null : job;
}
