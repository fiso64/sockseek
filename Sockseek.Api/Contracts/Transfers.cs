using System.Text.Json.Serialization;

namespace Sockseek.Api;

/// <summary>Which file a transfer is of, and what it belongs to.</summary>
/// <param name="JobId">The job of this file; null for an upload. A file of an album or folder has a job of its own below the album's.</param>
/// <param name="Username">The peer; null for a fallback download.</param>
/// <param name="Filename">The file's full path as the peer sharing it names it, with backslashes.</param>
/// <param name="CandidateKey">Tells apart the different files tried for one job.</param>
/// <param name="GroupRef">An opaque name for the group of transfers this one is shown with, such as an album's folder.</param>
/// <param name="GroupDisplayPath">The group's folder, for people.</param>
/// <param name="PeerUploadSpeed">The upload speed the peer advertised, in bytes per second; not the speed of this transfer.</param>
/// <param name="GroupRelativePath">The file's path within the group's folder.</param>
public sealed record TransferIdentityFieldsDto(
    Guid? JobId,
    Guid? WorkflowId,
    TransferDirection Direction,
    TransferSource Source,
    string? Username,
    string? Filename,
    string? CandidateKey,
    string? GroupRef = null,
    string? GroupDisplayPath = null,
    int? PeerUploadSpeed = null,
    bool? PeerHasFreeUploadSlot = null,
    string? GroupRelativePath = null,
    TransferGroupKind GroupKind = TransferGroupKind.Directory,
    FallbackSourceDto? Fallback = null);

/// <summary>Where a transfer's bytes come from.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<TransferSource>))]
public enum TransferSource
{
    /// <summary>Another Soulseek user.</summary>
    SoulseekPeer,
    /// <summary>The fallback download source, such as yt-dlp.</summary>
    Fallback,
}

/// <summary>
/// Where one transfer is in its lifecycle. An ended transfer describes its
/// result through <see cref="TransferTerminalOutcome"/>.
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter<TransferPhase>))]
public enum TransferPhase
{
    /// <summary>Accepted by the daemon; the transport has not reported a state yet.</summary>
    Starting,
    /// <summary>Waiting for a local slot. For uploads, the daemon's own upload queue.</summary>
    QueuedLocally,
    Requested,
    /// <summary>Waiting in the remote peer's upload queue.</summary>
    QueuedRemotely,
    /// <summary>
    /// The peer cannot serve the file now (offline, unreachable or over its
    /// queue limit). The download is kept and asked for again later.
    /// </summary>
    QueuedForPeer,
    Initializing,
    InProgress,
    /// <summary>The bytes arrived; the output is being verified and placed.</summary>
    Finalizing,
    /// <summary>An attempt failed and the transfer has not ended.</summary>
    Retrying,
    Ended,
}

/// <summary>How a transfer ended; None until it has.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<TransferTerminalOutcome>))]
public enum TransferTerminalOutcome
{
    None,
    Succeeded,
    Cancelled,
    Failed,
    Interrupted,
}

/// <summary>Why a transfer failed; None otherwise.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<TransferFailureReason>))]
public enum TransferFailureReason
{
    None,
    FileUnavailable,
    FileNoLongerShared,
    FileChanged,
    InvalidOffset,
    Denied,
    ConnectionFailed,
    TransferTimedOut,
    InternalError,
    Unknown,
    LocalStorageError,
}

/// <summary>Who cancelled a transfer; None otherwise.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<TransferCancellationSource>))]
public enum TransferCancellationSource
{
    None,
    User,
    /// <summary>The owning job stopped the transfer; the user did not cancel it.</summary>
    OwningJob,
    Peer,
    DaemonShutdown,
    CatalogInvalidation,
}

