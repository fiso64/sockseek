using System.Text.Json.Serialization;

namespace Sockseek.Api;

/// <summary>The live replication protocol implemented by this API.</summary>
public static class LiveProtocol
{
    /// <summary>
    /// The version of the whole API contract, live and HTTP. Clients require the daemon's
    /// version to match: raise it whenever a response could no longer be read by an older
    /// client, including a new enum value.
    /// </summary>
    public const int Version = 27;
    public const string HubPath = "api/events";
    public const string StateUpdateBatchMethod = "stateUpdateBatch";
    public const string SubscribeAllMethod = nameof(LiveClientInvocation.SubscribeAll);
    public const string ObserveJobListMethod = nameof(LiveClientInvocation.ObserveJobList);
    public const string ObserveJobsMethod = nameof(LiveClientInvocation.ObserveJobs);
    public const string UnsubscribeAllMethod = nameof(LiveClientInvocation.UnsubscribeAll);
    public const string SubscribeWorkflowMethod = nameof(LiveClientInvocation.SubscribeWorkflow);
    public const string UnsubscribeWorkflowMethod = nameof(LiveClientInvocation.UnsubscribeWorkflow);
    public const string SubscribeChatMethod = nameof(LiveClientInvocation.SubscribeChat);
    public const string UnsubscribeChatMethod = nameof(LiveClientInvocation.UnsubscribeChat);
    public const string SubscribeUserBrowseMethod = nameof(LiveClientInvocation.SubscribeUserBrowse);
    public const string UnsubscribeUserBrowseMethod = nameof(LiveClientInvocation.UnsubscribeUserBrowse);
    public const string ObserveUserPresenceMethod = nameof(LiveClientInvocation.ObserveUserPresence);
    public const string ObserveSearchViewMethod = nameof(LiveClientInvocation.ObserveSearchView);
    public const string ObserveTransferTimelineMethod = nameof(LiveClientInvocation.ObserveTransferTimeline);
}

/// <summary>Overview carries roots and global totals; Full includes every live job and transfer.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<DaemonStateDetail>))]
public enum DaemonStateDetail { Full, Overview }

/// <summary>The version tied to the generated live contract graph.</summary>
public enum LiveProtocolContractVersion
{
    Current = LiveProtocol.Version,
}

/// <summary>The maximum bounded message tail carried by a live chat snapshot.</summary>
public enum ChatLiveMessageTailSize
{
    Current = ChatProtocol.LiveMessageTailSize,
}

[JsonConverter(typeof(JsonStringEnumConverter<LiveClientInvocation>))]
public enum LiveClientInvocation
{
    SubscribeAll,
    UnsubscribeAll,
    SubscribeWorkflow,
    UnsubscribeWorkflow,
    SubscribeChat,
    UnsubscribeChat,
    SubscribeUserBrowse,
    UnsubscribeUserBrowse,
    ObserveUserPresence,
    ObserveSearchView,
    ObserveTransferTimeline,
    ObserveJobs,
    ObserveJobList,
}

[JsonConverter(typeof(JsonStringEnumConverter<LiveServerMessage>))]
public enum LiveServerMessage
{
    [JsonStringEnumMemberName(LiveProtocol.StateUpdateBatchMethod)]
    StateUpdateBatch,
}

[JsonConverter(typeof(JsonStringEnumConverter<StateStreamScopeKind>))]
public enum StateStreamScopeKind
{
    Daemon,
    Workflow,
    ChatConversation,
    ChatRoom,
    UserBrowse,
}

