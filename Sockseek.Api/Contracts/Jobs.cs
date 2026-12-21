using System.Text.Json.Serialization;

namespace Sockseek.Api;

/// <summary>
/// Displayed job facts/file progress and direct counts for the open root. The first
/// frame replaces the scope's rows; later frames are revision-ordered deltas.
/// Retained revisions in a fresh scope need not exceed a prior live generation.
/// SourceJobAvailable is present on the first frame and when source availability
/// changes; SourceJobId identifies the source to which it applies.
/// </summary>
public sealed record JobObservationUpdateDto(
    StateDeltaDto State,
    int? ChildCount = null,
    int? RetrievalChildCount = null,
    bool? SourceJobAvailable = null,
    Guid? SourceJobId = null);

/// <summary>
/// Displayed prefix of one job query. Increasing Limit expands the fetched extent;
/// each observation begins with authoritative membership and rows, including on reconnect.
/// </summary>
public sealed record JobListScopeDto(JobQuery Query, int Limit = ServerProtocol.DefaultJobPageSize);

/// <summary>
/// Initial WindowJobIds replaces the scope, regardless of revisions in an old scope.
/// Later frames patch rows or remove actual scope exits; runtime retirement is invisible.
/// NextCursor follows the current window boundary. Membership changes can move that boundary.
/// With ExcludeExtractResults, LinkedResults carries the summary of each displayed
/// extraction's result job the first time that result is linked in this scope.
/// Observe active results through their own job subscription for later changes.
/// </summary>
public sealed record JobListUpdateDto(
    IReadOnlyList<JobDeltaDto> Jobs,
    IReadOnlyList<Guid> RemovedJobIds,
    string? NextCursor,
    IReadOnlyList<Guid>? WindowJobIds = null,
    IReadOnlyList<JobSummaryDto>? LinkedResults = null);

/// <summary>Fields that identify and label a job and normally remain stable.</summary>
public sealed record JobDisplayFieldsDto(
    int DisplayId,
    Guid WorkflowId,
    ServerJobKind Kind,
    string? ItemName,
    string? QueryText,
    IReadOnlyList<AppliedProfileDto> AppliedProfiles,
    ServerPrintOption PrintOption,
    Guid? SubmissionId,
    ServerJobRole Role,
    DateTimeOffset? CreatedAtUtc,
    SearchDefaultProjectionKind? SearchDefaultProjection = null,
    bool? SearchGroupResults = null,
    string? SourceDetail = null,
    // The job reads an artist's releases, or is the list of them.
    bool SourceArtist = false);

/// <summary>
/// A cohesive replacement for job lifecycle state. Nullable failure and timing fields
/// are cleared by sending this component with those fields set to null.
/// </summary>
public sealed record JobLifecycleFieldsDto(
    JobLifecycleState LifecycleState,
    JobActivityPhase ActivityPhase,
    DateTimeOffset? ActivityUntilUtc,
    JobTerminalOutcome TerminalOutcome,
    JobSkipReason SkipReason,
    JobFailureReason? FailureReason,
    string? FailureMessage,
    bool HasFailureDetail,
    JobCancellationSource CancellationSource,
    bool CanCancel);

/// <summary>A cohesive replacement for current discovery counters.</summary>
public sealed record JobDiscoveryFieldsDto(
    int? RawResultCount,
    int? LockedFileCount,
    int? PublicFileCount = null,
    int? ObservedPeerCount = null,
    // Retention removed this search's stored results; its counts remain.
    bool ResultsRemoved = false);

/// <summary>A cohesive replacement for job graph and provenance relationships.</summary>
public sealed record JobRelationshipFieldsDto(
    Guid? ParentJobId,
    Guid? ResultJobId,
    Guid? SourceJobId);