/// <summary>Where a transfer is in its lifecycle, and how it ended.</summary>
/// <param name="LocalPath">Where the file is or will be, on the daemon's machine. It may have been moved or deleted since.</param>
/// <param name="AttemptCount">How often the transfer was started.</param>
/// <param name="CanRetry">Whether the transfer can be retried from the same peer.</param>
/// <param name="CanTryNext">Whether the job of this download, or the album it is part of, can use another source instead, with next-candidate.</param>
/// <param name="RemovedAtUtc">When the transfer was removed from the listings.</param>
/// <param name="QueuePosition">A download's place in the peer's upload queue, as the peer last reported it. Present only while the phase is QueuedRemotely and the peer answered.</param>
public sealed record TransferStatusFieldsDto(
    TransferPhase Phase,
    string? LocalPath,
    int AttemptCount,
    bool IsTerminal,
    TransferTerminalOutcome TerminalOutcome = TransferTerminalOutcome.None,
    TransferFailureReason FailureReason = TransferFailureReason.None,
    TransferCancellationSource CancellationSource = TransferCancellationSource.None,
    bool CanCancel = false,
    bool CanRetry = false,
    DateTimeOffset? CompletedAtUtc = null,
    string? FailureMessage = null,
    DateTimeOffset? RemovedAtUtc = null,
    int? QueuePosition = null,
    bool CanTryNext = false);

/// <summary>When a transfer was asked for and when its bytes started to flow.</summary>
public sealed record TransferSchedulingFieldsDto(
    DateTimeOffset RequestedAtUtc,
    DateTimeOffset? StartedAtUtc);

/// <summary>How far a transfer is.</summary>
/// <param name="TotalBytes">The file's size in bytes, once it is known.</param>
/// <param name="BytesPerSecond">The current speed.</param>
public sealed record TransferProgressFieldsDto(
    long BytesTransferred,
    long? TotalBytes,
    long? BytesPerSecond = null,
    DateTimeOffset? LastProgressAtUtc = null);

/// <summary>A complete transfer row across current state and retained history, keyed by TransferId.</summary>
/// <param name="Revision">Orders the live updates of a transfer.</param>
public sealed record TransferStateDto(
    Guid TransferId,
    long Revision,
    TransferIdentityFieldsDto Identity,
    TransferStatusFieldsDto Status,
    TransferProgressFieldsDto Progress,
    TransferSchedulingFieldsDto? Scheduling = null,
    FileMetadataDto? File = null,
    DateTimeOffset CreatedAtUtc = default);

/// <summary>
/// A new transfer uses Added. Existing transfers replace only the supplied state and
/// progress components. Revision is the resulting entity revision.
/// </summary>
public sealed record TransferDeltaDto(
    Guid TransferId,
    long Revision,
    TransferStateDto? Added = null,
    TransferStatusFieldsDto? Status = null,
    TransferProgressFieldsDto? Progress = null,
    TransferSchedulingFieldsDto? Scheduling = null);

/// <summary>Whether stored history could be read.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<TransferCoverageState>))]
public enum TransferCoverageState
{
    Available,
    Degraded,
    Unavailable,
}

/// <summary>Whether the answer includes stored history, or only what the daemon holds in memory.</summary>
public sealed record TransferRetainedCoverageDto(
    TransferCoverageState State,
    string? Reason = null);

/// <summary>Whether a group is a folder or loose files picked together.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<TransferGroupKind>))]
public enum TransferGroupKind { Directory, Files }

/// <summary>An exact transfer presentation group identity; GroupRef is opaque.</summary>
public sealed record TransferGroupKeyDto(
    TransferDirection Direction,
    string? Username,
    string GroupRef);

/// <summary>
/// Moving aggregate over all visible members of one transfer presentation group.
/// Counts and bytes include members outside the current transfer timeline page.
/// </summary>
public sealed record TransferGroupSummaryDto(
    TransferGroupKeyDto Key,
    long FileCount,
    long KnownTotalBytes,
    long TransferredBytes,
    long BytesPerSecond,
    long UnknownTotalCount,
    long KnownRemainingActiveBytes,
    long UnknownActiveTotalCount,
    long QueuedCount,
    long InProgressCount,
    long SucceededCount,
    long FailedCount,
    long CancelledCount,
    long InterruptedCount,
    FolderRetryStatusDto? FolderRetry = null);

