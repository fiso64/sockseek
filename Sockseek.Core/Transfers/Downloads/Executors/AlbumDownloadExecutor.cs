using Sockseek.Api;
using Sockseek.Core.Transfers.Downloads;
using Sockseek.Core.Jobs;
using Sockseek.Core.Models;
using Sockseek.Core.Services;
using Sockseek.Core.Settings;


namespace Sockseek.Core;

internal sealed class AlbumDownloadExecutor
{
    private readonly DownloadExecutionContext context;
    private readonly JobOrchestrator jobs;
    private readonly SongDownloadExecutor songDownloads;
    private readonly DownloadExecutorCoordinator downloads;

    public AlbumDownloadExecutor(DownloadExecutionContext context, JobOrchestrator jobs, SongDownloadExecutor songDownloads,
        DownloadExecutorCoordinator downloads)
    {
        this.downloads = downloads;
        this.context = context;
        this.jobs = jobs;
        this.songDownloads = songDownloads;
    }

    private static bool SameAlbumFolder(AlbumFolder left, AlbumFolder right)
        => string.Equals(left.Username, right.Username, StringComparison.Ordinal)
            && string.Equals(left.FolderPath, right.FolderPath, StringComparison.Ordinal);

    public async Task<JobOutcome> ProcessAlbumDownload(AlbumJob job, JobContext ctx)
    {
        try
        {
            return await DownloadAndFinalizeAlbum(job, ctx);
        }
        finally
        {
            // A track that was received but never placed, such as one cancelled
            // before placement, still completes its transfer at its current path.
            await songDownloads.CompleteReceivedTransfersAsync(job.FolderJobs);
        }
    }

    private async Task<JobOutcome> DownloadAndFinalizeAlbum(AlbumJob job, JobContext ctx)
    {
        var config = job.Config;
        var organizer = new FileManager(
            job,
            config.Output,
            config.Extraction,
            context.LoggerFactory.CreateLogger<FileManager>(),
            ctx.OutputScope);
        if (job.Retry != null) return await ContinueAlbum(job, ctx, organizer);
        var audioResult = await TryDownloadAlbumAudio(job, ctx, organizer);
        var completion = PrepareAlbumAudioOutcome(job, audioResult, ctx);
        var chosenFiles = completion.ChosenFiles;

        if (completion.Outcome.LifecycleState == JobLifecycleState.AwaitingSelection)
        {
            JobOutcomeCommitter.Commit(job, completion.Outcome);
            context.UpdateOutputs(job, ctx);
            return completion.Outcome;
        }

        MarkCancelledAlbumFiles(job, audioResult, completion.Outcome);
        var outcome = completion.Outcome;
        if (!string.IsNullOrEmpty(job.DownloadPath))
            job.UpdateActivity(JobActivityPhase.Organizing);
        var finalization = await context.OutputFinalizer.FinalizeAlbumPlacementAsync(
            job,
            organizer,
            chosenFiles,
            outcome,
            allowOverwrite: !config.Skip.SkipExisting);
        outcome = finalization.Outcome;
        if (finalization.OrganizationException != null && job.ResolvedTarget != null)
        {
            await HandleIncompleteAlbumIfNeededAsync(job, job.ResolvedTarget, outcome, config);
        }

        var postProcessOutcome = DownloadExecutorCoordinator.OutcomeWithCurrentMetadata(job, outcome);
        postProcessOutcome = await songDownloads.RunOnCompleteIfApplicable(job, null, ctx, postProcessOutcome);

        var finalOutcome = DownloadExecutorCoordinator.OutcomeWithCurrentMetadata(job, postProcessOutcome);
        JobOutcomeCommitter.Commit(job, finalOutcome);
        context.UpdateOutputs(job, ctx);
        return finalOutcome;
    }

