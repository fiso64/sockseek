using Sockseek.Api;

namespace Sockseek.Cli;

internal interface ICliBackend
{
    event Action<DaemonClientUpdate>? StateUpdated;
    event Action<ActivityEventDto>? ActivityReceived;
    event Action<StateSnapshotDto>? LiveSnapshotApplied;

    DaemonClientStore ClientStore { get; }

    Task<JobSummaryDto> SubmitJobAsync(JobDraftDto job, SubmissionOptionsDto? options = null, CancellationToken ct = default);
    Task SubscribeAllAsync(CancellationToken ct = default);
    Task SubscribeWorkflowAsync(Guid workflowId, CancellationToken ct = default);
    Task<IReadOnlyList<JobSummaryDto>> GetJobsAsync(JobQuery query, CancellationToken ct = default);
    Task<JobDetailDto?> GetJobDetailAsync(Guid jobId, CancellationToken ct = default);
    Task<JobDetailDto?> GetJobDetailByDisplayIdAsync(int displayId, Guid? workflowId = null, CancellationToken ct = default);
    Task<WorkflowDetailDto?> GetWorkflowAsync(Guid workflowId, CancellationToken ct = default);
    Task<SearchResultSnapshotDto<FileCandidateDto>?> GetFileResultsAsync(Guid jobId, CancellationToken ct = default);
    Task<SearchResultSnapshotDto<FileCandidateDto>?> GetFileResultsAsync(Guid jobId, FileSearchProjectionRequestDto request, CancellationToken ct = default);
    Task<SearchResultSnapshotDto<AlbumFolderDto>?> GetFolderResultsAsync(Guid jobId, bool includeFiles, CancellationToken ct = default);
    Task<SearchResultSnapshotDto<AlbumFolderDto>?> GetFolderResultsAsync(Guid jobId, FolderSearchProjectionRequestDto request, CancellationToken ct = default);
    Task<SearchResultSnapshotDto<TrackGroupCandidateDto>?> GetTrackGroupResultsAsync(Guid jobId, CancellationToken ct = default);
    Task<SearchResultSnapshotDto<TrackGroupCandidateDto>?> GetTrackGroupResultsAsync(Guid jobId, TrackGroupProjectionRequestDto request, CancellationToken ct = default);
    Task<SearchResultSnapshotDto<AlbumGroupCandidateDto>?> GetAlbumGroupResultsAsync(Guid jobId, CancellationToken ct = default);
    Task<SearchResultSnapshotDto<AlbumGroupCandidateDto>?> GetAlbumGroupResultsAsync(Guid jobId, AlbumGroupProjectionRequestDto request, CancellationToken ct = default);
    Task<JobSummaryDto?> StartRetrieveFolderAsync(Guid searchJobId, RetrieveFolderRequestDto request, CancellationToken ct = default);
    Task<RetrieveFolderJobPayloadDto?> RetrieveFolderAndWaitAsync(Guid searchJobId, RetrieveFolderRequestDto request, CancellationToken ct = default);
    Task<IReadOnlyList<JobSummaryDto>?> StartDownloadsAsync(Guid sourceJobId, JobResultSelectionDto request, CancellationToken ct = default);
    Task<IReadOnlyList<JobSummaryDto>?> ResumeSelectionAsync(Guid jobId, JobResultSelectionDto request, CancellationToken ct = default);
    Task<bool> CancelJobAsync(Guid jobId, CancellationToken ct = default);
    Task<bool> CancelJobByDisplayIdAsync(int displayId, Guid? workflowId = null, CancellationToken ct = default);
    Task<int> CancelAllJobsAsync(CancellationToken ct = default);
    Task<int> CancelWorkflowAsync(Guid workflowId, CancellationToken ct = default);
    Task<bool> CompleteManualSelectionAsync(Guid jobId, CancellationToken ct = default);
    Task<bool> SkipManualSelectionAsync(Guid jobId, CancellationToken ct = default);
    Task<bool> TryNextCandidateAsync(Guid jobId, CancellationToken ct = default);
    Task<bool> TryNextCandidateByDisplayIdAsync(int displayId, Guid? workflowId = null, CancellationToken ct = default);
}