/// <summary>A recoverable live stream with exactly one kind-specific target id.</summary>
public sealed record StateStreamScopeDto(
    StateStreamScopeKind Kind,
    Guid? WorkflowId = null,
    Guid? ChatTargetId = null,
    Guid? UserBrowseId = null)
{
    public static StateStreamScopeDto Daemon { get; } = new(StateStreamScopeKind.Daemon);

    public static StateStreamScopeDto Workflow(Guid workflowId)
        => new(StateStreamScopeKind.Workflow, workflowId);

    public static StateStreamScopeDto ChatConversation(Guid conversationId)
        => new(StateStreamScopeKind.ChatConversation, ChatTargetId: conversationId);

    public static StateStreamScopeDto ChatRoom(Guid roomId)
        => new(StateStreamScopeKind.ChatRoom, ChatTargetId: roomId);

    public static StateStreamScopeDto UserBrowse(Guid browseId)
        => new(StateStreamScopeKind.UserBrowse, UserBrowseId: browseId);

    public void Validate()
    {
        if (!Enum.IsDefined(Kind))
            throw new ArgumentException("The stream scope kind is invalid.");
        if (Kind == StateStreamScopeKind.Daemon
            && (WorkflowId != null || ChatTargetId != null || UserBrowseId != null))
            throw new ArgumentException("A daemon stream scope cannot contain a target id.");
        if (Kind == StateStreamScopeKind.Workflow
            && (WorkflowId is null || WorkflowId == Guid.Empty || ChatTargetId != null || UserBrowseId != null))
            throw new ArgumentException("A workflow stream scope requires only a workflow id.");
        if (Kind is StateStreamScopeKind.ChatConversation or StateStreamScopeKind.ChatRoom
            && (ChatTargetId is null || ChatTargetId == Guid.Empty || WorkflowId != null || UserBrowseId != null))
            throw new ArgumentException("A chat stream scope requires only a chat target id.");
        if (Kind == StateStreamScopeKind.UserBrowse
            && (UserBrowseId is null || UserBrowseId == Guid.Empty || WorkflowId != null || ChatTargetId != null))
            throw new ArgumentException("A user-browse stream scope requires only a browse id.");
    }
}

/// <summary>
/// A stream cursor. The daemon epoch changes on process start; a workflow epoch
/// also changes when a retired workflow ID starts a new live generation. Sequence
/// is scoped independently to the daemon stream or to one workflow generation.
/// </summary>
public sealed record StateStreamPositionDto(Guid Epoch, long Sequence);

/// <summary>
/// Daemon-wide activity totals independent of the rows a client is viewing.
/// Active, Downloads, Uploads, Queued, Failed and rates describe transfers.
/// Job counts include nested jobs in the Running or Pending lifecycle state.
/// </summary>
public sealed record LiveActivitySummaryDto(
    int Active, int Downloads, int Uploads, int Queued, int Failed,
    long DownloadRate, long UploadRate, int RunningJobCount = 0, int PendingJobCount = 0)
{
    public static LiveActivitySummaryDto Empty { get; } = new(0, 0, 0, 0, 0, 0, 0);
}

/// <summary>Small daemon state replicated to daemon-wide monitors.</summary>
public sealed record DaemonStateDto(
    long Revision,
    SoulseekClientStatusDto SoulseekClient,
    int RestartCount,
    DateTimeOffset? SearchRateLimitResetsAtUtc,
    SharingStateDto Sharing,
    UploadRuntimeStateDto Uploads,
    ChatRuntimeStateDto Chat,
    NotificationSummaryDto Notifications,
    // Post-commit invalidation for retained transfer analytics. Active progress
    // can also change accounting, so clients keep their periodic fallback.
    long TerminalTransferCommitRevision = 0,
    ConfigurationStatusDto? Configuration = null,
    // Null when the daemon is current, has not checked yet or does not check.
    AvailableUpdateDto? Update = null,
    // Null while search suggestions are off.
    SearchCompletionsStateDto? SearchCompletions = null,
    // Null until wishlists are read, and without persistence.
    WishlistsStateDto? Wishlists = null,
    // Null while index-relations is off.
    IndexRelationsStateDto? IndexRelations = null,
    // Other programs this daemon is set up to work with, by name.
    IReadOnlyList<IntegrationStateDto>? Integrations = null);

/// <param name="Connected">Whether the other program answered last time.</param>
/// <param name="Problem">What keeps the integration from working, if anything.</param>
public sealed record IntegrationStateDto(string Name, bool Connected, string? Problem = null);

/// <summary>Typed compact state changes carried by one stream batch.</summary>
public sealed record StateDeltaDto(
    DaemonStateDto? Daemon,
    IReadOnlyList<WorkflowStateDto> Workflows,
    IReadOnlyList<JobDeltaDto> Jobs,
    IReadOnlyList<TransferDeltaDto> Transfers,
    IReadOnlyList<Guid> RemovedWorkflowIds,
    IReadOnlyList<Guid> RemovedJobIds,
    IReadOnlyList<Guid> RemovedTransferIds,
    IReadOnlyList<UserNotificationDto>? Notifications = null,
    IReadOnlyList<ChatTargetDeltaDto>? ChatTargets = null,
    UserBrowseDto? UserBrowse = null,
    LiveActivitySummaryDto? ActivitySummary = null)
{
    public static StateDeltaDto Empty { get; } = new(null, [], [], [], [], [], []);

    [JsonIgnore]
    public bool IsEmpty =>
        Daemon == null
        && Workflows.Count == 0
        && Jobs.Count == 0
        && Transfers.Count == 0
        && RemovedWorkflowIds.Count == 0
        && RemovedJobIds.Count == 0
        && RemovedTransferIds.Count == 0
        && Notifications is null or { Count: 0 }
        && ChatTargets is null or { Count: 0 }
        && UserBrowse is null
        && ActivitySummary is null;
}