    private async Task<JobOutcome> ContinueAlbum(AlbumJob job, JobContext ctx, FileManager organizer)
    {
        var folder = job.ResolvedTarget!;
        organizer.SetremoteBaseDir(folder.FolderPath);
        job.BeginAlbumTransferAttempt(folder);
        await RunFolderJobs(job.FolderJobs, async child =>
        {
            if (job.Retry!.RestoreOrDefer(child, AlbumJob.TargetOf(child)))
            {
                child.Config = job.Config;
                context.RegisterJob(child, job);
                organizer.MarkOrganized(child);
                context.Events.RaiseJobExecutionCompleted(child);
                return;
            }
            await DownloadFolderJob(job, child, job.Config, organizer, job.Cts!, failFast: false);
        });

        // The tracks decide the album's outcome, as on its first attempt; another file's failure is its own.
        var tracks = job.FolderJobs.OfType<SongJob>().ToList<FileDownloadJob>();
        bool tracksSucceeded = tracks.All(child => child.IsSuccessfulTerminal);
        if (tracksSucceeded)
            await context.OutputFinalizer.RestoreCompletedAlbumFiles(job);
        var completed = job.FolderJobs.Where(child => child.IsSuccessfulTerminal && child.DownloadPath != null).ToList();
        if (completed.Count > 0)
            job.DownloadPath = Utils.GreatestCommonDirectory(completed.Select(child => child.DownloadPath!));
        var outcome = DirectoryTransferRunner.GroupOutcome(jobs, job, tracks.Count > 0 ? tracks : job.FolderJobs);
        var placed = await context.OutputFinalizer.FinalizeAlbumPlacementAsync(job, organizer, completed,
            outcome, allowOverwrite: !job.Config.Skip.SkipExisting);
        outcome = DownloadExecutorCoordinator.OutcomeWithCurrentMetadata(job, placed.Outcome);
        if (!job.Retry!.FolderAlreadyCompleted && (job.Retry.RequestedFiles == null || tracksSucceeded))
            outcome = await songDownloads.RunOnCompleteIfApplicable(job, null, ctx, outcome);
        JobOutcomeCommitter.Commit(job, outcome);
        context.UpdateOutputs(job, ctx);
        return outcome;
    }

    AlbumDownloadCompletion PrepareAlbumAudioOutcome(AlbumJob job, AlbumAudioDownloadResult audioResult, JobContext ctx)
    {
        var chosenFiles = audioResult.ChosenFiles;
        JobOutcome outcome;

        if (audioResult.Succeeded && chosenFiles != null)
        {
            // Existing audio still anchors ancillary-file placement in the album folder.
            var completedAudio = chosenFiles.OfType<SongJob>()
                .Where(song => song.IsSuccessfulTerminal && !string.IsNullOrEmpty(song.DownloadPath));
            var cancelledTracks = chosenFiles.Where(IsCancelledTrack).ToArray<Job>();

            if (completedAudio.Any())
            {
                var downloadPath = Utils.GreatestCommonDirectory(completedAudio.Select(af => af.DownloadPath!));
                outcome = cancelledTracks.Length == 0 ? JobOutcome.Done(downloadPath) : JobOutcome.PartialSuccess(
                    cancellationSource: jobs.CancellationSourceFor(job, cancelledTracks),
                    downloadPath: downloadPath);
                job.DownloadPath = downloadPath;
                ctx.IndexEditor?.NotifyJobDownloadPath(job.Id, downloadPath);
                // Note: album jobs have no parent extractor reference here; RemoveTrackFromSource
                // for albums is handled at the JobList fan-out level if needed.
            }
            else
            {
                outcome = JobOutcome.Done();
            }
        }
        else if ((job.Cts?.IsCancellationRequested == true || context.Runtime.IsCancellationRequested)
            && audioResult.Outcome?.TerminalOutcome != JobTerminalOutcome.Cancelled)
        {
            // Candidates not got round to, or whose check was cut short, were not rejected.
            outcome = JobOutcome.Cancelled(jobs.CancellationSourceFor(job));
        }
        else if (audioResult.Outcome != null)
        {
            outcome = audioResult.Outcome;
            DownloadExecutorCoordinator.ApplyPreCommitOutcomeMetadata(job, outcome);
        }
        else
        {
            outcome = DownloadOutcomes.NoMatchingCandidates();
        }

        return new(outcome, chosenFiles);
    }