/// <summary>One complete job summary used by HTTP reads and live snapshots.</summary>
public sealed record JobSummaryDto(
    Guid JobId,
    long Revision,
    JobDisplayFieldsDto Display,
    JobLifecycleFieldsDto Lifecycle,
    JobDiscoveryFieldsDto Discovery,
    JobRelationshipFieldsDto Relationships,
    JobSummaryStatsDto? Stats = null);

/// <summary>
/// A new job uses Added. Existing jobs replace only the supplied cohesive components.
/// Revision is the resulting entity revision.
/// </summary>
public sealed record JobDeltaDto(
    Guid JobId,
    long Revision,
    JobSummaryDto? Added = null,
    JobDisplayFieldsDto? Display = null,
    JobLifecycleFieldsDto? Lifecycle = null,
    JobDiscoveryFieldsDto? Discovery = null,
    JobRelationshipFieldsDto? Relationships = null,
    JobSummaryStatsDto? Stats = null);

/// <summary>A complete small workflow row with an API-owned aggregate revision.</summary>
public sealed record WorkflowStateDto(
    long Revision,
    WorkflowSummaryDto Summary);

public static class ServerFailureReasonDisplay
{
    public static string Label(JobFailureReason? reason)
        => reason switch
        {
            null or JobFailureReason.None => "",
            JobFailureReason.InvalidSearchString => "Invalid search string",
            JobFailureReason.OutOfDownloadRetries => "Out of download retries",
            JobFailureReason.AllDownloadsFailed => "All downloads failed",
            JobFailureReason.DownloadFailed => "Download failed",
            JobFailureReason.ExtractionFailed => "Extraction failed",
            JobFailureReason.Cancelled => "Cancelled",
            JobFailureReason.ChildJobsFailed => "Child jobs failed",
            JobFailureReason.NoSearchResults => "No search results",
            JobFailureReason.NoMatchingResults => "No matching results",
            JobFailureReason.Other => "Unknown error",
            _ => "",
        };

    public static string FailedLabel(JobFailureReason? reason)
    {
        var label = Label(reason);
        return label.Length > 0 ? $"failed [{label}]" : "failed";
    }
}

/// <summary>
/// Runtime job kind returned by job and workflow endpoints.
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter<ServerJobKind>))]
public enum ServerJobKind
{
    /// <summary>Input extraction job.</summary>
    Extract,
    /// <summary>Search job. Track and album searches share this runtime kind.</summary>
    Search,
    /// <summary>Single-file download job.</summary>
    Song,
    /// <summary>Folder or album download job.</summary>
    Album,
    /// <summary>Grouped track search job.</summary>
    SongGroups,
    /// <summary>Grouped album search job.</summary>
    AlbumGroups,
    /// <summary>Container job that owns child jobs.</summary>
    JobList,
    /// <summary>Folder-browse job used to fully load a search result folder.</summary>
    RetrieveFolder,
    /// <summary>Ordinary exact peer-file download job.</summary>
    RemoteFile,
    /// <summary>Ordinary peer-directory download job.</summary>
    RemoteDirectory,
    /// <summary>Fallback kind for unknown or unmapped core jobs.</summary>
    Generic,
}

/// <summary>Stable semantic role within one accepted submission.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<ServerJobRole>))]
public enum ServerJobRole
{
    UserRoot,
    SemanticResult,
    Orchestration,
    ExecutionChild,
}

/// <summary>High-level runtime lifecycle returned by job, workflow, and live-state DTOs.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<JobLifecycleState>))]
public enum JobLifecycleState
{
    Pending = 0,
    Running = 1,
    AwaitingSelection = 2,
    Terminal = 3,
}

/// <summary>Current runtime activity for non-terminal jobs.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<JobActivityPhase>))]
public enum JobActivityPhase
{
    None = 0,
    WaitingForSearchConcurrency = 1,
    SearchRateLimited = 2,
    Searching = 3,
    ProcessingSearchResults = 4,
    Extracting = 5,
    Downloading = 6,
    RetrievingFolder = 7,
    RunningChildren = 8,
    Organizing = 9,
    RunningOnComplete = 10,
    RunningFallback = 11,
    SearchingFallback = 12,
    DownloadingFallback = 13,
    ProcessingFallback = 14,
    /// <summary>Nobody answered; searching again with wildcards, to get past phrases the server blocks.</summary>
    SearchingWildcards = 15,
}

