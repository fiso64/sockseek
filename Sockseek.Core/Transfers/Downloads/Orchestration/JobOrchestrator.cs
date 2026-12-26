using Sockseek.Api;
using System.Collections.Concurrent;
using System.Diagnostics;
using Soulseek;
using Sockseek.Core.Models;
using Sockseek.Core.Planning;
using Sockseek.Core.Transfers.Downloads;
using Sockseek.Core.Jobs;
using Sockseek.Core.Services;
using Sockseek.Core.Settings;


namespace Sockseek.Core;

internal sealed class JobOrchestrator
{
    private readonly DownloadExecutionContext context;
    private readonly Func<Job, Task> finalizeManualSelectionForChild;
    private readonly DiscoveryCoordinator discovery;
    private readonly DownloadExecutorCoordinator download;
    private readonly ILogger<JobOrchestrator> logger;

    public JobOrchestrator(DownloadExecutionContext context, Func<Job, Task> finalizeManualSelectionForChild)
    {
        this.context = context;
        this.finalizeManualSelectionForChild = finalizeManualSelectionForChild;
        logger = context.LoggerFactory.CreateLogger<JobOrchestrator>();
        discovery = new DiscoveryCoordinator(context, this);
        download = new DownloadExecutorCoordinator(context, this);
    }
    // ── recursive job processor ───────────────────────────────────────────────

    public async Task ProcessRootJob(Job rootJob, bool requiresLogin, bool automaticStaleChecksEnabled,
        bool emitAutoProfileFinalSummary = true)
    {
        long startedAt = Stopwatch.GetTimestamp();
        DownloadLogMessages.RootJobStarted(logger, rootJob.Id, rootJob.Kind);
        try
        {
            context.RegisterForExecution(rootJob, default, null);
            if (requiresLogin)
            {
                try
                {
                    await context.Runtime.EnsureServicesInitializedAsync(rootJob.Cts!.Token, automaticStaleChecksEnabled);
                }
                catch (OperationCanceledException) when (IsJobCancellationRequested(rootJob, default))
                {
                    MarkCancelledIfActive(rootJob, CancellationSourceFor(rootJob));
                    context.Events.RaiseJobExecutionCompleted(rootJob);
                    return;
                }
            }
            RegisterExecutionChildren(rootJob, null);
            await ProcessRegisteredJob(rootJob, default, null);
        }
        finally
        {
            if (emitAutoProfileFinalSummary)
                context.EmitAutoProfileFinalSummary(rootJob);
            long durationMilliseconds = (long)Stopwatch.GetElapsedTime(startedAt).TotalMilliseconds;
            DownloadLogMessages.RootJobFinished(logger, rootJob, durationMilliseconds);
        }
    }

    public async Task<RetrieveFolderJob> ProcessFolderRetrieval(
        AlbumFolder folder,
        Job parentJob,
        string? statusMessage = null)
        => await discovery.ProcessFolderRetrieval(folder, parentJob, statusMessage);

    public async Task<JobOutcome> RunOnCompleteIfApplicable(Job job, SongJob? song, JobContext ctx, JobOutcome outcome)
        => await download.RunOnCompleteIfApplicable(job, song, ctx, outcome);

    public Task ProcessJob(Job job, CancellationToken parentToken = default, Job? parentJob = null)
    {
        RegisterExecutionTree(job, parentToken, parentJob);
        return ProcessRegisteredJob(job, parentToken, parentJob);
    }

    private void RegisterExecutionTree(Job job, CancellationToken parentToken, Job? parentJob)
    {
        context.RegisterForExecution(job, parentToken, parentJob);
        RegisterExecutionChildren(job, parentJob);
    }

    private void RegisterExecutionChildren(Job job, Job? parentJob)
    {
        if (job is not JobList list) return;

        // Publish all known members, including nested lists, independently of
        // when they run. Extracted/generated results enter here once
        // they have been prepared, without eagerly invoking any extractor.
        // Both group modes expose generated members under their semantic
        // owner; the list still supplies scheduling and cancellation lifetime.
        var childParent = parentJob is SongGroupsJob or AlbumGroupsJob ? parentJob : list;
        foreach (var child in list.Jobs)
            RegisterExecutionTree(child, list.Cts!.Token, childParent);
    }

