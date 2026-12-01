using System.Text.Json.Serialization;

namespace Sockseek.Api;

/// <summary>One durable accepted intent. Runtime jobs are traversed through /api/jobs?submissionId=.</summary>
public sealed record SubmissionSummaryDto(
    Guid SubmissionId,
    DateTimeOffset SubmittedAtUtc,
    Guid? RerunOfSubmissionId,
    Guid? PreviewId,
    string? ArtifactId,
    long Revision,
    int TotalJobCount,
    int UserRootJobCount,
    int ActiveJobCount,
    int FailedJobCount);

/// <summary>Safe submission metadata. The retained command/settings remain server-owned.</summary>
public sealed record SubmissionDetailDto(
    SubmissionSummaryDto Summary,
    ServerJobKind? CommandKind,
    IReadOnlyList<string> CredentialBindings);

public sealed record DeleteSubmissionResponseDto(
    Guid SubmissionId,
    int AffectedSubmissionCount,
    int AffectedJobCount,
    int RejectedSubmissionCount,
    IReadOnlyList<ReasonCountDto> RejectionReasons);

[JsonConverter(typeof(JsonStringEnumConverter<CompletedJobCategory>))]
public enum CompletedJobCategory { Searches, Downloads }

public sealed record DeleteCompletedJobsRequestDto([property: JsonRequired] CompletedJobCategory Category);

public sealed record DeleteCompletedJobsResponseDto(int DeletedSubmissions, int DeletedJobs, int SkippedSubmissions);
