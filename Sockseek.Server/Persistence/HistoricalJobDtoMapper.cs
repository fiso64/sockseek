using System.Text.Json;
using Sockseek.Api;
using Sockseek.Core;
using Sockseek.Core.Jobs;
using Sockseek.Core.Snapshots;
using Sockseek.Core.Planning;
using Sockseek.Core.Services;
using Sockseek.Persistence.Read;

namespace Sockseek.Server.Persistence;

internal static class HistoricalJobDtoMapper
{
    public static async Task<SearchDefinition> SearchDefinitionAsync(
        ISubmissionStore? submissions,
        PersistedJob job,
        JobExecutionPayload? retainedPayload,
        CancellationToken cancellationToken)
    {
        SearchDefinition? retainedJobDefinition = RetainedJobPayloadCodec.Definition(retainedPayload);
        if (job.SubmissionId is Guid submissionId)
        {
            if (submissions == null)
                return retainedJobDefinition ?? throw MissingSearchDefinition(job.Id);
            PersistedSubmission? submission = await submissions.GetSubmissionAsync(
                submissionId,
                cancellationToken).ConfigureAwait(false);
            if (submission == null)
                return retainedJobDefinition ?? throw MissingSearchDefinition(job.Id);
            SubmissionSpecification specification = SubmissionSpecificationCodec.Deserialize(
                submission.SpecificationJson);
            SearchDefinition? acceptedDefinition = specification.Search
                ?? specification.Command.SearchDefinition;
            if (acceptedDefinition != null && retainedJobDefinition != null
                && !string.Equals(
                    SearchDefinitionCodec.Serialize(acceptedDefinition),
                    SearchDefinitionCodec.Serialize(retainedJobDefinition),
                    StringComparison.Ordinal))
            {
                throw new InvalidDataException(
                    $"Historical search {job.Id} has conflicting accepted and execution definitions.");
            }

            // A directly accepted search is fully described by its immutable
            // submission. Extractors can create search children only after the
            // root was accepted; their derived execution definition therefore
            // belongs to the retained search-job record.
            return acceptedDefinition
                ?? retainedJobDefinition
                ?? throw MissingSearchDefinition(job.Id);
        }
        return retainedJobDefinition ?? throw MissingSearchDefinition(job.Id);
    }

    private static InvalidOperationException MissingSearchDefinition(Guid jobId)
        => new($"Historical search {jobId} has no retained search definition and cannot be reprojected authoritatively.");

    public static FolderSearchProjection? DefaultFolderProjection(JobExecutionPayload? payload)
        => payload is SearchJobSnapshotPayload { DefaultFolderProjection: { } projection }
            ? new(projection.Query.ToQuery(), projection.IncludeFiles) : null;

    public static JobSummaryDto ToSummary(PersistedJob job)
        => ToSummary(job, ReadSnapshot(job, tolerateInvalidPayload: true));

    internal static JobSummaryDto ToSummary(PersistedJob job, JobSnapshot snapshot)
        => ServerSnapshotMapper.ToJobSummary(snapshot, job.ParentJobId, job.ResultJobId, job.SourceJobId,
            stats: ServerSnapshotMapper.ToJobSummaryStats(snapshot), includeActions: false,
            discoveryCounts: (ToNullableInt(job.DiscoveryPublicFileCount), ToNullableInt(job.DiscoveryLockedFileCount),
                ToNullableInt(job.DiscoveryObservedPeerCount)), hasFailureDetail: job.HasFailureDetail,
            resultsRemoved: job.SearchResultsRemoved);

    // A detail/manifest read decodes once and shares that capture between summary,
    // presentation and selected-file mapping. No cache retains database rows.
    internal static JobSnapshot ReadSnapshot(PersistedJob job, bool tolerateInvalidPayload = false)
    {
        JobExecutionPayload? payload;
        try { payload = RetainedJobPayloadCodec.Read(job); }
        catch (Exception error) when (tolerateInvalidPayload
            && error is JsonException or InvalidDataException or NotSupportedException or ArgumentException)
        {
            // An invalid optional payload cannot hide other rows in a listing.
            payload = new GenericJobSnapshotPayload("Retained job details are unavailable.");
        }
        // Relationships belong to the retained header, including forward-reference
        // resolution after the execution payload was captured.
        if (payload is ExtractJobSnapshotPayload extract)
            payload = extract with { ResultJobId = job.ResultJobId };
        return new(new JobSnapshotHeader(
            job.Id, checked((int)job.DisplayId), job.WorkflowId, job.SubmissionId,
            Enum.Parse<JobSemanticRole>(job.SemanticRole), job.CreatedAtUtc,
            null, null, null, null, Parse(job.Kind, JobSnapshotKind.Generic), job.Revision,
            Parse(job.LifecycleState, JobLifecycleState.Pending), Parse(job.ActivityPhase, JobActivityPhase.None),
            job.ActivityUntilUtc, Parse(job.TerminalOutcome, JobTerminalOutcome.None),
            Parse(job.SkipReason, JobSkipReason.None), Parse(job.CancellationSource, JobCancellationSource.None),
            Parse(job.FailureReason, JobFailureReason.Other), job.FailureMessage, null,
            job.ItemName, job.QueryText, null,
            JsonSerializer.Deserialize<Sockseek.Core.Settings.AppliedProfile[]>(job.AppliedProfilesJson)!, (PrintOption)job.PrintOption, CanCancel: false, CanTryNext: false, job.SourceDetail, SourceArtist: job.SourceArtist),
            payload ?? new GenericJobSnapshotPayload(job.Kind));
    }

    public static JobPayloadDto ToPayload(PersistedJob job) => ToPayload(ReadSnapshot(job));

    internal static JobPayloadDto ToPayload(JobSnapshot snapshot)
        => ServerSnapshotMapper.ToJobPayload(snapshot);

    internal static JobDetailDto ToDetail(PersistedJob job, int childCount)
    {
        var snapshot = ReadSnapshot(job);
        // The source foreign key is cleared by SQLite when its job is deleted.
        JobPayloadDto payload = ToPayload(snapshot);
        return new(ToSummary(job, snapshot), payload, childCount, job.SourceJobId.HasValue,
            OutputPath: ServerSnapshotMapper.OutputPath(payload));
    }

    private static int? ToNullableInt(long? value)
        => value.HasValue ? checked((int)value.Value) : null;

    private static T Parse<T>(string? value, T fallback) where T : struct, Enum
        => Enum.TryParse<T>(value, ignoreCase: true, out var parsed) ? parsed : fallback;
}