    /// <summary>The pool <paramref name="job"/> waits in before it starts.</summary>
    internal static SlotNeed SlotNeedOf(Job job)
    {
        bool printsResults = job.Config?.PrintResults == true;
        return job switch
        {
            RemoteFileJob or RetrieveFolderJob => SlotNeed.PeerRequest,
            SongJob song => song.ResolvedPeerTarget != null && !printsResults ? SlotNeed.PeerRequest : SlotNeed.Job,
            // A chosen folder needs no search; its files ask the peer themselves.
            AlbumJob album => album.ResolvedTarget != null ? SlotNeed.None : SlotNeed.Job,
            SearchJob or SongGroupsJob or AlbumGroupsJob => SlotNeed.Job,
            _ => SlotNeed.None,
        };
    }

    private async Task ProcessRegisteredJob(Job job, CancellationToken parentToken, Job? parentJob, WorkSlot? slot = null)
    {
        bool executionCompletedRaised = false;

        void RaiseJobExecutionCompleted()
        {
            if (executionCompletedRaised)
                return;

            executionCompletedRaised = true;
            context.Events.RaiseJobExecutionCompleted(job);
        }

        try
        {
            // ── ExtractJob: run extractor, set Result, recurse ───────────────────
            if (job is ExtractJob ej)
            {
                var extractResult = await discovery.ProcessExtractJob(ej, parentJob, parentToken);
                JobOutcomeCommitter.Commit(ej, extractResult.Outcome);

                // ExtractJob completion moment: extraction is terminal here.
                // Any later automatic processing of a successful result job is separate execution.
                RaiseJobExecutionCompleted();

                if (extractResult.Result == null || !ej.AutoProcessResult)
                    return;

                // Pass parentToken (not ej.Cts.Token): the Result is a sibling of the ExtractJob in
                // the CTS hierarchy. Cancelling the ExtractJob after extraction completes has no effect
                // on the already-running Result; the Result can be cancelled independently.
                DownloadLogMessages.JobDecision(
                    logger,
                    job.Id,
                    "processing extracted result",
                    1);
                await ProcessJob(extractResult.Result, parentToken, parentJob);

                var extractCtx = context.Ctx(ej);
                context.UpdateOutputs(ej, extractCtx);

                // For single extracted jobs with a source line (e.g. a lone AlbumJob from a CSV row),
                // trigger removal now that processing is complete. Multi-item results use LineNumber=0
                // (no source line of their own) and handle per-child removal inside ProcessJob.
                await MaybeRemoveFromSource(extractResult.Result, ej.Config);

                return;
            }

            if (job is JobList jl)
            {
                await ProcessJobList(jl, parentToken, parentJob);
                return;
            }

            // ── Leaf jobs: skip checks, search, download ─────────────────────────
            await ProcessLeafJob(job, parentToken, parentJob, slot);
        }
        catch (OperationCanceledException) when (IsJobCancellationRequested(job, parentToken))
        {
            MarkCancelledIfActive(job, CancellationSourceFor(job));
        }
        finally
        {
            if (job.Config != null)
                await MaybeRemoveFromSource(job, job.Config);

            // The rest of the request can run for days. A manual job may still choose
            // again, and a search or print job was run for its results.
            if (job.IsTerminal && job.Retention == JobRetention.History && job.DownloadBehavior != DownloadBehavior.Manual)
                job.ReleaseSearchResults();

            RaiseJobExecutionCompleted();

            if (job is SongJob or AlbumJob)
                await finalizeManualSelectionForChild(job);
        }
    }

    internal bool IsJobCancellationRequested(Job job, CancellationToken parentToken)
        => context.Runtime.IsCancellationRequested
            || parentToken.IsCancellationRequested
            || job.Cts?.IsCancellationRequested == true;

    /// <summary>What cancelled a job, taken from the jobs it is made of when it has no source of its own.</summary>
    internal JobCancellationSource CancellationSourceFor(Job job, params Job?[] relatedJobs)
    {
        if (job.CancellationSource != JobCancellationSource.None)
            return job.CancellationSource;

        var source = ChooseDerivedCancellationSource(relatedJobs.SelectMany(CancellationSourcesFromSubtree));
        if (source != JobCancellationSource.None)
            return source;

        // Cancelling a parent stops its jobs without marking them. InternalEngine always means that the engine stopped.
        return context.Runtime.IsCancellationRequested ? JobCancellationSource.InternalEngine : JobCancellationSource.ParentJob;
    }