/// <summary>
/// A complete bounded replication snapshot. Daemon snapshots contain active workflows
/// only; retained terminal history is loaded through paginated history endpoints.
/// </summary>
public sealed record StateSnapshotDto(
    StateStreamScopeDto Scope,
    StateStreamPositionDto Position,
    DateTimeOffset CapturedAtUtc,
    DaemonStateDto? Daemon,
    IReadOnlyList<WorkflowStateDto> Workflows,
    IReadOnlyList<JobSummaryDto> Jobs,
    IReadOnlyList<TransferStateDto> Transfers,
    ChatTargetSnapshotDto? ChatTarget = null,
    UserBrowseDto? UserBrowse = null,
    LiveActivitySummaryDto? ActivitySummary = null);

/// <summary>
/// An ordered stream batch. State is applied before Activity. PreviousSequence permits
/// safe overlap with a concurrently captured HTTP snapshot.
/// </summary>
public sealed record StateUpdateBatchDto(
    StateStreamScopeDto Scope,
    Guid Epoch,
    long PreviousSequence,
    long Sequence,
    DateTimeOffset OccurredAtUtc,
    StateDeltaDto State,
    IReadOnlyList<ActivityEventDto> Activity);

/// <summary>An ephemeral, best-effort activity edge. It is never required for state.</summary>
public sealed record ActivityEventDto(
    long Sequence,
    DateTimeOffset OccurredAtUtc,
    string Type,
    Guid? WorkflowId,
    Guid? JobId,
    Guid? TransferId,
    ActivityPayloadDto Payload);

[JsonPolymorphic(TypeDiscriminatorPropertyName = "kind")]
[JsonDerivedType(typeof(JobStatusActivityDto), "JobStatus")]
[JsonDerivedType(typeof(JobMessageActivityDto), "JobMessage")]
[JsonDerivedType(typeof(WorkflowMessageActivityDto), "WorkflowMessage")]
[JsonDerivedType(typeof(DiagnosticActivityDto), "Diagnostic")]
[JsonDerivedType(typeof(ExtractionStartedActivityDto), "ExtractionStarted")]
[JsonDerivedType(typeof(DownloadAttemptFailedActivityDto), "DownloadAttemptFailed")]
[JsonDerivedType(typeof(TrackBatchResolvedActivityDto), "TrackBatchResolved")]
[JsonDerivedType(typeof(SessionChangedActivityDto), "SessionChanged")]
public abstract record ActivityPayloadDto;

public sealed record JobStatusActivityDto(
    int DisplayId,
    string Status) : ActivityPayloadDto;

public sealed record JobMessageActivityDto(
    int DisplayId,
    string Level,
    string? Source,
    string Message) : ActivityPayloadDto;

public sealed record WorkflowMessageActivityDto(
    string Level,
    string? Source,
    string Message) : ActivityPayloadDto;

public sealed record DiagnosticActivityDto(
    int? DisplayId,
    string Scope,
    string Message,
    string ExceptionType,
    string Exception,
    string? Source) : ActivityPayloadDto;

public sealed record ExtractionStartedActivityDto(
    int DisplayId,
    string Input,
    string? InputType,
    string? Source) : ActivityPayloadDto;

/// <summary>
/// The Soulseek session changed (connecting, logged in, lost). Sent on the daemon
/// stream and on every watched workflow stream, so a client following one job
/// can say so. A session that does not change sends nothing.
/// </summary>
public sealed record SessionChangedActivityDto(SoulseekClientStatusDto Session) : ActivityPayloadDto;

public sealed record DownloadAttemptFailedActivityDto(
    int DisplayId,
    string? Username,
    string? RemotePath,
    string OutputPath,
    int Attempt,
    int MaxAttempts,
    string ExceptionType,
    string ExceptionMessage) : ActivityPayloadDto;

public sealed record TrackBatchResolvedActivityDto(
    int DisplayId,
    bool IsNormal,
    ServerPrintOption PrintOption,
    int PendingCount,
    int ExistingCount,
    int NotFoundCount) : ActivityPayloadDto;