/// <summary>Terminal result for completed jobs.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<JobTerminalOutcome>))]
public enum JobTerminalOutcome
{
    None = 0,
    Succeeded = 1,
    Failed = 2,
    Skipped = 3,
    Cancelled = 4,
    PartialSuccess = 5,
}

/// <summary>Reason a terminal job was skipped.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<JobSkipReason>))]
public enum JobSkipReason
{
    None = 0,
    AlreadyExists = 1,
    NotFoundLastTime = 2,
    Manual = 3,
    Filtered = 4,
}

/// <summary>
/// Source of a terminal cancellation outcome. This is job-level provenance, not every
/// lower-level cancellation token used by a download attempt.
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter<JobCancellationSource>))]
public enum JobCancellationSource
{
    /// <summary>The job is not cancelled, or the source was not assigned.</summary>
    None = 0,
    /// <summary>The user explicitly cancelled this single job.</summary>
    UserRequestedJob = 1,
    /// <summary>The job was cancelled because its parent job was cancelled.</summary>
    ParentJob = 2,
    /// <summary>The user cancelled the workflow that owns this job.</summary>
    UserRequestedWorkflow = 3,
    /// <summary>The user requested global cancellation of all engine jobs.</summary>
    UserRequestedAllJobs = 4,
    /// <summary>
    /// The engine cancelled the job internally, for example because an engine-owned
    /// timeout/watchdog caused a terminal cancellation.
    /// </summary>
    InternalEngine = 5,
}

/// <summary>
/// Aggregate workflow state returned by workflow endpoints.
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter<ServerWorkflowState>))]
public enum ServerWorkflowState
{
    /// <summary>At least one workflow job is still active.</summary>
    Active,
    /// <summary>Workflow has finished and at least one job failed.</summary>
    Failed,
    /// <summary>Workflow has finished without failures.</summary>
    Completed,
}

/// <summary>
/// Stable failure reason returned by job and live-state DTOs.
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter<JobFailureReason>))]
public enum JobFailureReason
{
    /// <summary>No failure reason.</summary>
    None = 0,
    /// <summary>The job could not form a valid search string.</summary>
    InvalidSearchString = 1,
    /// <summary>Automatic source selection reached its retry limit with sources left untried.</summary>
    OutOfDownloadRetries = 2,
    /// <summary>Automatic source selection tried every source, and each failed.</summary>
    AllDownloadsFailed = 4,
    /// <summary>Failure did not match a more specific reason.</summary>
    Other = 5,
    /// <summary>Input extraction failed.</summary>
    ExtractionFailed = 6,
    /// <summary>Job was cancelled.</summary>
    Cancelled = 7,
    /// <summary>One or more child jobs failed and no child completed successfully.</summary>
    ChildJobsFailed = 8,
    /// <summary>The Soulseek search returned no results.</summary>
    NoSearchResults = 9,
    /// <summary>Soulseek returned results, but none matched the requested filters or projection.</summary>
    NoMatchingResults = 10,
    /// <summary>The daemon stopped before the job finished.</summary>
    Interrupted = 11,
    /// <summary>The download of a fixed file or folder failed.</summary>
    DownloadFailed = 12,
}

/// <summary>How many jobs a cancel request reached.</summary>
public sealed record CancelJobsResponseDto(
    int Cancelled);

