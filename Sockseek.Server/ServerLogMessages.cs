using Sockseek.Api;

namespace Sockseek.Server;

internal static partial class ServerLogMessages
{
    [LoggerMessage(4016, LogLevel.Information, "Daemon is shutting down")]
    internal static partial void DaemonStopping(ILogger logger);

    [LoggerMessage(4000, LogLevel.Warning, "Live batch observer failed")]
    internal static partial void LiveBatchObserverFailed(ILogger logger, Exception exception);

    [LoggerMessage(4001, LogLevel.Warning, "Live state transport send failed (suppressed since previous warning: {SuppressedCount})")]
    internal static partial void LiveStateSendFailed(ILogger logger, Exception exception, long suppressedCount);

    [LoggerMessage(4002, LogLevel.Warning, "Live state transport send timed out (suppressed since previous warning: {SuppressedCount})")]
    internal static partial void LiveStateSendTimedOut(ILogger logger, long suppressedCount);

    [LoggerMessage(4003, LogLevel.Warning, "Disabled chat callback failed (suppressed since previous warning: {SuppressedCount})")]
    internal static partial void DisabledChatCallbackFailed(ILogger logger, Exception exception, long suppressedCount);

    [LoggerMessage(4004, LogLevel.Warning, "Disabled chat discard queue is full; the message remains replayable (suppressed since previous warning: {SuppressedCount})")]
    internal static partial void DisabledChatQueueFull(ILogger logger, long suppressedCount);

    [LoggerMessage(4005, LogLevel.Warning, "Discarded private-message acknowledgement failed (suppressed since previous warning: {SuppressedCount})")]
    internal static partial void DisabledChatAcknowledgementFailed(ILogger logger, Exception exception, long suppressedCount);

    [LoggerMessage(4006, LogLevel.Error, "Download engine instance failed; restarting supervisor loop (restart {RestartCount})")]
    internal static partial void EngineRestarting(ILogger logger, Exception exception, int restartCount);

    [LoggerMessage(4007, LogLevel.Warning, "Chat retention projection failed")]
    internal static partial void ChatRetentionProjectionFailed(ILogger logger, Exception exception);

    [LoggerMessage(4009, LogLevel.Information, "Removed expired history in {DurationMilliseconds} ms: {PrunedJobs} jobs, {PrunedSearchResults} results from {SearchesMarkedPruned} searches, {PrunedTransfers} transfers, {PrunedTransferAttempts} attempts and {PrunedChatMessages} chat messages")]
    internal static partial void PersistenceRetentionCompleted(ILogger logger, int prunedJobs, int prunedSearchResults, int searchesMarkedPruned, int prunedTransfers, int prunedTransferAttempts, int prunedChatMessages, long durationMilliseconds);

    [LoggerMessage(4010, LogLevel.Error, "Scheduled persistence retention failed")]
    internal static partial void PersistenceRetentionFailed(ILogger logger, Exception exception);

    [LoggerMessage(4024, LogLevel.Information, "Summarized {Days} days of transfer history for analytics in {DurationMilliseconds} ms")]
    internal static partial void TransferDaysSummarized(ILogger logger, int days, long durationMilliseconds);

    [LoggerMessage(4025, LogLevel.Error, "Summarizing transfer history for analytics failed; analytics read the unsummarized days directly")]
    internal static partial void TransferDaySummaryFailed(ILogger logger, Exception exception);

    [LoggerMessage(4012, LogLevel.Warning, "Request for {Feature} could not start because the feature is unavailable")]
    internal static partial void FeatureRequestUnavailable(ILogger logger, string feature);

    [LoggerMessage(4013, LogLevel.Error, "Historical state handoff failed for workflow {WorkflowId}; its retained history is unavailable")]
    internal static partial void PersistenceHandoffFailed(ILogger logger, Guid workflowId, Exception exception);

    [LoggerMessage(4014, LogLevel.Error, "Job projection retirement observer failed for workflow {WorkflowId}")]
    internal static partial void JobProjectionRetirementObserverFailed(ILogger logger, Guid workflowId, Exception exception);

    [LoggerMessage(4015, LogLevel.Warning, "Transfer totals read {ReadId} failed after {DurationMs} ms; groups={GroupCount}, suppressed={SuppressedCount}; file rows remain available")]
    internal static partial void TransferGroupReadFailed(ILogger logger, Exception exception,
        string readId, int groupCount, long durationMs, long suppressedCount);