    static JobCancellationSource ChooseDerivedCancellationSource(IEnumerable<JobCancellationSource> sources)
    {
        var best = JobCancellationSource.None;
        var bestRank = 0;
        foreach (var source in sources)
        {
            var rank = DerivedCancellationSourceRank(source);
            if (rank > bestRank)
            {
                best = source;
                bestRank = rank;
            }
        }

        return best;
    }

    static int DerivedCancellationSourceRank(JobCancellationSource source) => source switch
    {
        // Whatever the user cancelled before, the stop is what ended the rest.
        JobCancellationSource.InternalEngine => 60,
        JobCancellationSource.UserRequestedAllJobs => 50,
        JobCancellationSource.UserRequestedWorkflow => 40,
        JobCancellationSource.UserRequestedJob => 30,
        JobCancellationSource.ParentJob => 10,
        _ => 0,
    };

    static IEnumerable<JobCancellationSource> CancellationSourcesFromSubtree(Job? job)
    {
        if (job == null)
            yield break;

        if (job.CancellationSource != JobCancellationSource.None)
        {
            yield return job.CancellationSource;
            yield break;
        }

        switch (job)
        {
            case JobList list:
                foreach (var source in list.Jobs.SelectMany(CancellationSourcesFromSubtree))
                    yield return source;
                break;

            case DirectoryDownloadJob directory:
                foreach (var source in directory.FileJobs.SelectMany(CancellationSourcesFromSubtree))
                    yield return source;
                break;

            case SongGroupsJob group:
                foreach (var source in group.Songs.SelectMany(CancellationSourcesFromSubtree))
                    yield return source;
                break;

            case AlbumGroupsJob group:
                foreach (var source in group.Albums.SelectMany(CancellationSourcesFromSubtree))
                    yield return source;
                break;

            case ExtractJob extract:
                foreach (var source in CancellationSourcesFromSubtree(extract.Result))
                    yield return source;
                break;
        }
    }

    static void MarkCancelledIfActive(Job job, JobCancellationSource source)
    {
        if (!job.IsTerminal)
        {
            JobOutcomeCommitter.Commit(job, JobOutcome.Cancelled(source));
        }
    }

    internal static void ApplyDownloadBehaviorPolicy(Job job, DownloadBehaviorPolicy policy)
    {
        job.DownloadBehaviorPolicy = policy;

        switch (job)
        {
            case JobList list:
                foreach (var child in list.Jobs)
                    ApplyDownloadBehaviorPolicy(child, policy);
                break;
            case ExtractJob extract:
                extract.ResultDownloadBehaviorPolicy = policy;
                if (extract.Result != null)
                    ApplyDownloadBehaviorPolicy(extract.Result, policy);
                break;
            case SongGroupsJob group:
                foreach (var song in group.Songs)
                    ApplyDownloadBehaviorPolicy(song, policy);
                break;
            case AlbumGroupsJob group:
                foreach (var album in group.Albums)
                    ApplyDownloadBehaviorPolicy(album, policy);
                break;
        }
    }

