using System.Text.Json.Serialization;

namespace Sockseek.Api;

[JsonConverter(typeof(JsonStringEnumConverter<DaemonFeatureState>))]
public enum DaemonFeatureState
{
    Disabled,
    Starting,
    Ready,
    Degraded,
}

public sealed record PersistenceBackupRequestDto(string? BackupPath = null);

public sealed record PersistenceBackupResultDto(
    string BackupPath,
    long SizeBytes,
    bool IntegrityHealthy,
    string IntegrityResult);

public sealed record PersistenceIntegrityResultDto(bool IsHealthy, string Result);

public sealed record PersistenceCheckpointResultDto(int Busy, int LogFrames, int CheckpointedFrames);

public sealed record PersistenceRetentionResultDto(
    int PrunedJobs,
    int PrunedSearchResults,
    int SearchesMarkedPruned,
    long DurationMilliseconds,
    int PrunedTransfers = 0,
    int PrunedTransferAttempts = 0,
    int PrunedChatMessages = 0);

/// <summary>
/// Basic daemon identity.
/// </summary>
public sealed record ServerInfoDto(
    string Name,
    string Version,
    DateTimeOffset StartedAtUtc,
    int LiveProtocolVersion);

/// <summary>
/// Current daemon and engine activity counters.
/// </summary>
public sealed record ServerStatusDto(
    SoulseekClientStatusDto SoulseekClient,
    int TotalJobCount,
    int ActiveJobCount,
    int TotalWorkflowCount,
    int ActiveWorkflowCount,
    int RestartCount,
    PersistenceStatusDto? Persistence = null,
    ConfigurationStatusDto? Configuration = null,
    SoulseekConnectionDto? Connection = null,
    LocalUserProfileDto? Profile = null,
    ProcessMemoryDto? Memory = null,
    SearchIndexStatusDto? SearchIndex = null);

/// <summary>
/// Memory held by the daemon process. The three parts add up to
/// <see cref="ResidentBytes"/> and are reported on Linux only. Where the
/// system offers it, a page mapped several times is counted once, so the
/// total is lower than the resident size other tools show. A service
/// manager's figure differs again: it also counts file cache.
/// </summary>
/// <param name="ResidentBytes">Memory currently in RAM.</param>
/// <param name="PeakResidentBytes">The highest resident size since the process started, where the system keeps one on the same basis.</param>
/// <param name="HeapBytes">The daemon's own objects and native allocations.</param>
/// <param name="RuntimeBytes">The runtime's type data and compiled code.</param>
/// <param name="MappedFileBytes">Libraries and databases mapped from disk, which the system can reclaim.</param>
/// <param name="SwappedBytes">Memory the system moved to swap.</param>
public sealed record ProcessMemoryDto(
    long ResidentBytes,
    long? PeakResidentBytes = null,
    long? HeapBytes = null,
    long? RuntimeBytes = null,
    long? MappedFileBytes = null,
    long? SwappedBytes = null);

/// <summary>
/// The profile this daemon shows to Soulseek peers. PictureUrl changes with the
/// picture, so clients can cache it; it is null when no picture is configured.
/// </summary>
public sealed record LocalUserProfileDto(string Description, string? PictureUrl);

/// <summary>A release newer than the running daemon, and the page that describes it.</summary>
public sealed record AvailableUpdateDto(string Version, string Url);

/// <summary>
/// Configuration reload state. Restart-required settings remain at their startup
/// values; CanRestart says whether POST /api/server/restart is available.
/// </summary>
/// <param name="SetupNeeded">Settings a new installation still has to set before it can work: username, password, output-dir.</param>
public sealed record ConfigurationStatusDto(bool Watching, bool RestartRequired, bool ReloadFailed,
    string? Error = null, int? ErrorLine = null, int Revision = 0, bool CanRestart = false,
    IReadOnlyList<string>? SetupNeeded = null);

public sealed record PersistenceStatusDto(
    bool Enabled,
    bool Initialized,
    string State,
    string? SchemaVersion,
    Guid? RuntimeId,
    DateTimeOffset? RuntimeStartedAtUtc,
    DateTimeOffset? LastSuccessfulCommitAtUtc,
    DateTimeOffset? LastFailureAtUtc,
    string? LastFailure,
    int CriticalQueueDepth,
    int OrdinaryQueueDepth,
    int ProgressEntityCount,
    int ProgressEntityCapacity,
    int BufferedSearchResultCount,
    int RetryMutationCount,
    long BusyRetryCount,
    long DroppedProgressCount,
    long SuccessfulCommitCount,
    long RowsWritten,
    long? DatabaseSizeBytes = null,
    long? WalSizeBytes = null,
    double? LastCommitDurationMilliseconds = null,
    int? LastBatchMutationCount = null,
    long PermanentlyFailedMutationCount = 0,
    IReadOnlyList<long>? CommitLatencyHistogram = null,
    IReadOnlyList<long>? BatchSizeHistogram = null,
    int ReconciledUnfinishedRuntimeCount = 0,
    int ReconciledInterruptedJobCount = 0,
    int ReconciledInterruptedTransferCount = 0,
    int ReconciledInterruptedAttemptCount = 0,
    int ReconciledInterruptedSearchCount = 0,
    DateTimeOffset? LastRetentionAtUtc = null,
    int LastRetentionPrunedJobs = 0,
    int LastRetentionPrunedSearchResults = 0,
    int LastRetentionPrunedTransfers = 0,
    int LastRetentionPrunedTransferAttempts = 0);

/// <summary>
/// Current Soulseek client connection state.
/// </summary>
/// <param name="State">Combined Soulseek.NET client state string.</param>
/// <param name="Flags">Individual Soulseek.NET state flag names.</param>
/// <param name="IsReady">True when the client is both connected and logged in.</param>
/// <param name="Username">The account others find this daemon under: the configured name, logged in or not, or the current random login. Null for a random login that hasn't connected.</param>
/// <param name="LoggedOut">True after the operator logged out: the daemon stays disconnected until a login or a restart.</param>
/// <param name="LoginFailed">True after a login failure that retrying cannot fix, such as rejected credentials: it takes a restart.</param>
public sealed record SoulseekClientStatusDto(
    string State,
    IReadOnlyList<string> Flags,
    bool IsReady,
    string? Username = null,
    bool LoggedOut = false,
    bool LoginFailed = false);

/// <summary>
/// User-visible summary of a configured profile.
/// </summary>
public sealed record ProfileSummaryDto(
    string Name,
    string? Condition,
    bool IsAutoProfile,
    bool HasEngineSettings,
    bool HasDownloadSettings,
    bool HasInputSettings = false,
    string? Input = null,
    string? InputType = null,
    string? DetectedInputType = null);

/// <summary>Current network session; contains no credentials.</summary>
public sealed record SoulseekConnectionDto(string? ServerAddress, int? ServerPort, string? ServerEndpoint, int? ListenPort);