/// <summary>Kind-specific counts for list-row presentation; unavailable or inapplicable values are null.</summary>
public sealed record JobSummaryStatsDto(
    int? MemberCount = null,
    int? CompletedMemberCount = null,
    int? FailedMemberCount = null,
    int? CandidateCount = null,
    int? FolderCount = null,
    int? FileCount = null,
    long? KnownBytes = null,
    int? NewFilesFoundCount = null,
    double? ProgressPercent = null,
    int? SkippedMemberCount = null,
    int? DownloadedMemberCount = null,
    int? ReusedMemberCount = null);

/// <summary>
/// Fixed-size selected-job snapshot. Direct children are listed through the jobs collection.
/// SourceJobAvailable indicates whether its source is still present.
/// </summary>
public sealed record JobDetailDto(
    JobSummaryDto Summary,
    JobPayloadDto? Payload,
    int ChildCount,
    bool SourceJobAvailable = false,
    JobRepeatOptionsDto? RepeatOptions = null);

/// <summary>
/// Workflow list item summarizing related jobs submitted under one workflow id.
/// </summary>
public sealed record WorkflowSummaryDto(
    Guid WorkflowId,
    string Title,
    ServerWorkflowState State,
    int RootJobCount,
    int ActiveJobCount,
    int FailedJobCount,
    int CompletedJobCount);

/// <summary>
/// Fixed-size workflow detail. Jobs are listed through the jobs collection.
/// </summary>
public sealed record WorkflowDetailDto(
    WorkflowSummaryDto Summary);

/// <summary>
/// Query parameters for listing jobs.
/// </summary>
/// <param name="IncludeAll">
/// When true, includes every matching job as a flat list. Default lists return only execution roots where ParentJobId is null.
/// </param>
/// <param name="NewestFirst">Return newest display IDs first; continuation cursors are bound to the selected direction.</param>
/// <param name="ExcludeExtractResults">Exclude generated jobs represented by their extraction source, before paging.</param>
/// <param name="ExcludeKinds">Omit these job kinds before paging, including live updates.</param>
public sealed record JobQuery(
    JobLifecycleState? LifecycleState,
    JobTerminalOutcome? TerminalOutcome,
    ServerJobKind? Kind,
    Guid? WorkflowId,
    bool IncludeAll,
    Guid? ParentJobId = null,
    Guid? SubmissionId = null,
    bool NewestFirst = false,
    bool ExcludeExtractResults = false,
    IReadOnlyList<ServerJobKind>? ExcludeKinds = null);

/// <summary>Read compact summaries for linked jobs without hydrating their full details.</summary>
public sealed record JobLookupRequestDto(IReadOnlyList<Guid> JobIds);

/// <param name="CanRunAgain">The job can be run again from its saved command.</param>
/// <param name="CanExtractAgain">
/// Running it again can also read its source afresh, which may give different
/// items. False when there is no source to read, or it was an uploaded file.
/// </param>
/// <param name="CanEditAgain">The job's request can be read back as a draft to change and submit again.</param>
public sealed record JobRepeatOptionsDto(bool CanRunAgain, int MissingFiles, Guid? RetryTransferId = null,
    bool CanExtractAgain = false, bool CanEditAgain = false);

/// <summary>
/// What was asked for when a job was submitted, in the form a new submission
/// takes. Edits made to individual items during review are not part of it.
/// </summary>
/// <param name="ProfileNames">Profiles that were selected for the job and still exist.</param>
/// <param name="DownloadSettings">Where the job's settings differ from what those profiles give now.</param>
public sealed record JobRerunDraftDto(
    JobDraftDto Job,
    IReadOnlyList<string> ProfileNames,
    DownloadSettingsPatchDto? DownloadSettings = null);

/// <summary>
/// What a download job searched for, to run as an ordinary search and look at
/// the results it had to choose from. Exactly one query is set.
/// </summary>
/// <param name="SearchSettings">The settings the job searched with, complete.</param>
public sealed record JobSearchDraftDto(
    SongQueryDto? SongQuery,
    AlbumQueryDto? AlbumQuery,
    SearchSettingsPatchDto SearchSettings);