public sealed record FolderRetryStatusDto(int MissingFiles, bool CompletedOnRetry);

/// <summary>
/// Group totals and their transfer-fact read position. Compare this position with
/// TransferTimelineUpdateDto.ReadPosition, not the daemon's live stream sequence.
/// </summary>
public sealed record TransferGroupSummariesResponseDto(
    IReadOnlyList<TransferGroupSummaryDto> Items,
    TransferRetainedCoverageDto RetainedCoverage,
    StateStreamPositionDto? ReadPosition = null);

/// <summary>Download brings a file here; Upload sends one of the shared files to a peer.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<TransferDirection>))]
public enum TransferDirection
{
    Download,
    Upload,
}

/// <summary>Which transfers to cancel: all, those waiting, or those in progress.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<TransferCancellationScope>))]
public enum TransferCancellationScope
{
    All,
    Queued,
    InProgress,
}

/// <summary>
/// Cancels a current transfer snapshot. Username and GroupRef are exact,
/// optional filters; pair them to target one peer's directory group.
/// FilterText keeps the transfers a timeline with the same text shows.
/// </summary>
public sealed record BulkCancelTransfersRequestDto(
    TransferDirection Direction,
    TransferCancellationScope Scope = TransferCancellationScope.All,
    string? Username = null,
    string? GroupRef = null,
    string? FilterText = null);

/// <summary>
/// Fixed-size result for a command resolved against a target snapshot. A no-op
/// means the requested state was already true when that target was processed.
/// </summary>
public sealed record TransferCommandReceiptDto(
    int ResolvedCount,
    int SucceededCount,
    int NoOpCount,
    int RejectedCount,
    int FailedCount,
    IReadOnlyList<ReasonCountDto> Reasons);

/// <summary>
/// Removes terminal transfers from ordinary listings; retained statistics are preserved. Username and GroupRef are exact,
/// optional filters; pair them to target one peer's directory group.
/// FilterText keeps the transfers a timeline with the same text shows.
/// </summary>
public sealed record RemoveTransfersRequestDto(
    TransferDirection? Direction = null,
    TransferTerminalOutcome? TerminalOutcome = null,
    string? Username = null,
    DateTimeOffset? FromUtc = null,
    DateTimeOffset? ToUtc = null,
    string? GroupRef = null,
    string? FilterText = null);

/// <summary>
/// Moving newest-first keyset page. New transfers can appear above a cursor;
/// status changes do not move an existing transfer in the traversal.
/// ReadPosition is captured before all sources; compare it with the initial
/// or recovered live snapshot to detect a gap before live subscription.
/// </summary>
public sealed record TransferTimelinePageDto(
    IReadOnlyList<TransferStateDto> Items,
    string? NextCursor,
    TransferRetainedCoverageDto RetainedCoverage,
    StateStreamPositionDto? ReadPosition = null);

/// <summary>
/// A moving timeline extent: the newest Limit transfers, extended to whole
/// folders within a fixed budget. With IncludeGroupSummaries, a folder that has
/// a transfer among those newest ones also brings its older members when that
/// makes it whole, newest folder first, until FolderCompletionLimit extra rows
/// are used. A folder that does not fit stays partial. The extent therefore
/// holds at most Limit + FolderCompletionLimit rows, plus what ExpandedGroups
/// asks for explicitly: each names a folder and how many of its members to
/// show. Known revisions suppress retransmission when the reader expands or
/// reconnects; they do not change which rows belong to the extent. No selection
/// is stored.
/// FilterText keeps the transfers whose peer, remote path or folder contains
/// it, ignoring case and accents. Rows, folder totals and scope totals then
/// cover those transfers only, and folder totals carry no retry status.
/// </summary>
public sealed record TransferTimelineScopeDto(
    TransferDirection Direction,
    int Limit = 500,
    IReadOnlyDictionary<Guid, long>? KnownRevisions = null,
    string? Username = null,
    string? GroupRef = null,
    bool IncludeGroupSummaries = false,
    int FolderCompletionLimit = ServerProtocol.DefaultNestedPageSize,
    IReadOnlyList<TransferGroupExtentDto>? ExpandedGroups = null,
    bool IncludeScopeTotals = false,
    string? FilterText = null);