    public async Task ProcessJobList(JobList jl, CancellationToken parentToken, Job? parentJob)
    {
        var ctx = context.Contexts.TryGetValue(jl, out var c) ? c : null;
        var config = jl.Config!;
        jl.UpdateActivity(JobActivityPhase.RunningChildren);
        var childParentJob = parentJob is SongGroupsJob or AlbumGroupsJob ? parentJob : jl;
        var batchOwner = childParentJob;

        if (ctx?.PreprocessTracks == true)
        {
            Preprocessor.PreprocessJob(jl, config.Preprocess);
            JobPreparer.ApplySearchSettings(jl, config.Search);
        }

        if (config.PrintJobs)
        {
            await ProcessChildren(jl, childParentJob);
            SetJobListTerminalState(jl);
            return;
        }

        // ── skip checks for direct SongJob children ──────────────────────
        var directSongs = jl.Jobs.OfType<SongJob>().ToList();
        var skipEligibleDirectSongs = directSongs
            .Where(song => !song.Config.PrintJobs && !song.Config.PrintResults)
            .ToList();
        var existing = new List<SongJob>();
        var notFound = new List<SongJob>();

        if (skipEligibleDirectSongs.Count > 0)
        {
            // Any number of lists can start at once; their passes over the disk take turns.
            using var passSlot = context.Runtime.Slots.NewDiskPassSlot();
            try { await passSlot.AcquireAsync(jl.Cts!.Token); }
            catch (OperationCanceledException) { }
            IReadOnlyDictionary<string, RecordedDownload>? recorded = null;
            try
            {
                recorded = await context.SkipEvaluation.RecordedAsync(
                    skipEligibleDirectSongs.Where(song => song.Config.Skip.SkipExisting && song.CanBeSkipped), jl.Cts!.Token);
            }
            catch (OperationCanceledException) { }
            foreach (var song in skipEligibleDirectSongs)
            {
                // Leave unvisited children for the normal cancellation drain below.
                if (jl.Cts!.IsCancellationRequested) break;
                var songCtx = context.Ctx(song);
                var songConfig = song.Config;

                if (songConfig.Skip.SkipNotFound
                    && context.SkipEvaluation.TrySetNotFoundLastTime(song, songCtx.IndexEditor))
                {
                    notFound.Add(song);
                    continue;
                }

                if (songConfig.Skip.SkipExisting
                    && song.LifecycleState == JobLifecycleState.Pending
                    && await context.SkipEvaluation.TrySetAlreadyExistsAsync(batchOwner, song, songConfig, songCtx.IndexEditor, recorded))
                {
                    existing.Add(song);
                }
            }

            context.Events.RaiseTrackBatchResolved(batchOwner,
                skipEligibleDirectSongs.Where(s => s.LifecycleState == JobLifecycleState.Pending).ToList(),
                existing,
                notFound);

        }

        context.UpdateOutputs(jl, ctx);
        await RemoveCompletedRequests(existing.Where(song => ShouldRemoveFromSource(song, song.Config)));

        try
        {
            // ── fan-out ───────────────────────────────────────────────────────
            if (directSongs.Count > 0)
            {
                var intervalReporter = context.EngineSettings.ReportIntervalProgress
                    ? new IntervalProgressReporter(
                        TimeSpan.FromSeconds(30),
                        5,
                        directSongs,
                        context.Events,
                        jl.WorkflowId)
                    : null;

                var cancelledEditors = new ConcurrentDictionary<DownloadOutputFile, byte>();
                var progressGate = new object();
                var copies = directSongs.GroupBy(song => song.Id).ToDictionary(group => group.Key, group => group.Count());
                var reported = new HashSet<Guid>();
                int downloaded = directSongs.Count(IsSubtreeSuccessful);
                int failed = directSongs.Count(IsSubtreeUnsuccessful);
                try
                {
                    await context.Runtime.Slots.ForEachAsync(
                        jl.Jobs.ToList(),
                        SlotNeedOf,
                        child => child.Cts?.Token ?? jl.Cts!.Token,
                        async (child, slot) =>
                        {
                            bool wasInitial = child is SongJob s && s.LifecycleState == JobLifecycleState.Pending;
                            await ProcessRegisteredJob(child, jl.Cts!.Token, childParentJob, slot);

                            if (wasInitial && child is SongJob song)
                            {
                                var songContext = context.Ctx(song);
                                if (jl.Cts!.IsCancellationRequested)
                                {
                                    // Cancellation drains queued children too. Rebuilding
                                    // a whole index/playlist and recounting the list per
                                    // child turns that drain into quadratic synchronous
                                    // work inside CancellationTokenSource.Cancel(). Keep
                                    // every child's outcome, then flush each distinct
                                    // output once, including per-child output overrides.
                                    if (songContext.IndexEditor is { } index) cancelledEditors.TryAdd(index, 0);
                                    if (songContext.PlaylistEditor is { } playlist) cancelledEditors.TryAdd(playlist, 0);
                                }
                                else
                                {
                                    context.UpdateOutputs(song, songContext);
                                    intervalReporter?.MaybeReport(song);
                                    // Completion contributes only this identity's
                                    // memberships; do not recount every sibling.
                                    lock (progressGate)
                                    {
                                        if (reported.Add(song.Id))
                                        {
                                            if (IsSubtreeSuccessful(song)) downloaded += copies[song.Id];
                                            if (IsSubtreeUnsuccessful(song)) failed += copies[song.Id];
                                        }
                                        context.Events.RaiseOverallProgress(downloaded, failed, directSongs.Count);
                                    }
                                }

                                await MaybeRemoveFromSource(song, song.Config);
                            }
                        });
                }
                finally
                {
                    // Try all independent outputs even if one cannot be written.
                    Exception? flushFailure = null;
                    foreach (var editor in cancelledEditors.Keys)
                    {
                        try
                        {
                            editor.Reconcile();
                            context.Runtime.Files.RequestOutputUpdate(editor);
                        }
                        catch (Exception ex) { flushFailure ??= ex; }
                    }
                    if (flushFailure != null)
                        System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(flushFailure);
                }

                int dlFinal = directSongs.Count(IsSubtreeSuccessful);
                int flFinal = directSongs.Count(IsSubtreeUnsuccessful);
                if (jl.Cts!.IsCancellationRequested)
                    context.Events.RaiseOverallProgress(dlFinal, flFinal, directSongs.Count);
                context.Events.RaiseListProgress(jl, dlFinal, flFinal, directSongs.Count);
            }
            else
            {
                await ProcessChildren(jl, childParentJob);

                foreach (var child in jl.Jobs)
                    await MaybeRemoveFromSource(child, child.Config);
            }
        }
        catch (OperationCanceledException) when (jl.Cts?.IsCancellationRequested == true)
        {
        }

        SetJobListTerminalState(jl);
        // Child lists can have their own editors. Settle the submission's
        // playlist with the final paths from all of its members.
        context.UpdateOutputs(jl, ctx);
    }