    void MarkCancelledAlbumFiles(AlbumJob job, AlbumAudioDownloadResult audioResult, JobOutcome outcome)
    {
        if (outcome.TerminalOutcome == JobTerminalOutcome.Cancelled)
        {
            var cancelledFolder = job.ResolvedTarget
                ?? audioResult.LastChosenFolder;

            if (cancelledFolder != null)
                MarkUnfinishedAlbumFilesCancelled(job, cancelledFolder);
        }
    }

    sealed record AlbumDownloadCompletion(JobOutcome Outcome, List<FileDownloadJob>? ChosenFiles);

    sealed record AlbumAudioDownloadResult(
        bool Succeeded,
        JobOutcome? Outcome,
        List<FileDownloadJob>? ChosenFiles,
        AlbumFolder? LastChosenFolder);

    sealed class AlbumAudioDownloadState
    {
        public AlbumAudioDownloadState(int trackCountRetries)
        {
            TrackCountRetries = trackCountRetries;
        }

        public HashSet<PeerDirectoryIdentity> RetrievedFolders { get; } = new();
        public string? FilterText { get; set; }
        public int Index { get; set; }
        public int Tried { get; set; }
        public int TrackCountRetries { get; set; }
        public JobOutcome? LastDownloadFailure { get; set; }
        public AlbumFolder? LastChosenFolder { get; set; }
    }

    sealed record AlbumCandidateSelection(AlbumFolder Folder, bool WasPreselected, bool RetrieveCurrent);
    sealed record AlbumCandidateStepResult(bool Continue, AlbumAudioDownloadResult? Result);
    sealed record AlbumCandidateAttemptResult(bool Succeeded, AlbumAudioDownloadResult? Result);

    async Task<AlbumAudioDownloadResult> TryDownloadAlbumAudio(AlbumJob job, JobContext ctx, FileManager organizer)
    {
        var config = job.Config;
        var state = new AlbumAudioDownloadState(config.Transfer.AlbumTrackCountMaxRetries);
        var activeQuality = AlbumQualityPolicy.ActiveConditions(config.Search.NecessaryCond);
        bool verifyStrictAlbumQuality = job.ValidationRequirement != AlbumValidationRequirement.UserAccepted
            && config.Search.StrictAlbumQuality && activeQuality.IsActive;

        while (job.Results.Count > 0)
        {
            var selection = SelectAlbumCandidate(job, state);
            if (selection == null)
                break;

            var trackCountCheck = await VerifyAlbumTrackCountCandidateAsync(job, ctx, organizer, state, selection);
            if (trackCountCheck.Result != null)
                return trackCountCheck.Result;
            if (trackCountCheck.Continue)
                continue;

            var qualityCheck = await VerifyStrictAlbumQualityCandidateAsync(job, ctx, organizer, state, selection, activeQuality, verifyStrictAlbumQuality);
            if (qualityCheck.Result != null)
                return qualityCheck.Result;
            if (qualityCheck.Continue)
                continue;

            var attempt = await TryDownloadAlbumCandidateAsync(job, ctx, organizer, state, selection);
            if (attempt.Result != null)
                return attempt.Result;
            if (attempt.Succeeded)
                return new(true, null, job.EnsureFolderJobs(selection.Folder), state.LastChosenFolder);

            organizer.SetremoteBaseDir(null);
            if (job.Results.Count == 1)
                return new(false, OutOfSources(state.LastDownloadFailure, JobFailureReason.AllDownloadsFailed), null, state.LastChosenFolder);
            if (state.Tried >= config.Transfer.MaxDownloadRetries)
                return new(false, OutOfSources(state.LastDownloadFailure, JobFailureReason.OutOfDownloadRetries), null, state.LastChosenFolder);

            job.ResolvedTarget = null;
            // Completed files from the discarded candidate still own transfer
            // histories, even though the next candidate replaces these children.
            await songDownloads.CompleteReceivedTransfersAsync(job.FolderJobs);
            job.ClearFolderJobs();
            job.Results.RemoveAt(state.Index);

            // Reset state so the next iteration transitions to Downloading naturally
            job.ResetToPending();
        }

        return new(false, OutOfSources(state.LastDownloadFailure, JobFailureReason.AllDownloadsFailed), null, state.LastChosenFolder);
    }