    [LoggerMessage(4017, LogLevel.Warning, "Transfer scope totals read {ReadId} failed after {DurationMs} ms; direction={Direction}, suppressed={SuppressedCount}; file rows remain available")]
    internal static partial void TransferScopeTotalsReadFailed(ILogger logger, Exception exception,
        string readId, string direction, long durationMs, long suppressedCount);

    [LoggerMessage(4500, LogLevel.Warning, "Uploaded inputs are unavailable. Server-local and inline inputs remain available.")]
    internal static partial void InputArtifactUnavailable(ILogger logger, Exception? exception = null);

    [LoggerMessage(4501, LogLevel.Information, "Uploaded input file {ArtifactId} ({ByteCount} bytes) in {DurationMs} ms")]
    internal static partial void InputArtifactUploaded(ILogger logger, string artifactId, long durationMs, long byteCount);

    [LoggerMessage(4510, LogLevel.Warning, "Job Preview storage is unavailable; Review is disabled while direct Start remains available")]
    internal static partial void JobPreviewUnavailable(ILogger logger, Exception exception);

    [LoggerMessage(4511, LogLevel.Warning, "Job Preview maintenance was degraded; Review remains available")]
    internal static partial void JobPreviewMaintenanceDegraded(ILogger logger, Exception exception);

    [LoggerMessage(4512, LogLevel.Debug, "Job preview {PreviewId} expired")]
    internal static partial void JobPreviewExpired(ILogger logger, Guid previewId);

    [LoggerMessage(4514, LogLevel.Error, "Job Preview {PreviewId} planning worker failed to load its durable request")]
    internal static partial void JobPreviewWorkLoadFailed(ILogger logger, Exception exception, Guid previewId);

    [LoggerMessage(4515, LogLevel.Information, "Job preview {PreviewId}: {Outcome} in {DurationMs} ms ({NodeCount} entries, {ReadyCount} ready, {FailedCount} failed)")]
    internal static partial void JobPreviewCompleted(ILogger logger, Guid previewId, string outcome, long durationMs, int nodeCount, int readyCount, int failedCount);

    [LoggerMessage(4516, LogLevel.Error, "Job Preview {PreviewId} failed after {DurationMs} ms; nodes={NodeCount}")]
    internal static partial void JobPreviewFailed(ILogger logger, Exception exception, Guid previewId, long durationMs, int nodeCount);

    [LoggerMessage(4517, LogLevel.Debug, "Job Preview {PreviewId} completion observer failed")]
    internal static partial void JobPreviewObserverFailed(ILogger logger, Exception exception, Guid previewId);

    [LoggerMessage(4518, LogLevel.Warning, "Job Preview {PreviewId} accepted submission {SubmissionId} but its committed state could not be published")]
    internal static partial void JobPreviewCommitPublicationFailed(ILogger logger, Guid previewId, Guid submissionId);

    [LoggerMessage(4519, LogLevel.Information, "Submitted {SubmittedCount} of {RequestedCount} entries from job preview {PreviewId} in {DurationMs} ms ({RejectedCount} rejected, submission {SubmissionId})")]
    internal static partial void JobPreviewCommitted(ILogger logger, Guid previewId, Guid submissionId, long durationMs, int requestedCount, int submittedCount, int rejectedCount);

    [LoggerMessage(4520, LogLevel.Warning, "Job Preview {PreviewId} was released but artifact pin cleanup was degraded")]
    internal static partial void JobPreviewArtifactCleanupDegraded(ILogger logger, Exception exception, Guid previewId);

    [LoggerMessage(4532, LogLevel.Debug, "Opened search results view {ViewId} for job {JobId}")]
    internal static partial void SearchViewCreated(ILogger logger, Guid viewId, Guid jobId);

    [LoggerMessage(4533, LogLevel.Information, "Submitted {SubmittedCount} of {RequestedCount} selections from search view {ViewId} revision {ViewRevision} in {DurationMs} ms ({RejectedCount} rejected)")]
    internal static partial void SearchViewCommitted(ILogger logger, Guid viewId, long viewRevision, long durationMs, long requestedCount, long submittedCount, long rejectedCount);