    private Task ProcessChildren(JobList list, Job? parentJob)
        => context.Runtime.Slots.ForEachAsync(
            list.Jobs.ToList(),
            SlotNeedOf,
            child => child.Cts?.Token ?? list.Cts!.Token,
            (child, slot) => ProcessRegisteredJob(child, list.Cts!.Token, parentJob, slot));

    internal static bool IsSubtreeSuccessful(Job? job)
    {
        if (job == null) return false;

        return job switch
        {
            JobList jl => jl.Jobs.All(IsSubtreeSuccessful),
            ExtractJob ej => ej.TerminalOutcome == JobTerminalOutcome.Succeeded && ej.Result != null && IsSubtreeSuccessful(ej.Result),
            AlbumGroupsJob aag => aag.Albums.Count > 0 ? aag.Albums.All(IsSubtreeSuccessful) : IsSuccessfulTerminal(aag),
            SongGroupsJob ag => ag.Songs.Count > 0 ? ag.Songs.All(IsSubtreeSuccessful) : IsSuccessfulTerminal(ag),
            _ => IsSuccessfulTerminal(job),
        };
    }

    public async Task FlushManualSelectionTerminalEffectsAsync(Job job)
    {
        if (context.Contexts.TryGetValue(job, out var ctx))
        {
            context.UpdateOutputs(job, ctx);
        }

        await MaybeRemoveFromSource(job, job.Config);
        context.Events.RaiseJobExecutionCompleted(job);
    }

    void SetJobListTerminalState(JobList jobList)
    {
        bool anySuccessful = jobList.Jobs.Any(IsSubtreeSuccessful);
        bool anyCancelled = jobList.Jobs.Any(HasCancelledDescendant);
        bool anyUnsuccessful = jobList.Jobs.Any(IsSubtreeUnsuccessful);

        if (anySuccessful && (anyCancelled || anyUnsuccessful))
        {
            var source = anyCancelled
                ? CancellationSourceFor(jobList, jobList)
                : JobCancellationSource.None;
            JobOutcomeCommitter.Commit(jobList, JobOutcome.PartialSuccess(cancellationSource: source));
            return;
        }

        if (jobList.Cts?.IsCancellationRequested == true || anyCancelled)
        {
            var source = jobList.Cts?.IsCancellationRequested == true
                ? CancellationSourceFor(jobList)
                : CancellationSourceFor(jobList, jobList);
            JobOutcomeCommitter.Commit(jobList, JobOutcome.Cancelled(source));
            return;
        }

        if (anyUnsuccessful)
        {
            JobOutcomeCommitter.Commit(jobList, JobOutcome.Failed(JobFailureReason.ChildJobsFailed));
            return;
        }

        JobOutcomeCommitter.Commit(jobList, JobOutcome.Done());
    }