    // A track failed with its one source; the album has run out of candidate folders.
    static JobOutcome? OutOfSources(JobOutcome? lastFailure, JobFailureReason reason)
        => lastFailure is { FailureReason: JobFailureReason.DownloadFailed } failure
            ? JobOutcome.Failed(reason, failure.FailureMessage, failure.FailureDetail)
            : lastFailure;

    AlbumCandidateSelection? SelectAlbumCandidate(AlbumJob job, AlbumAudioDownloadState state)
    {
        bool wasPreselected = job.ResolvedTarget != null;
        bool retrieveCurrent = !wasPreselected
            || job.DirectoryResolutionPolicy == AlbumDirectoryResolutionPolicy.CompleteIfNeeded;
        state.Index = 0;

        if (wasPreselected)
        {
            var chosenFolder = job.ResolvedTarget!;
            state.Index = job.Results.Contains(chosenFolder) ? job.Results.IndexOf(chosenFolder) : 0;
            return new(chosenFolder, wasPreselected, retrieveCurrent);
        }

        var candidates = Enumerable.Range(0, job.Results.Count)
            .Where(index => string.IsNullOrWhiteSpace(state.FilterText)
                || job.Results[index].Files.Any(file => file.Filename.ContainsIgnoreCase(state.FilterText)));
        state.Index = context.PeerFailures.ForAutomaticSelection(job.WorkflowId, candidates,
            index => job.Results[index].Username, job.Config.Search).FirstOrDefault(-1);
        return state.Index < 0 ? null : new(job.Results[state.Index], wasPreselected, retrieveCurrent);
    }

    async Task<AlbumCandidateStepResult> VerifyAlbumTrackCountCandidateAsync(
        AlbumJob job,
        JobContext ctx,
        FileManager organizer,
        AlbumAudioDownloadState state,
        AlbumCandidateSelection selection)
    {
        var config = job.Config;
        var chosenFolder = selection.Folder;
        var folderCond = config.Search.NecessaryFolderCond;
        bool verifyTrackCount = !selection.WasPreselected
            || job.ValidationRequirement == AlbumValidationRequirement.Standard;
        if (!verifyTrackCount
            || config.Transfer.AlbumTrackCountMaxRetries <= 0
            || !ConditionSatisfactionPolicy.HasAlbumTrackCountConditions(folderCond))
        {
            return new(false, null);
        }

        int KnownAudioCount() => chosenFolder.Files.Count(af => !af.IsNotAudio);
        int knownCount = KnownAudioCount();
        // With folder browsing off, the files the search found are all that is
        // downloaded, so their count is the one to check.
        bool mustBrowseBeforeDownload = !config.Search.NoBrowseFolder
            && ConditionSatisfactionPolicy.ShouldRetrieveFullAlbumForTrackCount(
                folderCond,
                knownCount,
                chosenFolder.IsFullyRetrieved);

        if (mustBrowseBeforeDownload && !state.RetrievedFolders.Contains(chosenFolder.DirectoryIdentity))
        {
            var retrieval = await jobs.ProcessFolderRetrieval(chosenFolder, job,
                "Verifying album track count.\n    Retrieving full folder contents...");
            if (retrieval.RetrievalCompleted)
                state.RetrievedFolders.Add(chosenFolder.DirectoryIdentity);
            else
            {
                Info(job, $"album track count verification was {(retrieval.RetrievalCancelled ? "cancelled" : "not possible: the folder could not be retrieved")}; skipping folder");
                if (selection.WasPreselected)
                    return new(false, ReturnSelectedFolderToManualPicker(job, ctx, organizer, state, chosenFolder, JobOutcome.Failed(JobFailureReason.NoMatchingResults)));

                job.Results.RemoveAt(state.Index);
                if (--state.TrackCountRetries <= 0)
                {
                    Info(job, $"failed album track count condition {config.Transfer.AlbumTrackCountMaxRetries} times; skipping album");
                    return new(false, new(false, DownloadOutcomes.NoMatchingCandidates(), null, state.LastChosenFolder));
                }

                return new(true, null);
            }

            knownCount = KnownAudioCount();
        }

        var trackCountCheck = ConditionSatisfactionPolicy.CheckAlbumTrackCount(folderCond, knownCount);
        if (trackCountCheck.FailedAboveMaximum && trackCountCheck.Maximum is { } maximum)
            Info(job, $"file count ({trackCountCheck.AudioFileCount}) above maximum ({maximum}); skipping folder");
        if (trackCountCheck.FailedBelowMinimum && trackCountCheck.Minimum is { } minimum)
            Info(job, $"file count ({trackCountCheck.AudioFileCount}) below minimum ({minimum}); skipping folder");

        if (trackCountCheck.Satisfied)
            return new(false, null);
        job.Discovery?.Rejections.Add(trackCountCheck.Rejection);

        if (selection.WasPreselected)
        {
            Info(job, "preselected folder failed album track count condition; skipping album");
            return new(false, ReturnSelectedFolderToManualPicker(job, ctx, organizer, state, chosenFolder, JobOutcome.Failed(JobFailureReason.NoMatchingResults)));
        }

        job.Results.RemoveAt(state.Index);
        if (--state.TrackCountRetries <= 0)
        {
            Info(job, $"failed album track count condition {config.Transfer.AlbumTrackCountMaxRetries} times; skipping album");
            return new(false, new(false, DownloadOutcomes.NoMatchingCandidates(), null, state.LastChosenFolder));
        }

        return new(true, null);
    }

