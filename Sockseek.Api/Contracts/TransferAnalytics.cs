using System.Text.Json.Serialization;

namespace Sockseek.Api;

[JsonConverter(typeof(JsonStringEnumConverter<TransferAnalyticsCoverageState>))]
public enum TransferAnalyticsCoverageState
{
    Available,
    Degraded,
    Unavailable,
}

public sealed record TransferAnalyticsCoverageDto(
    TransferAnalyticsCoverageState State,
    DateTimeOffset? CompleteFromUtc,
    bool IsComplete,
    string? Reason = null);

public sealed record TransferAnalyticsRangeDto(
    string Range,
    DateTimeOffset StartUtc,
    DateTimeOffset EndUtc,
    int BucketSeconds,
    TransferAnalyticsCoverageDto Coverage);

public sealed record TransferBandwidthBucketDto(
    DateTimeOffset StartUtc,
    DateTimeOffset EndUtc,
    long DownloadBytes,
    long UploadBytes);

public sealed record TransferPeerAggregateDto(
    string Username,
    long TransferredBytes,
    int SuccessfulFileCount);

public sealed record TransferContentAggregateDto(
    string Identity,
    string DisplayPath,
    int DownloadCount,
    int DistinctPeerCount);

public sealed record TransferErrorAggregateDto(
    string Reason,
    int Count,
    DateTimeOffset LastSeenUtc);

public sealed record TransferAnalyticsSummaryDto(
    long DownloadedBytes,
    int DownloadedFiles,
    long UploadedBytes,
    int UploadedFiles,
    int DistinctPeers,
    double? ShareRatio);

public sealed record TransferAnalyticsComparisonDto(
    DateTimeOffset StartUtc,
    DateTimeOffset EndUtc,
    TransferAnalyticsCoverageDto Coverage,
    TransferAnalyticsSummaryDto Summary);

/// <summary>
/// Bounded analytics document. Accounting version 1 defines bytes as positive
/// per-attempt transport activity, files as successful logical transfers,
/// peers as exact usernames with byte activity, content as successful uploads
/// grouped by shared-directory identity, and errors as failed attempts.
/// </summary>
public sealed record TransferAnalyticsDto(
    int AccountingVersion,
    TransferAnalyticsRangeDto Range,
    IReadOnlyList<TransferBandwidthBucketDto> Bandwidth,
    TransferAnalyticsSummaryDto Summary,
    IReadOnlyList<TransferPeerAggregateDto> DownloadPeers,
    IReadOnlyList<TransferPeerAggregateDto> UploadPeers,
    IReadOnlyList<TransferContentAggregateDto> Content,
    IReadOnlyList<TransferErrorAggregateDto> Errors,
    TransferAnalyticsComparisonDto? Comparison);