/// <summary>
/// Every transfer a timeline scope covers in visible history, regardless of its
/// row limit, and the distinct users among them. Counts are zero unless
/// RetainedCoverage is Available.
/// </summary>
public sealed record TransferScopeTotalsDto(long FileCount, long UserCount, TransferRetainedCoverageDto RetainedCoverage);

/// <summary>How many members of one folder a timeline extent shows.</summary>
public sealed record TransferGroupExtentDto(string? Username, string GroupRef, int MemberLimit);

/// <summary>
/// Changed rows within the requested timeline extent. Removed IDs leave that
/// extent; they need not be deleted from history. WindowTransferIds supplies its
/// initial membership; later membership follows row additions/removals. NextCursor
/// and BoundaryTransferId end the newest-transfers prefix; older folder members
/// lie beyond it. Changes carries coalesced patches to those same rows;
/// runtime retirement after persistence does not remove a row from the extent.
/// GroupSummaries, when present, replaces totals for all groups in this extent.
/// ScopeTotals, requested with IncludeScopeTotals, count everything the scope's
/// direction, user and folder filters cover. They are supplied with the initial
/// rows and when transfers arrive or leave history; absent, the previous totals
/// still hold. Their own coverage says when they could not be counted.
/// It is supplied with the initial rows and when relevant group facts change;
/// its independent coverage keeps valid rows usable if totals are unavailable.
/// ReadPosition uses the transfer-fact epoch/sequence shared with group summaries;
/// it advances for queued work too, independently of the daemon live stream.
/// </summary>
public sealed record TransferTimelineUpdateDto(
    IReadOnlyList<TransferStateDto> Items,
    IReadOnlyList<Guid> RemovedTransferIds,
    TransferRetainedCoverageDto RetainedCoverage,
    IReadOnlyList<Guid>? WindowTransferIds = null,
    string? NextCursor = null,
    Guid? BoundaryTransferId = null,
    StateStreamPositionDto? ReadPosition = null,
    IReadOnlyList<TransferDeltaDto>? Changes = null,
    TransferGroupSummariesResponseDto? GroupSummaries = null,
    TransferScopeTotalsDto? ScopeTotals = null);

/// <summary>How far one attempt at a transfer came.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<TransferAttemptState>))]
public enum TransferAttemptState
{
    Started,
    Completed,
    Failed,
    Cancelled,
    Interrupted,
}

/// <summary>One attempt at a transfer. A transfer that is retried has several.</summary>
/// <param name="Filename">The file's full path as the peer sharing it names it, with backslashes.</param>
/// <param name="OutputPath">Where the attempt wrote, on the daemon's machine.</param>
public sealed record TransferAttemptHistoryDto(
    Guid AttemptId,
    Guid TransferId,
    int AttemptNumber,
    TransferSource Source,
    TransferAttemptState State,
    string? Username,
    string? Filename,
    string? OutputPath,
    DateTimeOffset StartedAtUtc,
    DateTimeOffset? CompletedAtUtc,
    TransferFailureReason FailureReason,
    string? FailureMessage,
    long Revision,
    TransferCancellationSource CancellationSource);

/// <summary>For an upload that waits here, how many are ahead of it.</summary>
public sealed record TransferQueueEstimateDto(
    int? AheadCount,
    long QueueRevision);

/// <summary>
/// One current transfer record, including retained metadata after runtime retirement.
/// Complete attempt history is available from the paged transfer-attempts resource.
/// </summary>
public sealed record TransferDetailDto(
    TransferStateDto Transfer,
    TransferQueueEstimateDto? QueueEstimate,
    TransferAttemptHistoryDto? LatestAttempt);
