using Sockseek.Core.Services;
using System.Runtime.CompilerServices;
using Sockseek.Api;
using Sockseek.Core.Jobs;
using Sockseek.Core.Planning;
using Sockseek.Core.Snapshots;
using Sockseek.Persistence.Read;

namespace Sockseek.Server.Persistence;

public sealed record CombinedJobPage(
    IReadOnlyList<JobSummaryDto> Items, string? NextCursor, StateStreamPositionDto ReadPosition, long ReadSequence);
/// <summary>Canonical current/retained job, workflow and submission reads.</summary>
public sealed partial class JobReadService(EngineStateStore live, EngineSupervisor supervisor,
    PersistenceCoordinator persistence, ILogger<JobReadService>? logger = null)
{
    private readonly Sockseek.Core.Diagnostics.RepeatedWarningGate sourceReadWarnings = new();
    // A live job can be inspected repeatedly while its original search is in history.
    // Keep positive lookups only for that job's lifetime and until the next deletion.
    private sealed record RetainedSource(Guid Id, long RemovalVersion);
    private readonly ConditionalWeakTable<Job, RetainedSource> retainedSources = new();

    private async Task<bool> IsSourceJobAvailableAsync(Guid? sourceId, CancellationToken cancellationToken, Job? owner = null)
    {
        if (sourceId is not Guid id) return false;
        if (live.IsJobAvailable(id)) return true;
        long version = persistence.JobRemovalVersion;
        if (owner != null && retainedSources.TryGetValue(owner, out var known)
            && known.Id == id && known.RemovalVersion == version) return true;
        try
        {
            if (persistence.JobHistory is { } history)
            {
                await persistence.WaitForJobHandoffAsync(id, cancellationToken, includeSearchResults: false).ConfigureAwait(false);
                if (await history.ContainsJobAsync(id, cancellationToken).ConfigureAwait(false))
                {
                    if (owner != null) retainedSources.AddOrUpdate(owner, new(id, version));
                    return true;
                }
            }
            return live.IsJobAvailable(id);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            if (logger != null && sourceReadWarnings.TryAcquire(out long suppressed))
                ServerLogMessages.SourceJobAvailabilityFailed(logger, ex, suppressed);
            return false;
        }
    }

    private async Task<JobDetailDto> WithSourceAvailabilityAsync(JobDetailDto detail, CancellationToken cancellationToken, Job? owner)
        => await WithRepeatOptionsAsync(detail with {
            SourceJobAvailable = await IsSourceJobAvailableAsync(detail.Summary.Relationships.SourceJobId, cancellationToken, owner).ConfigureAwait(false)
        }, cancellationToken);

    private async Task<JobDetailDto> WithRepeatOptionsAsync(JobDetailDto detail, CancellationToken ct)
    {
        var job = detail.Summary;
        if (job.Lifecycle.LifecycleState != JobLifecycleState.Terminal || job.Display.SubmissionId is not Guid submission ||
            persistence.JobHistory == null || persistence.Submissions == null) return detail;
        bool canRun = false, canExtract = false, canEdit = false;
        if (job.Display.Kind is not (ServerJobKind.RemoteFile or ServerJobKind.RemoteDirectory))
        {
            var json = await persistence.Submissions.GetSpecificationJsonAsync(submission, ct);
            var specification = json == null ? null : SubmissionSpecificationCodec.Deserialize(json);
            canRun = specification?.CanRunAgain(job.JobId) == true;
            if (canRun && specification!.ForRequest(job.JobId) is { } request)
            {
                canExtract = request.CanExtractAgain();
                // A song or album is edited as itself, whatever gave it.
                canEdit = job.Display.Kind is ServerJobKind.Song or ServerJobKind.Album
                    || JobRequestMapper.CreateEditableDraft(request.Command) != null;
            }
        }
        int missing = 0;
        Guid? file = null;
        if (!canRun && job.Lifecycle.TerminalOutcome is not JobTerminalOutcome.Succeeded
            && job.Display.Kind is ServerJobKind.RemoteDirectory or ServerJobKind.Album or ServerJobKind.RemoteFile or ServerJobKind.Song)
        {
            try { await persistence.WaitForRetryHistoryAsync(live, job.JobId, ct); }
            catch (PersistenceHandoffException) { return detail; } // Live details survive loss of retry history.
            if (job.Display.Kind is ServerJobKind.RemoteDirectory or ServerJobKind.Album)
            {
                var key = new DirectoryRetryKey(job.JobId);
                var status = await persistence.JobHistory.GetDirectoryRetryStatusAsync([key], ct);
                missing = status.GetValueOrDefault(key)?.MissingFiles ?? 0;
            }
            else if (job.Display.Kind is ServerJobKind.RemoteFile or ServerJobKind.Song && persistence.TransferHistory != null)
            {
                var page = await persistence.TransferHistory.GetTransfersAsync(new(Limit: 1, JobId: job.JobId, Direction: TransferDirection.Download), ct);
                if (page.Items.FirstOrDefault() is { CanRetry: true } candidate) file = candidate.Id;
            }
        }
        var item = canRun && persistence.Wishlists is { } wishlists ? await wishlists.FindItemByJobAsync(job.JobId, ct) : null;
        return detail with
        {
            RepeatOptions = new(canRun, missing, file, canExtract, canEdit),
            WishlistItem = item == null ? null : new(item.WishlistId, item.Id, item.ParentId, item.Excluded),
        };
    }

    public async Task<DeleteCompletedJobsResponseDto> DeleteCompletedAsync(
        CompletedJobCategory category, CancellationToken cancellationToken)
    {
        if (!Enum.IsDefined(category)) throw new ArgumentException("Unknown job category.");
        if (persistence.Submissions is not { } submissions)
            throw new NotSupportedException("Submission deletion requires persistence.");
        long started = System.Diagnostics.Stopwatch.GetTimestamp();
        var candidates = await submissions.GetCompletedIdsAsync(category == CompletedJobCategory.Searches, cancellationToken).ConfigureAwait(false);
        var active = live.GetJobs(new JobQuery(null, null, null, null, IncludeAll: true))
            .Where(job => job.Lifecycle.LifecycleState != JobLifecycleState.Terminal)
            .Select(job => job.Display.SubmissionId).OfType<Guid>().ToHashSet();
        active.UnionWith(supervisor.GetPendingSubmissionIds());
        var eligible = candidates.Where(id => !active.Contains(id)).ToArray();
        foreach (Guid id in eligible)
            await supervisor.WaitForSubmissionExecutionAsync(id, cancellationToken).ConfigureAwait(false);
        var results = await submissions.DeleteManyAsync(eligible, cancellationToken).ConfigureAwait(false);
        var deleted = results.Where(result => result.RejectedSubmissionCount == 0)
            .Select(result => result.SubmissionId).ToHashSet();
        if (deleted.Count > 0)
        {
            supervisor.ForgetSubmissions(deleted);
            live.RemoveSubmissions(deleted);
            persistence.NotifyJobsRemoved();
        }
        var receipt = new DeleteCompletedJobsResponseDto(results.Sum(result => result.AffectedSubmissionCount),
            results.Sum(result => result.AffectedJobCount), candidates.Count - eligible.Length + results.Sum(result => result.RejectedSubmissionCount));
        if (logger != null)
            ServerLogMessages.CompletedJobsDeleted(logger, Guid.NewGuid(), category,
                (long)System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds,
                receipt.DeletedSubmissions, receipt.DeletedJobs, receipt.SkippedSubmissions);
        return receipt;
    }

    public async Task<SubmissionDeleteResult> DeleteSubmissionAsync(
        Guid submissionId,
        CancellationToken cancellationToken)
    {
        var liveJobs = live.GetJobs(new JobQuery(
            null, null, null, null, IncludeAll: true, SubmissionId: submissionId));
        if (supervisor.GetPendingSubmissionIds().Contains(submissionId)
            || liveJobs.Any(job => job.Lifecycle.LifecycleState != JobLifecycleState.Terminal))
            return new(submissionId, 0, 0, 1, "nonterminal-jobs");

        long started = System.Diagnostics.Stopwatch.GetTimestamp();
        await supervisor.WaitForSubmissionExecutionAsync(submissionId, cancellationToken).ConfigureAwait(false);
        if (supervisor.ReleaseTransientResults(submissionId, out int released))
            return new(submissionId, 1, released, 0, null);
        if (persistence.Submissions == null)
            throw new NotSupportedException("Submission deletion requires persistence.");
        var result = await persistence.Submissions.DeleteAsync(submissionId, cancellationToken).ConfigureAwait(false);
        if (result.RejectedSubmissionCount == 0)
        {
            supervisor.ForgetSubmissions(new HashSet<Guid> { submissionId });
            live.RemoveSubmissions([submissionId]);
            if (result.AffectedJobCount > 0) persistence.NotifyJobsRemoved();
        }
        if (logger != null && result.AffectedSubmissionCount > 0)
            ServerLogMessages.SubmissionDeleted(logger, submissionId,
                (long)System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds, result.AffectedJobCount);
        return result;
    }

    public async Task<SubmissionDetailDto?> GetSubmissionAsync(
        Guid submissionId,
        CancellationToken cancellationToken = default)
    {
        if (persistence.Submissions == null)
            throw new NotSupportedException("Submission history is unavailable because persistence is disabled or not started.");
        var liveJobs = live.GetJobs(new JobQuery(
            null,
            null,
            null,
            null,
            IncludeAll: true,
            SubmissionId: submissionId));
        persistence.EnsureJobProjectionsAvailable();
        var submission = await persistence.Submissions
            .GetSubmissionAsync(submissionId, cancellationToken)
            .ConfigureAwait(false);
        if (submission == null)
            return null;
        var detail = SubmissionDtoMapper.ToDetail(submission);
        return detail with { Summary = WithLiveSubmissionCounts(detail.Summary, liveJobs) };
    }

    private static SubmissionSummaryDto WithLiveSubmissionCounts(
        SubmissionSummaryDto summary,
        IReadOnlyList<JobSummaryDto> jobs)
    {
        if (jobs.Count == 0)
            return summary;
        return summary with
        {
            TotalJobCount = jobs.Count,
            UserRootJobCount = jobs.Count(job => job.Display.Role == ServerJobRole.UserRoot),
            ActiveJobCount = jobs.Count(job => job.Lifecycle.LifecycleState != JobLifecycleState.Terminal),
            FailedJobCount = jobs.Count(job => job.Lifecycle.TerminalOutcome == JobTerminalOutcome.Failed),
        };
    }

    public async Task<WorkflowDetailDto?> GetWorkflowAsync(
        Guid workflowId,
        CancellationToken cancellationToken = default)
    {
        var liveWorkflow = live.GetWorkflow(workflowId);
        if (liveWorkflow != null)
            return liveWorkflow;
        await persistence.WaitForWorkflowHandoffAsync(workflowId, cancellationToken, includeSearchResults: false)
            .ConfigureAwait(false);
        if (persistence.JobHistory == null)
            return null;
        var historical = await persistence.JobHistory.GetWorkflowAsync(workflowId, cancellationToken).ConfigureAwait(false);
        return historical == null ? null : new WorkflowDetailDto(ToWorkflowSummary(historical));
    }

    public async Task<JobDetailDto?> GetJobByDisplayIdAsync(
        Guid workflowId,
        int displayId,
        CancellationToken cancellationToken = default)
    {
        var liveDetail = live.GetJobDetailByDisplayId(workflowId, displayId);
        if (liveDetail != null)
            return await WithSourceAvailabilityAsync(liveDetail, cancellationToken, supervisor.GetRuntimeJob<Job>(liveDetail.Summary.JobId)).ConfigureAwait(false);
        await persistence.WaitForWorkflowHandoffAsync(workflowId, cancellationToken, includeSearchResults: false)
            .ConfigureAwait(false);
        if (persistence.JobHistory == null)
            return null;
        var job = await persistence.JobHistory.GetJobByDisplayIdAsync(workflowId, displayId, cancellationToken).ConfigureAwait(false);
        if (job == null)
            return null;
        int childCount = await persistence.JobHistory.GetChildCountAsync(job.Id, cancellationToken).ConfigureAwait(false);
        return await WithRepeatOptionsAsync(HistoricalJobDtoMapper.ToDetail(job, childCount), cancellationToken);
    }

    public async Task<CombinedJobPage> GetJobsAsync(
        JobQuery query,
        string? cursor,
        int limit,
        CancellationToken cancellationToken = default)
    {
        ValidateJobPageLimit(limit);
        var decoded = JobHistoryReader.DecodeCursor(cursor);
        if (decoded is { } position && position.NewestFirst != query.NewestFirst)
            throw new ArgumentException("The job cursor has a different sort direction.", nameof(cursor));
        var capture = live.CaptureJobPage(query, decoded?.DisplayId, decoded?.Id,
            limit == int.MaxValue ? limit : limit + 1);
        if (capture.IsCompleteScope || persistence.JobHistory is null)
        {
            bool more = capture.Items.Count > limit;
            var items = capture.Items.Take(limit).ToArray();
            return new(items, more && items.Length > 0
                ? JobHistoryReader.EncodeCursor(items[^1].Display.DisplayId, items[^1].JobId, query.NewestFirst) : null,
                capture.Position, capture.ReadSequence);
        }
        persistence.EnsureJobProjectionsAvailable(query.WorkflowId);
        var persisted = await persistence.JobHistory.GetJobsAsync(new JobHistoryQuery(
            cursor, limit, query.LifecycleState?.ToString(), query.TerminalOutcome?.ToString(),
            query.Kind?.ToString(), query.WorkflowId, query.IncludeAll,
            query.ParentJobId, query.SubmissionId,
            query.NewestFirst, query.ExcludeExtractResults, capture.OwnedJobIds, query.ExcludeKinds?.Select(kind => kind.ToString()).ToArray()), cancellationToken).ConfigureAwait(false);
        // Runtime rows and retained rows are disjoint by ownership. Capture and
        // exact-ID reads use this same runtime-first rule, rather than choosing
        // different authorities for detail, status filtering and list paging.
        var merged = persisted.Items.Select(HistoricalJobDtoMapper.ToSummary).Concat(capture.Items);
        var ordered = (query.NewestFirst
                ? merged.OrderByDescending(row => row.Display.DisplayId).ThenByDescending(row => row.JobId)
                : merged.OrderBy(row => row.Display.DisplayId).ThenBy(row => row.JobId))
            .Take(limit == int.MaxValue ? limit : limit + 1).ToArray();
        bool hasMore = ordered.Length > limit || persisted.NextCursor is not null || capture.Items.Count > limit;
        var pageItems = ordered.Take(limit).ToArray();
        return new(pageItems, hasMore && pageItems.Length > 0
            ? JobHistoryReader.EncodeCursor(pageItems[^1].Display.DisplayId, pageItems[^1].JobId, query.NewestFirst) : null,
            capture.Position, capture.ReadSequence);
    }

    public async Task<IReadOnlyList<JobSummaryDto>> LookupJobsAsync(
        JobLookupRequestDto request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request.JobIds);
        Guid[] ids = request.JobIds.Distinct().ToArray();
        var found = live.GetJobSummaries(ids).ToDictionary(job => job.JobId);
        Guid[] missing = ids.Where(id => !found.ContainsKey(id)).ToArray();
        foreach (Guid id in missing)
            await persistence.WaitForJobHandoffAsync(id, cancellationToken, includeSearchResults: false).ConfigureAwait(false);
        if (missing.Length > 0 && persistence.JobHistory is { } history)
            foreach (var job in await history.GetJobsByIdsAsync(missing, cancellationToken).ConfigureAwait(false))
                found[job.Id] = HistoricalJobDtoMapper.ToSummary(job);
        return ids.Where(found.ContainsKey).Select(id => found[id]).ToArray();
    }

    /// <summary>The job once it has ended.</summary>
    public Task<JobSummaryDto> WaitForEndAsync(Guid jobId, CancellationToken ct)
        => WaitForAsync(jobId, job => job.Lifecycle.LifecycleState == JobLifecycleState.Terminal, ct);

    /// <summary>
    /// Waits until a job has ended or needs the caller to choose, the time is up, or the
    /// daemon stops. A job that is not live has nothing to wait for.
    /// </summary>
    public async Task WaitUntilSettledAsync(Guid jobId, TimeSpan longest, CancellationToken stopping, CancellationToken ct)
    {
        if (live.GetJobSummary(jobId) is null) return;
        using var wait = CancellationTokenSource.CreateLinkedTokenSource(stopping, ct);
        wait.CancelAfter(longest);
        try
        {
            await WaitForAsync(jobId, job => job.Lifecycle.LifecycleState
                is JobLifecycleState.Terminal or JobLifecycleState.AwaitingSelection, wait.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
    }

    private async Task<JobSummaryDto> WaitForAsync(Guid jobId, Func<JobSummaryDto, bool> reached, CancellationToken ct)
    {
        var found = new TaskCompletionSource<JobSummaryDto>(TaskCreationOptions.RunContinuationsAsynchronously);
        void Check(JobSummaryDto job)
        {
            if (job.JobId == jobId && reached(job)) found.TrySetResult(job);
        }
        live.JobUpserted += Check;
        try
        {
            // It may have got there before anyone listened.
            foreach (var job in await LookupJobsAsync(new JobLookupRequestDto([jobId]), ct)) Check(job);
            return await found.Task.WaitAsync(ct);
        }
        finally { live.JobUpserted -= Check; }
    }

    public async Task<string?> GetFailureDetailAsync(Guid jobId, CancellationToken ct)
    {
        if (live.TryGetJobFailureDetail(jobId, out var detail)) return detail;
        await persistence.WaitForJobHandoffAsync(jobId, ct, includeSearchResults: false);
        return persistence.JobHistory is { } history ? await history.GetFailureDetailAsync(jobId, ct) : null;
    }

    /// <summary>The query and settings a download job searched with, to run as an ordinary search.</summary>
    public async Task<JobSearchDraftDto?> GetSearchDraftAsync(Guid jobId, CancellationToken ct)
    {
        JobSnapshotPayload? payload = live.GetJobPayload(jobId);
        if (payload == null)
        {
            await persistence.WaitForJobHandoffAsync(jobId, ct, includeSearchResults: false).ConfigureAwait(false);
            if (persistence.JobHistory is { } history && await history.GetJobAsync(jobId, ct).ConfigureAwait(false) is { } job)
                payload = RetainedJobPayloadCodec.Read(job);
        }
        SearchDefinition? definition = RetainedJobPayloadCodec.Definition(payload);
        if (definition == null || definition.FileQuery == null && definition.AlbumQuery == null)
            return null;
        return new(
            definition.AlbumQuery == null ? ServerSnapshotMapper.ToSongQueryDto(definition.FileQuery!) : null,
            definition.AlbumQuery == null ? null : ServerSnapshotMapper.ToAlbumQueryDto(definition.AlbumQuery),
            EffectiveSettingsMapper.ToSearchSettings(definition.ProjectionSettings.ToSettings()));
    }

    public async Task<JobDetailDto?> GetJobAsync(Guid jobId, CancellationToken cancellationToken = default)
    {
        var runtimeJob = supervisor.GetRuntimeJob<Job>(jobId);
        var liveDetail = live.GetJobDetail(jobId);
        if (liveDetail != null)
            return await WithSourceAvailabilityAsync(liveDetail, cancellationToken, runtimeJob).ConfigureAwait(false);
        await persistence.WaitForJobHandoffAsync(jobId, cancellationToken, includeSearchResults: false)
            .ConfigureAwait(false);
        if (persistence.JobHistory == null)
            return null;

        var job = await persistence.JobHistory.GetJobAsync(jobId, cancellationToken).ConfigureAwait(false);
        if (job == null)
            return null;
        int childCount = await persistence.JobHistory.GetChildCountAsync(jobId, cancellationToken).ConfigureAwait(false);
        return await WithRepeatOptionsAsync(HistoricalJobDtoMapper.ToDetail(job, childCount), cancellationToken);
    }

    public async Task<DirectoryManifestPageDto?> GetDirectoryManifestAsync(
        Guid jobId,
        int? attemptNumber,
        int afterOrdinal,
        int limit,
        CancellationToken cancellationToken = default)
    {
        if (limit < 1)
            throw new ArgumentOutOfRangeException(nameof(limit));
        if (afterOrdinal < -1 || afterOrdinal == int.MaxValue)
            throw new ArgumentOutOfRangeException(nameof(afterOrdinal));
        if (attemptNumber is < 1)
            throw new ArgumentOutOfRangeException(nameof(attemptNumber));

        var livePage = live.GetDirectoryManifest(jobId, attemptNumber, afterOrdinal, limit);
        if (livePage != null)
            return livePage;
        if (live.GetJobSummary(jobId) != null && attemptNumber == null)
            return null;
        await persistence.WaitForJobHandoffAsync(jobId, cancellationToken, includeSearchResults: false).ConfigureAwait(false);
        if (persistence.JobHistory == null)
            return null;
        var retained = await persistence.JobHistory.GetDirectoryManifestAsync(
            jobId, attemptNumber, afterOrdinal, limit, cancellationToken).ConfigureAwait(false);
        if (retained == null)
            return null;
        return new DirectoryManifestPageDto(
            retained.AttemptNumber,
            retained.DisplayRoot,
            retained.EntryCount,
            retained.TotalKnownBytes,
            retained.ChildrenMaterialized,
            retained.JobRevision,
            retained.Items.Select(item =>
            {
                var child = item.Child == null ? null : HistoricalJobDtoMapper.ReadSnapshot(item.Child, tolerateInvalidPayload: true);
                var file = child?.Payload switch
                {
                    SongJobSnapshotPayload song => ServerSnapshotMapper.ToFileDownloadStateDto(song),
                    RemoteFileJobSnapshotPayload remote => ServerSnapshotMapper.ToFileDownloadStateDto(remote.File),
                    _ => null,
                };
                return new DirectoryManifestEntryDto(
                    item.Ordinal,
                    ServerSnapshotMapper.ToPeerFileTargetDto(item.Target),
                    item.RelativeDirectoryComponents,
                    item.ChildJobId,
                    item.Child == null ? null : HistoricalJobDtoMapper.ToSummary(item.Child, child!),
                    file);
            }).ToArray(),
            retained.NextOrdinal);
    }

    private static WorkflowSummaryDto ToWorkflowSummary(PersistedWorkflowSummary workflow)
        => new(
            workflow.WorkflowId,
            workflow.Title,
            Enum.TryParse(workflow.State, ignoreCase: true, out ServerWorkflowState state)
                ? state
                : ServerWorkflowState.Completed,
            workflow.RootJobCount,
            workflow.ActiveJobCount,
            workflow.FailedJobCount,
            workflow.CompletedJobCount);

    private static void ValidateJobPageLimit(int limit)
    {
        if (limit < 1)
            throw new ArgumentOutOfRangeException(
                nameof(limit),
                "Page size must be positive.");
    }
}