    async Task<AlbumCandidateStepResult> VerifyStrictAlbumQualityCandidateAsync(
        AlbumJob job,
        JobContext ctx,
        FileManager organizer,
        AlbumAudioDownloadState state,
        AlbumCandidateSelection selection,
        ActiveAlbumTrackConditions activeQuality,
        bool verifyStrictAlbumQuality)
    {
        if (!verifyStrictAlbumQuality)
            return new(false, null);

        var chosenFolder = selection.Folder;
        if (!job.Config.Search.NoBrowseFolder
            && !chosenFolder.IsFullyRetrieved
            && selection.RetrieveCurrent
            && !state.RetrievedFolders.Contains(chosenFolder.DirectoryIdentity))
        {
            var retrieval = await jobs.ProcessFolderRetrieval(chosenFolder, job,
                "Verifying strict album quality.\n    Retrieving full folder contents...");
            if (retrieval.RetrievalCompleted)
                state.RetrievedFolders.Add(chosenFolder.DirectoryIdentity);
            else
            {
                Info(job, $"strict album quality verification was {(retrieval.RetrievalCancelled ? "cancelled" : "not possible: the folder could not be retrieved")}; skipping folder");
                if (selection.WasPreselected)
                    return new(false, ReturnSelectedFolderToManualPicker(job, ctx, organizer, state, chosenFolder, JobOutcome.Failed(JobFailureReason.NoMatchingResults)));

                job.Results.RemoveAt(state.Index);
                return new(true, null);
            }
        }

        var qualityCoverage = AlbumQualityPolicy.Evaluate(chosenFolder, job.Config.Search.NecessaryCond, activeQuality);
        if (ConditionSatisfactionPolicy.AlbumQualityIsAcceptable(qualityCoverage, strictAlbumQuality: true))
            return new(false, null);

        Info(job, $"strict album quality failed ({qualityCoverage.MatchingFileCount}/{qualityCoverage.AudioFileCount} matching audio files); skipping folder");
        job.Discovery?.Rejections.Add(ResultRejection.FolderQuality);
        if (selection.WasPreselected)
            return new(false, ReturnSelectedFolderToManualPicker(job, ctx, organizer, state, chosenFolder, JobOutcome.Failed(JobFailureReason.NoMatchingResults)));

        job.Results.RemoveAt(state.Index);
        return new(true, null);
    }

