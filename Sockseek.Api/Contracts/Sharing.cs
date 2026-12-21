using System.Text.Json.Serialization;

namespace Sockseek.Api;

public sealed record ShareCatalogStateDto(
    Guid? GenerationId,
    long DirectoryCount,
    long FileCount,
    long TotalBytes,
    bool BrowseAvailable,
    long? BrowseArtifactBytes,
    DateTimeOffset? PublishedAtUtc);

public sealed record ShareScanErrorSampleDto(
    string Code,
    string RelativePath,
    string Message);

/// <param name="TerminalOutcome">How the scan ended; None until it does. After a failed or cancelled scan, the files of the last successful one stay shared.</param>
/// <param name="CompletedAtUtc">When the scan ended; absent until it does.</param>
/// <param name="ErrorCount">How many files or folders could not be read. A scan can succeed with some.</param>
public sealed record ShareScanStateDto(
    Guid ScanId,
    long Revision,
    ShareScanPhase Phase,
    ShareScanOutcome TerminalOutcome,
    DateTimeOffset StartedAtUtc,
    DateTimeOffset? CompletedAtUtc,
    long DirectoriesDiscovered,
    long FilesDiscovered,
    long BytesDiscovered,
    int ErrorCount,
    IReadOnlyList<ShareScanErrorSampleDto> ErrorSamples,
    bool CanCancel);

public sealed record SharingStateDto(
    DaemonFeatureState State,
    string? Reason,
    IReadOnlyList<string> Aliases,
    int UploadBlockedUsernameCount,
    int UploadBlockedIpAddressCount,
    ShareCatalogStateDto Catalog,
    ShareScanStateDto? ActiveScan,
    ShareScanStateDto? LastScan);

public sealed record UploadRuntimeStateDto(
    DaemonFeatureState State,
    string? Reason,
    bool AcceptingUploads,
    int Slots,
    int ActiveSlots,
    int QueuedFiles,
    long QueuedBytes,
    long QueueRevision,
    int? SpeedLimitKiBPerSecond);

[JsonConverter(typeof(JsonStringEnumConverter<ShareScanPhase>))]
public enum ShareScanPhase
{
    Idle,
    Preparing,
    Enumerating,
    FinalizingIndex,
    BuildingBrowseArtifact,
    Validating,
    Publishing,
    Completed,
    Cancelling,
    Cancelled,
    Failed,
}

[JsonConverter(typeof(JsonStringEnumConverter<ShareScanOutcome>))]
public enum ShareScanOutcome
{
    None,
    Succeeded,
    Failed,
    Cancelled,
}

[JsonConverter(typeof(JsonStringEnumConverter<StartShareScanResult>))]
public enum StartShareScanResult
{
    Started,
    AlreadyRunning,
}

public sealed record StartShareScanResponseDto(
    StartShareScanResult Result,
    ShareScanStateDto Scan);