    [LoggerMessage(4534, LogLevel.Debug, "Search results view {ViewId} revision {Revision}: {Outcome} after {DurationMs} ms ({PublicCount} public files, {LockedCount} locked files, {ProjectedCount} files in this view)")]
    internal static partial void SearchViewCompleted(ILogger logger, Guid viewId, string outcome, long durationMs, long revision, long publicCount, long lockedCount, long projectedCount);

    [LoggerMessage(4535, LogLevel.Error, "Search View {ViewId} completed with outcome Incomplete after projection failure")]
    internal static partial void SearchViewProjectionFailed(ILogger logger, Exception exception, Guid viewId);

    [LoggerMessage(4536, LogLevel.Warning, "Search View {ViewId} incomplete state could not be published; its last snapshot remains readable")]
    internal static partial void SearchViewIncompleteStateFailed(ILogger logger, Exception exception, Guid viewId);

    [LoggerMessage(4537, LogLevel.Debug, "Search View {ViewId} revision {Revision} observer failed")]
    internal static partial void SearchViewObserverFailed(ILogger logger, Exception exception, Guid viewId, long revision);

    [LoggerMessage(4538, LogLevel.Error, "Search View {ViewId} projection restoration failed with outcome Incomplete")]
    internal static partial void SearchViewRestoreFailed(ILogger logger, Exception exception, Guid viewId);

    [LoggerMessage(4541, LogLevel.Warning, "Search View {ViewId} could not publish its restoration outcome; its last snapshot remains readable")]
    internal static partial void SearchViewRestorePublicationFailed(ILogger logger, Exception exception, Guid viewId);

    [LoggerMessage(4542, LogLevel.Error, "Search View {ViewId} could not replay retrieval observation {ObservationId}")]
    internal static partial void SearchViewRetrievalReplayFailed(ILogger logger, Exception exception, Guid viewId, Guid observationId);

    [LoggerMessage(4557, LogLevel.Warning, "Private-message blocks were reloaded, but conversation status could not be refreshed; suppressedWarnings={SuppressedCount}")]
    internal static partial void PeerRestrictionStatusRefreshFailed(ILogger logger, Exception exception, long suppressedCount);

    [LoggerMessage(4560, LogLevel.Warning, "Transfer analytics accounting is unavailable; suppressedWarnings={SuppressedWarnings}")]
    internal static partial void TransferAccountingUnavailable(ILogger logger, Exception exception, int suppressedWarnings);

    [LoggerMessage(4562, LogLevel.Error, "Bulk transfer cancellation failed for transfer {TransferId}")]
    internal static partial void BulkTransferCancellationFailed(ILogger logger, Exception exception, Guid transferId);

    [LoggerMessage(4563, LogLevel.Warning, "Submission {SubmissionId} could not release its temporary input-artifact references")]
    internal static partial void SubmissionArtifactReleaseFailed(ILogger logger, Exception exception, Guid submissionId);

    [LoggerMessage(4565, LogLevel.Error, "Terminal transfer commit observer failed")]
    internal static partial void TerminalTransferCommitObserverFailed(ILogger logger, Exception exception);

    [LoggerMessage(4566, LogLevel.Information, "Submission commit {OperationId} completed in {DurationMs} ms")]
    internal static partial void SubmissionCommitCompleted(ILogger logger, Guid operationId, long durationMs);

    [LoggerMessage(4567, LogLevel.Information, "Workflow cancellation {WorkflowId} started")]
    internal static partial void WorkflowCancellationStarted(ILogger logger, Guid workflowId);

    [LoggerMessage(4568, LogLevel.Information, "Workflow cancellation {WorkflowId} completed in {DurationMs} ms; cancelled={CancelledCount}")]
    internal static partial void WorkflowCancellationCompleted(ILogger logger, Guid workflowId, long durationMs, int cancelledCount);

    [LoggerMessage(4569, LogLevel.Information, "Submission {SourceSubmissionId} rerun accepted as {SubmissionId} in {DurationMs} ms")]
    internal static partial void SubmissionRerunAccepted(ILogger logger, Guid sourceSubmissionId, Guid submissionId, long durationMs);
    [LoggerMessage(4570, LogLevel.Error, "Search source observer failed for source {SourceJobId}")]
    internal static partial void SearchSourceObserverFailed(ILogger logger, Exception exception, Guid sourceJobId);