    async Task<AlbumCandidateAttemptResult> TryDownloadAlbumCandidateAsync(
        AlbumJob job,
        JobContext ctx,
        FileManager organizer,
        AlbumAudioDownloadState state,
        AlbumCandidateSelection selection)
    {
        var config = job.Config;
        var chosenFolder = selection.Folder;
        state.LastChosenFolder = chosenFolder;
        organizer.SetremoteBaseDir(chosenFolder.FolderPath);
        job.ResolvedTarget = chosenFolder;

        // Resolve optional full-folder contents before freezing this candidate's
        // immutable transfer attempt. A failed retrieval leaves the known search
        // selection intact and still exact.
        if (!config.Search.NoBrowseFolder
            && selection.RetrieveCurrent
            && !chosenFolder.IsFullyRetrieved
            && !state.RetrievedFolders.Contains(chosenFolder.DirectoryIdentity))
        {
            var retrieval = await jobs.ProcessFolderRetrieval(chosenFolder, job);
            if (retrieval.RetrievalCompleted)
                state.RetrievedFolders.Add(chosenFolder.DirectoryIdentity);
        }

        if (job.ExcludedFilenames is { Count: > 0 } excluded
            && chosenFolder.Files.RemoveAll(file => excluded.Contains(file.Filename)) > 0)
            chosenFolder.IsFullyRetrieved = false;
        job.BeginAlbumTransferAttempt(chosenFolder);
        state.Tried++;
        bool canTryNext = !selection.WasPreselected
            && state.Tried < config.Transfer.MaxDownloadRetries
            && job.Results.Count > 1;
        job.UpdateActivity(JobActivityPhase.Downloading, canTryNext: canTryNext);

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(job.Cts!.Token);

        try
        {
            await RunAlbumDownloads(job, config, organizer, chosenFolder, cts);
            if (TryGetInterruptedAlbumOutcome(job, chosenFolder) is { } interruptedOutcome)
            {
                await HandleIncompleteAlbumIfNeededAsync(job, chosenFolder, interruptedOutcome, config);
                return new(false, new(false, interruptedOutcome, null, state.LastChosenFolder));
            }

            job.ResolvedTarget = chosenFolder;
            return new(true, null);
        }
        catch (OperationCanceledException)
        {
            MarkUnfinishedAlbumFilesCancelled(job, chosenFolder);
            ReportStaleAlbumCandidateIfNeeded(job, chosenFolder, selection.WasPreselected, canTryNext);

            await context.OutputFinalizer.HandleIncompleteAlbumAsync(job, chosenFolder, config.ResolveIncompleteAlbumAction(job.IsHandPicked), config);

            if (job.Cts != null && job.Cts.IsCancellationRequested)
            {
                var outcome = JobOutcome.Cancelled(jobs.CancellationSourceFor(job, job.EnsureFolderJobs(chosenFolder).Cast<Job>().ToArray()));
                return new(false, new(false, outcome, null, state.LastChosenFolder));
            }

            state.LastDownloadFailure = AlbumTrackFailure(job.FolderJobs);
            if (selection.WasPreselected)
                return new(false, ReturnSelectedFolderToManualPicker(job, ctx, organizer, state, chosenFolder, state.LastDownloadFailure));

            return new(false, null);
        }
    }

    async Task RunAlbumDownloads(
        AlbumJob job,
        DownloadSettings config,
        FileManager organizer,
        AlbumFolder folder,
        CancellationTokenSource cts)
    {
        // A failed track ends the folder early so the next candidate can be
        // tried, or an interactive job can return to its picker. A hand-picked
        // folder has no alternative: its other files still download, and the
        // folder retry covers the rest.
        bool failFast = !job.IsHandPicked;
        await RunFolderJobs(
            job.EnsureFolderJobs(folder),
            child => DownloadFolderJob(job, child, config, organizer, cts, failFast));
    }