    internal static bool IsSubtreeUnsuccessful(Job job)
    {
        if (job.TerminalOutcome is JobTerminalOutcome.Failed
            or JobTerminalOutcome.PartialSuccess
            || (job.TerminalOutcome == JobTerminalOutcome.Skipped
                && job.SkipReason is not JobSkipReason.AlreadyExists and not JobSkipReason.Manual))
            return true;

        return job switch
        {
            JobList list => list.Jobs.Any(IsSubtreeUnsuccessful),
            DirectoryDownloadJob directory => directory.FileJobs.Any(IsSubtreeUnsuccessful),
            SongGroupsJob group => group.Songs.Any(IsSubtreeUnsuccessful),
            AlbumGroupsJob group => group.Albums.Any(IsSubtreeUnsuccessful),
            ExtractJob extract => extract.Result != null && IsSubtreeUnsuccessful(extract.Result),
            _ => false,
        };
    }

    internal static bool IsSuccessfulTerminal(Job job)
        => job.TerminalOutcome == JobTerminalOutcome.Succeeded
            || (job.TerminalOutcome == JobTerminalOutcome.Skipped && job.SkipReason == JobSkipReason.AlreadyExists);

    internal static bool HasCancelledDescendant(Job job)
    {
        if (job.TerminalOutcome == JobTerminalOutcome.Cancelled)
            return true;

        return job switch
        {
            JobList list => list.Jobs.Any(HasCancelledDescendant),
            DirectoryDownloadJob directory => directory.FileJobs.Any(HasCancelledDescendant),
            SongGroupsJob group => group.Songs.Any(song => song.TerminalOutcome == JobTerminalOutcome.Cancelled),
            AlbumGroupsJob group => group.Albums.Any(HasCancelledDescendant),
            ExtractJob extract => extract.Result != null && HasCancelledDescendant(extract.Result),
            _ => false,
        };
    }

    private bool ShouldRemoveFromSource(Job job, DownloadSettings config)
        => !config.DoNotDownload && config.Extraction.RemoveTracksFromSource
            && job is not (SearchJob or RetrieveFolderJob) && job.SourceMutation != null
            && IsSubtreeSuccessful(job) && context.SourceMutations.TryClaim(job);

    private Task MaybeRemoveFromSource(Job job, DownloadSettings config)
        => ShouldRemoveFromSource(job, config) ? RemoveCompletedRequests([job]) : Task.CompletedTask;

    private async Task RemoveCompletedRequests(IEnumerable<Job> jobs)
    {
        var documents = jobs.GroupBy(job =>
        {
            var ctx = context.Ctx(job);
            return (ctx.IndexEditor, ctx.PlaylistEditor);
        });
        foreach (var group in documents)
        {
            // Source removal is a receipt for the requested outputs. Publish
            // every selected entry in this batch before consuming its rows.
            foreach (var job in group)
                context.UpdateOutputs(job, context.Ctx(job));
            bool ready = true;
            foreach (var document in new[] { group.Key.IndexEditor, group.Key.PlaylistEditor })
                if (document?.IsWritable == true && await context.Runtime.Files.FlushOutputAsync(document) != null)
                    ready = false;
            if (ready) await context.SourceMutations.ApplyAsync(group);
            else context.Events.RaiseJobMessage(group.First(), LogLevel.Warning, "source-mutation",
                "The requested output files could not be written. The requests were kept in the source.");
        }
    }