    [LoggerMessage(4571, LogLevel.Debug, "Job Preview {PreviewId} timing: planning={PlanningMs} ms, capture={CaptureMs} ms, spool={SpoolMs} ms")]
    internal static partial void JobPreviewPlanningTiming(ILogger logger, Guid previewId, long planningMs, long captureMs, long spoolMs);

    [LoggerMessage(4572, LogLevel.Debug, "Job Preview {PreviewId} commit timing: resolve={ResolveMs} ms, materialize={MaterializeMs} ms, claim={ClaimMs} ms, queue={QueueMs} ms, publish={PublishMs} ms")]
    internal static partial void JobPreviewCommitTiming(ILogger logger, Guid previewId, long resolveMs, long materializeMs, long claimMs, long queueMs, long publishMs);

    [LoggerMessage(4573, LogLevel.Debug, "Search View {ViewId} revision {ViewRevision} commit timing: resolution={ResolutionMs} ms (choice={ChoiceMs} ms, plan={PlanMs} ms), handoff={HandoffMs} ms")]
    internal static partial void SearchViewCommitTiming(ILogger logger, Guid viewId, long viewRevision, long resolutionMs, long choiceMs, long planMs, long handoffMs);

    [LoggerMessage(4574, LogLevel.Debug, "Search View {ViewId} timing: projection={ProjectionMs} ms, publication={PublicationMs} ms")]
    internal static partial void SearchViewCompletionTiming(ILogger logger, Guid viewId, long projectionMs, long publicationMs);

    [LoggerMessage(4575, LogLevel.Debug, "Submission commit {OperationId} timing: lookup={LookupMs} ms, execution={ExecutionMs} ms, receipt-encoding={ReceiptEncodingMs} ms")]
    internal static partial void SubmissionCommitTiming(ILogger logger, Guid operationId, long lookupMs, long executionMs, long receiptEncodingMs);

    [LoggerMessage(4576, LogLevel.Debug, "Submission {SourceSubmissionId} rerun as {SubmissionId} timing: read={ReadMs} ms, materialize={MaterializeMs} ms, admission={AdmissionMs} ms")]
    internal static partial void SubmissionRerunTiming(ILogger logger, Guid sourceSubmissionId, Guid submissionId, long readMs, long materializeMs, long admissionMs);

    [LoggerMessage(4577, LogLevel.Warning, "API and web interface authentication is disabled; all reachable clients have operator access")]
    internal static partial void AuthenticationDisabled(ILogger logger);

    [LoggerMessage(4578, LogLevel.Information, "API and web interface authentication enabled for operator {Username}")]
    internal static partial void AuthenticationEnabled(ILogger logger, string username);

    [LoggerMessage(4580, LogLevel.Information, "API key {KeyId} created")]
    internal static partial void ApiKeyCreated(ILogger logger, Guid keyId);

    [LoggerMessage(4581, LogLevel.Information, "API key {KeyId} revoked")]
    internal static partial void ApiKeyRevoked(ILogger logger, Guid keyId);

    [LoggerMessage(4582, LogLevel.Debug, "Web interface login rejected from {Address}")]
    internal static partial void LoginRejected(ILogger logger, System.Net.IPAddress? address);

    [LoggerMessage(4583, LogLevel.Information, "Web interface login accepted from {Address}")]
    internal static partial void LoginAccepted(ILogger logger, System.Net.IPAddress? address);

    [LoggerMessage(4584, LogLevel.Information, "Web interface logout from {Address}")]
    internal static partial void Logout(ILogger logger, System.Net.IPAddress? address);

    [LoggerMessage(4585, LogLevel.Warning, "Could not determine source job availability; source links are hidden. Suppressed {SuppressedCount} similar warnings.")]
    internal static partial void SourceJobAvailabilityFailed(ILogger logger, Exception exception, long suppressedCount);

    [LoggerMessage(4587, LogLevel.Information, "Completed {Category} cleanup {OperationId} finished in {DurationMs} ms; submissions={SubmissionCount}, jobs={JobCount}, skipped={SkippedCount}")]
    internal static partial void CompletedJobsDeleted(ILogger logger, Guid operationId, CompletedJobCategory category, long durationMs, int submissionCount, int jobCount, int skippedCount);

    [LoggerMessage(4586, LogLevel.Information, "Submission {SubmissionId} deleted in {DurationMs} ms; jobs={JobCount}")]
    internal static partial void SubmissionDeleted(ILogger logger, Guid submissionId, long durationMs, int jobCount);

}
