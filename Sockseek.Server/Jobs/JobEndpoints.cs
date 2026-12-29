using System.Security.Claims;
using Sockseek.Api;
using Sockseek.Server.Authentication;
using Sockseek.Server.Persistence;
using Sockseek.Server.Planning;

namespace Sockseek.Server;

internal static class JobEndpoints
{
    public static void Map(IEndpointRouteBuilder app)
    {
        app.MapGet("/api/workflows/{workflowId:guid}/snapshot", (
            Guid workflowId,
            EngineStateStore stateStore) =>
                Results.Ok(stateStore.GetWorkflowSnapshot(workflowId)))
            .WithName("getWorkflowSnapshot")
            .WithTags("Live State")
            .WithSummary("Gets one complete workflow replication snapshot and its workflow-local stream position.")
            .Produces<StateSnapshotDto>();

        app.MapGet("/api/jobs/{jobId:guid}/failure-detail", async (Guid jobId, JobReadService jobs, CancellationToken ct) =>
            await jobs.GetFailureDetailAsync(jobId, ct) is { } detail ? Results.Json(detail) : Results.NotFound())
            .WithName("getJobFailureDetail")
            .WithTags("Jobs")
            .WithSummary("Gets the technical details recorded for a job failure.")
            .Produces<string>().Produces(StatusCodes.Status404NotFound);

        app.MapGet("/api/profiles", (JobSubmissions submissions) => Results.Ok(submissions.GetProfiles()))
            .WithName("listProfiles")
            .WithTags("Profiles")
            .WithSummary("Lists configured download profiles.")
            .Produces<IReadOnlyList<ProfileSummaryDto>>();

        app.MapGet("/api/submissions/{submissionId:guid}", async (
            Guid submissionId,
            JobReadService jobs,
            CancellationToken cancellationToken) =>
        {
            var detail = await jobs.GetSubmissionAsync(submissionId, cancellationToken);
            return detail == null ? Results.NotFound() : Results.Ok(detail);
        })
            .WithName("getSubmission")
            .WithTags("Submissions")
            .WithSummary("Gets safe durable submission metadata.")
            .Produces<SubmissionDetailDto>()
            .Produces(StatusCodes.Status404NotFound)
            .Produces(StatusCodes.Status503ServiceUnavailable);

        app.MapPost("/api/jobs/delete-completed", async (
            DeleteCompletedJobsRequestDto request, JobReadService jobs, CancellationToken cancellationToken) =>
        {
            return Results.Ok(await jobs.DeleteCompletedAsync(request.Category, cancellationToken));
        })
            .WithName("deleteCompletedJobs")
            .WithTags("Jobs")
            .WithSummary("Permanently deletes completed submissions and results, preserving transfers and downloaded files.")
            .Produces<DeleteCompletedJobsResponseDto>()
            .Produces<ApiErrorDto>(400)
            .Produces(503);

        app.MapDelete("/api/submissions/{submissionId:guid}", async (
            Guid submissionId,
            JobReadService jobs,
            CancellationToken cancellationToken) =>
        {
            var result = await jobs.DeleteSubmissionAsync(submissionId, cancellationToken);
            return result switch
            {
                { RejectedSubmissionCount: > 0 } => Results.Conflict(new ApiErrorDto(
                    "The submission has jobs that have not finished.", ApiErrorCodes.SubmissionNotFinished)),
                { AffectedSubmissionCount: 0 } => Results.NotFound(),
                _ => Results.NoContent(),
            };
        })
            .WithName("deleteSubmission")
            .WithTags("Submissions")
            .WithSummary("Permanently deletes one terminal submission and its jobs.")
            .WithDescription("Downloaded files, transfers and their statistics are preserved. A submission with unfinished jobs answers 409.")
            .Produces(StatusCodes.Status204NoContent)
            .Produces(StatusCodes.Status404NotFound)
            .Produces(StatusCodes.Status409Conflict)
            .Produces(StatusCodes.Status503ServiceUnavailable);

        app.MapPost("/api/submissions/{submissionId:guid}/rerun", async (
            Guid submissionId,
            bool? extractAgain,
            JobReruns reruns,
            CancellationToken cancellationToken) =>
        {
            var submitted = await reruns.RunSubmissionAsync(submissionId, extractAgain == true, cancellationToken);
            return submitted == null
                ? Results.NotFound()
                : Results.Accepted($"/api/submissions/{submitted.Display.SubmissionId}", submitted);
        })
            .MapErrors(NotRerun)
            .WithName("rerunSubmission")
            .WithTags("Submissions")
            .WithSummary("Reruns a submission from its retained normalized command and effective settings.")
            .WithDescription("Current credentials are rebound only for retained credential slots. Current defaults and profiles do not replace the retained root settings. With extractAgain, sources are read as they are now instead of replaying the items captured at acceptance.")
            .Produces<JobSummaryDto>(StatusCodes.Status202Accepted)
            .Produces(StatusCodes.Status404NotFound)
            .Produces<ApiErrorDto>(StatusCodes.Status409Conflict)
            .Produces(StatusCodes.Status503ServiceUnavailable);

        app.MapPost("/api/jobs/{jobId:guid}/rerun", async (
            Guid jobId,
            bool? extractAgain,
            JobRerunDraftDto? edited,
            JobReruns reruns,
            ClaimsPrincipal user,
            CancellationToken cancellationToken) =>
        {
            edited = await KeepHiddenAsync(user, jobId, edited, reruns, cancellationToken);
            var submitted = await reruns.RunAsync(jobId, edited, extractAgain == true, cancellationToken);
            return submitted == null
                ? Results.NotFound()
                : Results.Accepted($"/api/jobs/{submitted.JobId}", submitted);
        })
            .MapErrors(NotRerun)
            .WithName("rerunJob")
            .WithTags("Job Submission")
            .WithSummary("Runs one accepted job again using its saved command and settings.")
            .WithDescription("A child runs independently of its siblings. The run a wishlist shows for a song or album is run again by the wishlist, which then shows the new one. Give the job's rerun draft, changed, to run that instead: a wishlist's song or album is changed to it.")
            .Produces<JobSummaryDto>(StatusCodes.Status202Accepted)
            .Produces<ApiErrorDto>(StatusCodes.Status400BadRequest)
            .Produces(StatusCodes.Status404NotFound)
            .Produces<ApiErrorDto>(StatusCodes.Status409Conflict)
            .Produces(StatusCodes.Status503ServiceUnavailable);

        app.MapPost("/api/jobs/{jobId:guid}/wrong-download", async (
            Guid jobId, WrongDownloadRequestDto? request, JobReruns reruns, ClaimsPrincipal user, CancellationToken cancellationToken) =>
        {
            try
            {
                request = (request ?? new()) with { Edited = await KeepHiddenAsync(user, jobId, request?.Edited, reruns, cancellationToken) };
                return await reruns.ReplaceWrongAsync(jobId, request, cancellationToken) is { } response
                    ? Results.Accepted(response.Job is { } rerun ? $"/api/jobs/{rerun.JobId}" : null, response) : Results.NotFound();
            }
            catch (InvalidOperationException exception)
            {
                return Results.Conflict(new ApiErrorDto(exception.Message, ApiErrorCodes.NotAFinishedDownload));
            }
        })
            .WithName("reportWrongDownload")
            .WithTags("Job Submission")
            .WithSummary("Searches again for an automatic song or album download that fetched the wrong thing, or gives it up.")
            .WithDescription("The download no longer counts as downloaded. The peer it came from is excluded for the new search, and for later checks when the job is a wishlist's song or album. Downloaded files are deleted only on request. With searchAgain off nothing is searched, and a wishlist no longer wants the song or album. A download picked by hand has nothing to search again.")
            .Produces<WrongDownloadResponseDto>(StatusCodes.Status202Accepted)
            .Produces<ApiErrorDto>(StatusCodes.Status400BadRequest)
            .Produces(StatusCodes.Status404NotFound)
            .Produces<ApiErrorDto>(StatusCodes.Status409Conflict)
            .Produces(StatusCodes.Status503ServiceUnavailable);

        app.MapGet("/api/jobs/{jobId:guid}/search-draft", async (Guid jobId, JobReadService jobs, CancellationToken ct) =>
            await jobs.GetSearchDraftAsync(jobId, ct) is { } draft ? Results.Ok(draft) : Results.NotFound())
            .WithName("getJobSearchDraft")
            .WithTags("Jobs")
            .WithSummary("Reads the query and search settings a download job ran with, to submit as a search.")
            .WithDescription("Not found when the job never searched.")
            .Produces<JobSearchDraftDto>()
            .Produces(StatusCodes.Status404NotFound)
            .Produces(StatusCodes.Status503ServiceUnavailable);

        app.MapGet("/api/jobs/{jobId:guid}/rerun-draft", async (
            Guid jobId, JobReruns reruns, CancellationToken cancellationToken) =>
        {
            return await reruns.ReadDraftAsync(jobId, cancellationToken) is { } draft
                ? Results.Ok(draft) : Results.NotFound();
        })
            .WithName("getJobRerunDraft")
            .WithTags("Job Submission")
            .WithSummary("Reads one accepted job's request back as a draft to change and submit again.")
            .WithDescription("Settings are given as selected profiles plus the difference from what they resolve to now. For the run of a wishlist item they are those of the item, without the wishlist's. Edits made to individual items during review are not included.")
            .Produces<JobRerunDraftDto>()
            .Produces<ApiErrorDto>(StatusCodes.Status400BadRequest)
            .Produces(StatusCodes.Status404NotFound)
            .Produces(StatusCodes.Status503ServiceUnavailable);

        app.MapPost("/api/jobs/{jobId:guid}/retry-directory", async (Guid jobId, Guid? memberJobId,
            JobSubmissions submissions, CancellationToken ct) =>
        {
            try
            {
                var job = await submissions.RetryDirectoryAsync(jobId, memberJobId, null, null, ct);
                return job == null ? Results.NotFound() : Results.Accepted($"/api/jobs/{job.JobId}", job);
            }
            catch (InvalidOperationException ex)
            {
                return Results.Conflict(new ApiErrorDto(ex.Message, ApiErrorCodes.DirectoryNotRetryable));
            }
        }).WithName("retryJobDirectory").WithTags("Jobs").WithSummary("Retries missing members of one retained peer selection.")
            .Produces<JobSummaryDto>(StatusCodes.Status202Accepted).Produces(StatusCodes.Status404NotFound).Produces<ApiErrorDto>(StatusCodes.Status409Conflict);

        app.MapGet("/api/jobs", async (
            JobReadService jobs,
            JobLifecycleState? lifecycleState,
            JobTerminalOutcome? terminalOutcome,
            ServerJobKind? kind,
            Guid? workflowId,
            Guid? parentJobId,
            Guid? submissionId,
            bool? includeAll,
            bool? newestFirst,
            bool? excludeExtractResults,
            [Microsoft.AspNetCore.Mvc.FromQuery] ServerJobKind[]? excludeKinds,
            string? cursor,
            int? limit,
            CancellationToken cancellationToken) =>
        {
            var page = await jobs.GetJobsAsync(
                new JobQuery(
                    lifecycleState,
                    terminalOutcome,
                    kind,
                    workflowId,
                    includeAll ?? false,
                    parentJobId,
                    submissionId,
                        newestFirst ?? false,
                    excludeExtractResults ?? false,
                    excludeKinds),
                cursor,
                limit ?? ServerProtocol.DefaultJobPageSize,
                cancellationToken);
            return Results.Ok(new PageDto<JobSummaryDto>(page.Items, page.NextCursor));
        })
            .WithName("listJobs")
            .WithTags("Jobs")
            .WithSummary("Lists known jobs.")
            .WithDescription("Lists the jobs that belong to no other job, oldest first. parentJobId lists the direct children of one job instead, and includeAll=true every job.")
            .Produces<PageDto<JobSummaryDto>>()
            .Produces(StatusCodes.Status400BadRequest)
            .Produces(StatusCodes.Status503ServiceUnavailable);

        app.MapPost("/api/jobs/snapshot", async (
            JobListScopeDto scope, JobReadService jobs, ServerEventBroadcaster events, CancellationToken cancellationToken) =>
        {
            return Results.Ok(await jobs.GetJobListSnapshotAsync(scope, events, cancellationToken));
        })
            .WithName("getJobListSnapshot")
            .WithTags("Jobs")
            .WithSummary("Gets the same displayed job-list snapshot used by live observations.")
            .Produces<JobListUpdateDto>();

        app.MapPost("/api/jobs/lookup", async (
            JobLookupRequestDto request, JobReadService jobs, CancellationToken cancellationToken) =>
        {
            return Results.Ok(await jobs.LookupJobsAsync(request, cancellationToken));
        })
            .WithName("lookUpJobs")
            .WithTags("Jobs")
            .WithSummary("Reads current live or retained job summaries by ID.")
            .WithDescription("Returns found IDs once in request order; missing IDs are omitted. Does not hydrate job details or count children.")
            .Produces<IReadOnlyList<JobSummaryDto>>()
            .Produces<ApiErrorDto>(StatusCodes.Status400BadRequest);

        app.MapGet("/api/jobs/{jobId:guid}", async (Guid jobId, bool? waitForCompletion, JobReadService jobs,
            IHostApplicationLifetime lifetime, CancellationToken cancellationToken) =>
        {
            if (waitForCompletion == true)
                await jobs.WaitUntilSettledAsync(jobId, TimeSpan.FromSeconds(30), lifetime.ApplicationStopping, cancellationToken);
            var detail = await jobs.GetJobAsync(jobId, cancellationToken);
            return detail != null ? Results.Ok(detail) : Results.NotFound();
        })
            .WithName("getJob")
            .ForKeys(ApiKeyScope.Manual)
            .WithTags("Jobs")
            .WithSummary("Gets a job snapshot by id.")
            .WithDescription("With waitForCompletion=true, answers once the job has ended or awaits a selection, or after 30 seconds with the state it is in; ask again to keep waiting. An Extract job ends when its source has been read: wait for its resultJobId to follow the downloads.")
            .Produces<JobDetailDto>()
            .Produces(StatusCodes.Status404NotFound);

        app.MapGet("/api/jobs/{jobId:guid}/directory-files", async (
            Guid jobId, int? attemptNumber, int? afterOrdinal, int? limit,
            JobReadService jobs, CancellationToken cancellationToken) =>
        {
            var page = await jobs.GetDirectoryManifestAsync(
                jobId, attemptNumber, afterOrdinal ?? -1, limit ?? ServerProtocol.DefaultPageSize, cancellationToken);
            return page == null ? Results.NotFound() : Results.Ok(page);
        })
            .WithName("listJobDirectoryFiles")
            .WithTags("Jobs")
            .WithSummary("Pages exact files in the accepted attempt of an album or remote-directory job.")
            .Produces<DirectoryManifestPageDto>()
            .Produces(StatusCodes.Status404NotFound);

        app.MapGet("/api/workflows/{workflowId:guid}/jobs/display/{displayId:int}", async (
            Guid workflowId, int displayId, JobReadService jobs, CancellationToken cancellationToken) =>
        {
            var detail = await jobs.GetJobByDisplayIdAsync(workflowId, displayId, cancellationToken);
            return detail != null ? Results.Ok(detail) : Results.NotFound();
        })
            .WithName("getWorkflowJobByDisplayId")
            .WithTags("Workflows")
            .WithSummary("Gets a job snapshot by workflow and display id.")
            .Produces<JobDetailDto>()
            .Produces(StatusCodes.Status404NotFound);

        app.MapPost("/api/jobs/{jobId:guid}/downloads", async (
            Guid jobId, JobResultSelectionDto request, EngineSupervisor supervisor, CancellationToken ct) =>
        {
            var summaries = await supervisor.StartDownloadsAsync(jobId, request, ct);
            return summaries != null ? Results.Accepted($"/api/jobs/{jobId}", summaries) : Results.NotFound();
        })
            .WithName("downloadJobResults")
            .ForKeys(ApiKeyScope.Manual)
            .WithTags("Jobs")
            .WithSummary("Starts new downloads from files or a folder among a job's results.")
            .WithDescription("The new jobs join the source job's workflow and take their settings from the request options. A search keeps its results; an automatic download drops them when it ends. To answer a job that is awaiting a selection, post to its selection instead.")
            .Produces<IReadOnlyList<JobSummaryDto>>(StatusCodes.Status202Accepted)
            .Produces<ApiErrorDto>(StatusCodes.Status400BadRequest)
            .Produces<ApiErrorDto>(StatusCodes.Status404NotFound);

        app.MapPost("/api/jobs/{jobId:guid}/selection", async (
            Guid jobId, JobResultSelectionDto request, EngineSupervisor supervisor, CancellationToken ct) =>
        {
            try
            {
                var summaries = await supervisor.ResumeSelectionAsync(jobId, request, ct);
                return summaries != null ? Results.Accepted($"/api/jobs/{jobId}", summaries) : Results.NotFound();
            }
            catch (SelectionNotAcceptedException exception)
            {
                return Results.Conflict(new ApiErrorDto(exception.Message, ApiErrorCodes.SelectionNotAccepted));
            }
        })
            .WithName("selectJobResult")
            .WithTags("Jobs")
            .WithSummary("Answers a job that is awaiting a selection with the chosen files or folder.")
            .WithDescription("A job submitted with DownloadBehavior.Manual waits at AwaitingSelection. The same job resumes with this choice; a song takes one file, a song group several, an album or album group one folder.")
            .Produces<IReadOnlyList<JobSummaryDto>>(StatusCodes.Status202Accepted)
            .Produces<ApiErrorDto>(StatusCodes.Status400BadRequest)
            .Produces<ApiErrorDto>(StatusCodes.Status404NotFound)
            .Produces<ApiErrorDto>(StatusCodes.Status409Conflict);

        // An action the job is not in the state for: 409 when the job exists, 404 otherwise.
        static async Task<IResult> RefuseAsync(Guid jobId, JobReadService jobs, ApiErrorDto error, CancellationToken ct)
            => (await jobs.LookupJobsAsync(new JobLookupRequestDto([jobId]), ct)).Count == 0
                ? Results.NotFound() : Results.Conflict(error);

        app.MapPost("/api/jobs/{jobId:guid}/selection/complete", async (
            Guid jobId, EngineSupervisor supervisor, JobReadService jobs, CancellationToken ct) =>
        {
            return await supervisor.CompleteManualSelectionAsync(jobId)
                ? Results.Accepted($"/api/jobs/{jobId}")
                : await RefuseAsync(jobId, jobs, new("The job is not awaiting a selection.", ApiErrorCodes.SelectionNotAccepted), ct);
        })
            .WithName("completeJobSelection")
            .WithTags("Jobs")
            .WithSummary("Ends a job's awaited selection without choosing anything more.")
            .Produces(StatusCodes.Status202Accepted)
            .Produces<ApiErrorDto>(StatusCodes.Status404NotFound)
            .Produces<ApiErrorDto>(StatusCodes.Status409Conflict);

        app.MapPost("/api/jobs/{jobId:guid}/selection/skip", async (
            Guid jobId, EngineSupervisor supervisor, JobReadService jobs, CancellationToken ct) =>
        {
            return await supervisor.SkipManualSelectionAsync(jobId)
                ? Results.Accepted($"/api/jobs/{jobId}")
                : await RefuseAsync(jobId, jobs, new("The job is not awaiting a selection.", ApiErrorCodes.SelectionNotAccepted), ct);
        })
            .WithName("skipJobSelection")
            .WithTags("Jobs")
            .WithSummary("Skips a job that is awaiting a selection, recording that the user chose to.")
            .Produces(StatusCodes.Status202Accepted)
            .Produces<ApiErrorDto>(StatusCodes.Status404NotFound)
            .Produces<ApiErrorDto>(StatusCodes.Status409Conflict);

        app.MapPost("/api/jobs/{jobId:guid}/cancel", async (
            Guid jobId, EngineSupervisor supervisor, JobReadService jobs, CancellationToken ct) =>
        {
            return supervisor.CancelJob(jobId)
                ? Results.Accepted($"/api/jobs/{jobId}")
                : await RefuseAsync(jobId, jobs, new("The job is not cancellable.", ApiErrorCodes.JobNotCancellable), ct);
        })
            .WithName("cancelJob")
            .ForKeys(ApiKeyScope.Manual)
            .WithTags("Jobs")
            .WithSummary("Cancels a job.")
            .WithDescription("A job that exists but has finished, or cannot be cancelled yet, answers 409; its canCancel field says so beforehand.")
            .Produces(StatusCodes.Status202Accepted)
            .Produces<ApiErrorDto>(StatusCodes.Status404NotFound)
            .Produces<ApiErrorDto>(StatusCodes.Status409Conflict);

        app.MapPost("/api/jobs/cancel-all", (EngineSupervisor supervisor) =>
        {
            int cancelled = supervisor.CancelAllJobs();
            return Results.Accepted(
                "/api/jobs",
                new CancelJobsResponseDto(cancelled));
        })
            .WithName("cancelAllJobs")
            .WithTags("Jobs")
            .WithSummary("Cancels all currently cancellable daemon jobs.")
            .WithDescription("The daemon remains running and can accept later submissions.")
            .Produces<CancelJobsResponseDto>(StatusCodes.Status202Accepted);

        app.MapPost("/api/jobs/{jobId:guid}/next-candidate", async (
            Guid jobId, EngineSupervisor supervisor, JobReadService jobs, CancellationToken ct) =>
        {
            return supervisor.TryNextCandidate(jobId)
                ? Results.Accepted($"/api/jobs/{jobId}")
                : await RefuseAsync(jobId, jobs, new("The job is not downloading a candidate it could leave.", ApiErrorCodes.NoCandidateToLeave), ct);
        })
            .WithName("tryNextJobCandidate")
            .WithTags("Jobs")
            .WithSummary("Tries the next candidate for an active job download.")
            .WithDescription("Gives up on the source a song or album is downloading from and uses the next one. Without another source the job ends. canTryNext says whether there is one.")
            .Produces(StatusCodes.Status202Accepted)
            .Produces(StatusCodes.Status404NotFound)
            .Produces(StatusCodes.Status409Conflict);

        app.MapPost("/api/jobs", async (JobRequestDto request, JobSubmissions submissions,
            SubmissionCommitCoordinator commits, CancellationToken ct) =>
        {
            try
            {
                if (request?.Job is null) throw new ArgumentException("A job is required.");
                JobSummaryDto summary;
                if (request.IdempotencyKey is { } key)
                {
                    string fingerprint = SubmissionFingerprint.Create("job", request with
                        { IdempotencyKey = null, Options = SubmissionFingerprint.Options(request.Options) });
                    summary = await commits.ExecuteAsync(key, fingerprint, operation =>
                        submissions.SubmitJobAsync(request.Job, request.Options, operation, (key, fingerprint)), ct);
                }
                else summary = await submissions.SubmitJobAsync(request.Job, request.Options, ct);
                return Results.Accepted($"/api/jobs/{summary.JobId}", summary);
            }
            catch (IdempotencyConflictException)
            {
                return Results.Conflict(new ApiErrorDto(
                    "The idempotency key was already used for a different request.", ApiErrorCodes.IdempotencyConflict));
            }
            catch (InputArtifactUnavailableException ex)
            {
                return Results.Json(
                    new ApiErrorDto(ex.Message, ApiErrorCodes.ArtifactUnavailable),
                    statusCode: StatusCodes.Status503ServiceUnavailable);
            }
        })
            .WithName("submitJob")
            .ForKeys(ApiKeyScope.Manual)
            .WithTags("Jobs")
            .WithSummary("Submits a job.")
            .WithDescription("The draft's kind selects what runs: an import, a search, a download, a list of further drafts, or an exact peer file or directory. Download kinds accept DownloadBehavior.Manual to pause at AwaitingSelection. To review an import before it runs, create a job preview from the same request.")
            .Produces<JobSummaryDto>(StatusCodes.Status202Accepted)
            .Produces<ApiErrorDto>(StatusCodes.Status409Conflict)
            .Produces<ApiErrorDto>(StatusCodes.Status400BadRequest)
            .Produces<ApiErrorDto>(StatusCodes.Status503ServiceUnavailable);

        app.MapPost("/api/jobs/effective-settings", async (
            JobRequestDto request,
            JobSubmissions submissions,
            JobPreviewCoordinator previews,
            CancellationToken ct) =>
        {
            try
            {
                JobDraftDto resolved = await previews.ResolveArtifactDraftForSettingsAsync(
                    request.Job, ct).ConfigureAwait(false);
                return Results.Ok(submissions.ResolveEffectiveSettings(request with { Job = resolved }));
            }
            catch (InputArtifactUnavailableException ex)
            {
                return Results.Json(
                    new ApiErrorDto(ex.Message, ApiErrorCodes.ArtifactUnavailable),
                    statusCode: StatusCodes.Status503ServiceUnavailable);
            }
        })
            .WithName("resolveJobSettings")
            .WithTags("Job Submission")
            .WithSummary("Resolves the effective settings for a job draft without submitting it.")
            .WithDescription("Uses the same typed settings composer as direct Start. An extract or generic-search draft may omit its not-yet-entered input for provisional settings; actual submission still validates it. Secret and command values are redacted; matched profiles and safe per-field provenance are returned for Review and diagnostics.")
            .Produces<ResolveEffectiveSettingsResponseDto>()
            .Produces<ApiErrorDto>(StatusCodes.Status400BadRequest)
            .Produces<ApiErrorDto>(StatusCodes.Status503ServiceUnavailable);

        app.MapGet("/api/workflows/{workflowId:guid}", async (
            Guid workflowId, JobReadService jobs, CancellationToken cancellationToken) =>
        {
            var workflow = await jobs.GetWorkflowAsync(workflowId, cancellationToken);
            return workflow != null ? Results.Ok(workflow) : Results.NotFound();
        })
            .WithName("getWorkflow")
            .WithTags("Workflows")
            .WithSummary("Gets a workflow snapshot by id.")
            .WithDescription("Use the cursor-paged jobs collection to list workflow roots or descendants.")
            .Produces<WorkflowDetailDto>()
            .Produces(StatusCodes.Status404NotFound);

        app.MapPost("/api/workflows/{workflowId:guid}/cancel", (Guid workflowId, EngineSupervisor supervisor) =>
        {
            int cancelled = supervisor.CancelWorkflow(workflowId);
            return cancelled > 0
                ? Results.Accepted($"/api/workflows/{workflowId}", new CancelJobsResponseDto(cancelled))
                : Results.NotFound();
        })
            .WithName("cancelWorkflow")
            .WithTags("Workflows")
            .WithSummary("Cancels cancellable jobs in a workflow.")
            .Produces<CancelJobsResponseDto>(StatusCodes.Status202Accepted)
            .Produces(StatusCodes.Status404NotFound);
    }

    // An edited run of a wishlist item is saved over what the item asks for.
    private static async Task<JobRerunDraftDto?> KeepHiddenAsync(ClaimsPrincipal user, Guid jobId, JobRerunDraftDto? edited,
        JobReruns reruns, CancellationToken ct)
        => edited is null || await reruns.ReadItemDraftAsync(jobId, ct) is not { } stored ? edited
            : edited with { DownloadSettings = ApiKeyScopes.KeepHidden(user, edited.DownloadSettings, stored.DownloadSettings) };

    // The daemon's state refuses it, not the request: a wishlist runs its items itself.
    private static IResult? NotRerun(Exception exception)
        => exception is InvalidOperationException ? Results.Conflict(new ApiErrorDto(exception.Message, ApiErrorCodes.JobNotRerun)) : null;
}