    /// <summary>
    /// Asks the peer for every file of the folder, a few requests at a time.
    /// Files the peer has queued do not hold the others back.
    /// </summary>
    private Task RunFolderJobs(IEnumerable<FileDownloadJob> children, Func<FileDownloadJob, Task> download)
        => context.Runtime.Slots.ForEachFileAsync(children, child => child, download);

    // A track places itself. Other files of the folder are placed beside the
    // album's tracks once they are all in, and never end the folder early.
    private Task DownloadFolderJob(AlbumJob job, FileDownloadJob child, DownloadSettings config,
        FileManager organizer, CancellationTokenSource groupCts, bool failFast) => child switch
    {
        SongJob song => songDownloads.DownloadEmbeddedSong(song, job, config, organizer, groupCts, cancelGroupOnFail: failFast),
        RemoteFileJob file => DownloadOtherFile(job, file, config, organizer, groupCts),
        _ => throw new ArgumentException("An album child is a song or a remote file.", nameof(child)),
    };

    private async Task DownloadOtherFile(AlbumJob job, RemoteFileJob file, DownloadSettings config,
        FileManager organizer, CancellationTokenSource groupCts)
    {
        if (file.LifecycleState != JobLifecycleState.Pending) return;
        file.WorkflowId = job.WorkflowId;
        file.Config = config;
        context.RegisterForExecution(file, groupCts.Token, job);
        try
        {
            var destination = OutputFinalizer.GetInitialDownloadTarget(config, file, organizer, file.Target);
            var outcome = await downloads.ProcessRemoteDownload(file, context.Ctx(job), job, file.Cts!.Token,
                destination.Path, destination.PublishToDuplicateCache);
            JobOutcomeCommitter.Commit(file, outcome);
        }
        catch (OperationCanceledException) when (file.Cts!.IsCancellationRequested)
        {
            JobOutcomeCommitter.Commit(file, JobOutcome.Cancelled(file.CancellationSource != JobCancellationSource.None
                ? file.CancellationSource : JobCancellationSource.ParentJob));
        }
        catch (Exception ex)
        {
            // A file the album could not even start is that file's failure alone.
            JobOutcomeCommitter.Commit(file, JobOutcome.Failed(JobFailureReason.DownloadFailed,
                ex.Message, Diagnostics.ExceptionText.Detail(ex)));
        }
        finally
        {
            context.Events.RaiseJobExecutionCompleted(file);
        }
    }

    AlbumAudioDownloadResult ReturnSelectedFolderToManualPicker(
        AlbumJob job,
        JobContext ctx,
        FileManager organizer,
        AlbumAudioDownloadState state,
        AlbumFolder? failedFolder,
        JobOutcome failure)
    {
        if (job.DownloadBehavior != DownloadBehavior.Manual || job.Cts?.IsCancellationRequested == true)
            return new(false, failure, null, failedFolder ?? state.LastChosenFolder);

        if (failedFolder != null)
            job.Results.RemoveAll(folder => SameAlbumFolder(folder, failedFolder));

        job.ResolvedTarget = null;
        job.DirectoryResolutionPolicy = AlbumDirectoryResolutionPolicy.CompleteIfNeeded;
        job.ValidationRequirement = AlbumValidationRequirement.Standard;
        organizer.SetremoteBaseDir(null);

        if (job.Results.Count == 0)
            return new(false, failure, null, failedFolder ?? state.LastChosenFolder);

        context.UpdateOutputs(job, ctx);
        return new(false, JobOutcome.AwaitingSelection(), null, failedFolder ?? state.LastChosenFolder);
    }