    async Task<JobOutcome> ProcessLeafJob(Job job, CancellationToken parentToken, Job? parentJob, WorkSlot? startedWith)
    {
        var ctx = context.Ctx(job);
        var config = job.Config;

        if (ctx.PreprocessTracks)
        {
            Preprocessor.PreprocessJob(job, config.Preprocess);
            JobPreparer.ApplySearchSettings(job, config.Search);
        }

        // ── skip checks ──────────────────────────────────────────────────────

        if (config.PrintJobs)
        {
            var outcome = JobOutcome.Done();
            JobOutcomeCommitter.Commit(job, outcome);
            return outcome;
        }

        if (config.Skip.SkipNotFound && !config.PrintResults && job.CanBeSkipped)
        {
            if (context.SkipEvaluation.TryGetNotFoundLastTimeOutcome(job) is { } outcome)
            {
                JobOutcomeCommitter.Commit(job, outcome);
                context.Events.RaiseJobMessage(
                    job,
                    LogLevel.Information,
                    null,
                    "not found during a prior run; skipping");
                return outcome;
            }
        }

        if (config.Skip.SkipExisting && !config.PrintResults && job.CanBeSkipped
            && await context.SkipEvaluation.TryGetJobAlreadyExistsOutcomeAsync(job, ctx) is { } alreadyExistsOutcome)
        {
            JobOutcome completed;
            if (job is SongJob existingSong)
            {
                var organizer = new FileManager(
                    existingSong,
                    config.Output,
                    config.Extraction,
                    context.LoggerFactory.CreateLogger<FileManager>(),
                    ctx.OutputScope);
                completed = await download.CommitAndFinalizeSong(
                    existingSong,
                    existingSong,
                    alreadyExistsOutcome,
                    ctx,
                    organizer,
                    finalizePlacement: false,
                    updateIndexes: false);
            }
            else
            {
                DownloadExecutorCoordinator.ApplyPreCommitOutcomeMetadata(job, alreadyExistsOutcome);
                var postProcessOutcome = DownloadExecutorCoordinator.OutcomeWithCurrentMetadata(job, alreadyExistsOutcome);
                postProcessOutcome = await download.RunOnCompleteIfApplicable(job, null, ctx, postProcessOutcome);
                completed = postProcessOutcome;
                JobOutcomeCommitter.Commit(job, completed);
            }

            if (!string.IsNullOrEmpty(completed.DownloadPath))
                ctx.IndexEditor?.NotifyJobDownloadPath(job.Id, completed.DownloadPath);
            context.UpdateOutputs(job, ctx);
            return completed;
        }

        // ── source search / download ──────────────────────────────────────────
        // A fan-out starts a job with its slot. One started alone waits here.
        var need = SlotNeedOf(job);
        // One cancelled before its turn to start never starts. That holds for
        // an album whose folder was chosen too, though it waits for no slot.
        if (need != SlotNeed.None || job is AlbumJob)
            job.Cts!.Token.ThrowIfCancellationRequested();
        if (need == SlotNeed.None)
            return await ProcessLeafJobCore(job, ctx, parentToken, parentJob, null);

        using var slot = startedWith ?? context.Runtime.Slots.NewSlot(need);
        // A file with a fixed source is shown before its request has a slot:
        // it keeps its place in line and waits for the slot when it asks.
        var file = need == SlotNeed.PeerRequest ? job as FileDownloadJob : null;
        if (file != null)
        {
            slot.Reserve();
            file.RequestSlot = slot;
        }
        else await slot.AcquireAsync(job.Cts!.Token);
        try
        {
            return await ProcessLeafJobCore(job, ctx, parentToken, parentJob, slot);
        }
        finally
        {
            if (file != null) file.RequestSlot = null;
        }
    }

    async Task<JobOutcome> ProcessLeafJobCore(Job job, JobContext ctx, CancellationToken parentToken, Job? parentJob, WorkSlot? slot)
    {
        var config = job.Config;

        if (job is SearchJob searchJob)
            return await discovery.ProcessSearchJob(searchJob, parentToken);

        if (job is RetrieveFolderJob retrieveFolderJob)
            return await discovery.ProcessRetrieveFolderJob(retrieveFolderJob, parentToken);

        if (job is SongJob songJob)
        {
            if (await discovery.ProcessSongDiscovery(songJob, parentToken) is { } outcome)
                return outcome;
        }

        if (job is AlbumJob albumJob)
        {
            if (await discovery.ProcessAlbumDiscovery(albumJob, ctx, parentToken) is { } outcome)
                return outcome;
        }

        if (job is SongGroupsJob songGroupsJob)
        {
            if (await discovery.ProcessGroupDiscovery(songGroupsJob, ctx, parentToken) is { } outcome)
                return outcome;
            // The group's slot covers its search. Its songs take their own.
            slot?.Release();
        }

        if (job is AlbumGroupsJob albumGroupsJob)
            return await discovery.ProcessAlbumGroupsDiscovery(albumGroupsJob, ctx, parentToken, slot);

        if (config.PrintResults)
        {
            return JobOutcome.NoChange();
        }

        return await download.ProcessLeafDownload(job, ctx, parentToken, parentJob);
    }

}
