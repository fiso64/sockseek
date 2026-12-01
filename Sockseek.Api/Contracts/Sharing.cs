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

public sealed record ShareScanStateDto(
    Guid ScanId,
    long Revision,
    ShareScanPhase Phase,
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

[JsonConverter(typeof(JsonStringEnumConverter<StartShareScanResult>))]
public enum StartShareScanResult
{
    Started,
    AlreadyRunning,
}

public sealed record StartShareScanResponseDto(
    StartShareScanResult Result,
    ShareScanStateDto Scan);