    void ReportStaleAlbumCandidateIfNeeded(AlbumJob job, AlbumFolder folder, bool wasPreselected, bool willTryNextFolder)
    {
        var staleTrack = job.EnsureFolderJobs(folder)
            .FirstOrDefault(child => StaleDownloadException.IsStaleFailureMessage(child.FailureMessage));
        if (staleTrack == null)
            return;

        var action = willTryNextFolder
            ? "trying next album candidate"
            : wasPreselected && job.DownloadBehavior == DownloadBehavior.Manual
                ? "returning to album selection"
                : "no more album candidates will be tried";
        var folderDisplay = $"{folder.Username}\\{folder.FolderPath}";
        context.Events.RaiseJobMessage(
            job,
            LogLevel.Warning,
            null,
            $"album candidate became stale; {action}: {folderDisplay}\n    Error: {staleTrack.FailureMessage}");
    }

    JobOutcome? TryGetInterruptedAlbumOutcome(AlbumJob job, AlbumFolder folder)
    {
        var tracks = job.EnsureFolderJobs(folder);
        if (job.Cts?.IsCancellationRequested == true)
        {
            var source = jobs.CancellationSourceFor(job, tracks.Cast<Job>().ToArray());
            MarkUnfinishedAlbumFilesCancelled(job, folder);
            return JobOutcome.Cancelled(source);
        }

        if (tracks.Any(child => child is SongJob && child.TerminalOutcome == JobTerminalOutcome.Failed))
            return AlbumTrackFailure(tracks);

        // The album is complete without the tracks the user cancelled, unless none is left.
        var cancelledTracks = tracks.Where(IsCancelledTrack).ToArray<Job>();
        if (cancelledTracks.Length > 0 && !tracks.Any(child => child is SongJob && JobOrchestrator.IsSuccessfulTerminal(child)))
        {
            var source = jobs.CancellationSourceFor(job, cancelledTracks);
            MarkUnfinishedAlbumFilesCancelled(job, folder);
            return JobOutcome.Cancelled(source);
        }

        return tracks.Any(child => child is SongJob && child.LifecycleState == JobLifecycleState.Terminal
            && !JobOrchestrator.IsSuccessfulTerminal(child) && !IsCancelledTrack(child)) ? AlbumTrackFailure(tracks) : null;
    }

    static bool IsCancelledTrack(FileDownloadJob file)
        => file is SongJob && file.TerminalOutcome == JobTerminalOutcome.Cancelled;

    static JobOutcome AlbumTrackFailure(IReadOnlyList<FileDownloadJob> children)
    {
        var audio = children.OfType<SongJob>().ToArray();
        int complete = audio.Count(JobOrchestrator.IsSuccessfulTerminal);
        var failed = audio.FirstOrDefault(song => song.TerminalOutcome == JobTerminalOutcome.Failed);
        if (complete == 0)
            return JobOutcome.Failed(failed is { FailureReason: not JobFailureReason.None }
                ? failed.FailureReason : JobFailureReason.AllDownloadsFailed, failed?.FailureMessage, failed?.FailureDetail);

        string message = $"{complete} of {audio.Length} album tracks completed or were already present.";
        if (failed?.FailureMessage is { Length: > 0 } cause)
            message += $" {cause}";
        return JobOutcome.Failed(JobFailureReason.ChildJobsFailed, message, failed?.FailureDetail);
    }

    async Task HandleIncompleteAlbumIfNeededAsync(
        AlbumJob job,
        AlbumFolder folder,
        JobOutcome outcome,
        DownloadSettings config)
    {
        if (outcome.TerminalOutcome is JobTerminalOutcome.Failed or JobTerminalOutcome.Cancelled)
            await context.OutputFinalizer.HandleIncompleteAlbumAsync(job, folder, config.ResolveIncompleteAlbumAction(job.IsHandPicked), config);
    }

    void MarkUnfinishedAlbumFilesCancelled(AlbumJob job, AlbumFolder folder)
    {
        foreach (var child in job.EnsureFolderJobs(folder).Where(child => child.LifecycleState != JobLifecycleState.Terminal))
        {
            JobOutcomeCommitter.Commit(child, JobOutcome.Cancelled(JobCancellationSource.ParentJob));
        }
    }

    private void Info(Job job, string message)
        => context.Events.RaiseJobMessage(
            job,
            LogLevel.Information,
            null,
            message);


}
