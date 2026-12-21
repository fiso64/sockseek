using System.Text.Json.Serialization;

namespace Sockseek.Api;

/// <summary>One durable accepted intent. Runtime jobs are traversed through /api/jobs?submissionId=.</summary>
/// <param name="RerunOfSubmissionId">The submission this one ran again.</param>
/// <param name="PreviewId">The job preview it was accepted from.</param>
/// <param name="ArtifactId">The uploaded input it read.</param>
/// <param name="UserRootJobCount">How many jobs were asked for, without those that came out of them.</param>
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

/// <summary>Which completed jobs to delete.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<CompletedJobCategory>))]
public enum CompletedJobCategory { Searches, Downloads }

public sealed record DeleteCompletedJobsRequestDto([property: JsonRequired] CompletedJobCategory Category);

/// <summary>How much was deleted.</summary>
/// <param name="SkippedSubmissions">Submissions kept because some of their jobs have not ended.</param>
public sealed record DeleteCompletedJobsResponseDto(int DeletedSubmissions, int DeletedJobs, int SkippedSubmissions);
