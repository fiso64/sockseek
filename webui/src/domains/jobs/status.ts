import type { JobSummaryDto, Schema, TransferStateDto } from '../../api/types';
import { transferPhaseLabel, type TransferPresentation } from '../presentation/items';
import { formatCountWithNoun } from '../../app/format';

const resumeTimeFormat = new Intl.DateTimeFormat(undefined, { hour: '2-digit', minute: '2-digit', second: '2-digit' });
const recordedDateFormat = new Intl.DateTimeFormat(undefined, { dateStyle: 'medium' });

/** File/folder cards use the same activity and outcome colours as transfer history. */
export function jobTransferTone(job: JobSummaryDto | null | undefined): TransferPresentation['tone'] {
  if (!job || job.lifecycle.lifecycleState === 'Pending') return undefined;
  if (job.lifecycle.lifecycleState !== 'Terminal') return 'active';
  switch (job.lifecycle.terminalOutcome) {
    case 'Succeeded': return 'complete';
    case 'Cancelled': return 'cancelled';
    case 'Failed': return 'failed';
    case 'PartialSuccess': return 'partial';
    default: return undefined;
  }
}

/** A single-file job's own transfer names what its download is doing. */
export function jobStatusLabel(job: JobSummaryDto, transfer?: TransferStateDto): string {
  if (job.lifecycle.lifecycleState === 'Terminal') {
    switch (job.lifecycle.terminalOutcome) {
      case 'Succeeded': return 'Complete';
      case 'PartialSuccess': return 'Partial';
      case 'Failed': return 'Failed';
      case 'Skipped': return 'Skipped';
      case 'Cancelled': return 'Cancelled';
      default: return 'Finished';
    }
  }
  if (job.lifecycle.lifecycleState === 'AwaitingSelection') return 'Awaiting selection';
  if (job.lifecycle.lifecycleState !== 'Running') return 'Pending';
  return jobActivityLabel(job.lifecycle, job.display.kind, transfer);
}

type JobLifecycle = JobSummaryDto['lifecycle'];

/** What a running job is doing, as its status badge says it. */
export function jobActivityLabel(lifecycle: JobLifecycle, kind: JobSummaryDto['display']['kind'], transfer?: TransferStateDto): string {
  switch (lifecycle.activityPhase) {
    case 'WaitingForSearchConcurrency': return 'Waiting to search';
    case 'SearchRateLimited': return lifecycle.activityUntilUtc
      ? `Search resumes at ${resumeTimeFormat.format(new Date(lifecycle.activityUntilUtc))}`
      : 'Search rate limited';
    case 'Searching': return 'Searching';
    case 'SearchingWildcards': return 'Trying wildcards';
    case 'ProcessingSearchResults': return kind === 'Search' ? 'Preparing results' : 'Choosing results';
    case 'Extracting': return 'Importing';
    case 'Downloading': return transfer && !transfer.status.isTerminal
      ? transferPhaseLabel(transfer.status.phase, 'download', transfer.identity.source === 'Fallback') : 'Downloading';
    case 'RetrievingFolder': return 'Reading folder';
    case 'RunningChildren': return 'Running';
    case 'Organizing': return 'Organizing files';
    case 'RunningOnComplete': return 'Running completion command';
    case 'RunningFallback': return 'Running fallback';
    case 'SearchingFallback': return 'Searching fallback';
    case 'DownloadingFallback': return 'Downloading fallback';
    case 'ProcessingFallback': return 'Processing fallback';
    default: return 'Running';
  }
}

/** A running job's badge class. Waiting and downloading are steady states; only other work spins. */
export function jobActivityClass(lifecycle: JobLifecycle, kind: JobSummaryDto['display']['kind'], transfer?: TransferStateDto): string {
  switch (lifecycle.activityPhase) {
    case 'WaitingForSearchConcurrency':
    case 'SearchRateLimited':
      return 'pending';
    case 'Downloading':
      return !transfer?.status.isTerminal && transfer?.status.phase.startsWith('Queued') ? 'pending' : 'downloading';
    case 'DownloadingFallback':
      return 'downloading';
    default:
      return kind === 'Search' ? 'searching' : 'receiving';
  }
}

/** Reasons supplement the status badge; stale discovery counts do not describe an outcome. */
export function jobOutcomeDetail(job: JobSummaryDto): string {
  if (job.lifecycle.lifecycleState !== 'Terminal') return '';
  if (job.lifecycle.terminalOutcome === 'Skipped') {
    const reason = jobSkipExplanation(job);
    return reason === 'Skipped' ? '' : reason;
  }
  if (job.lifecycle.terminalOutcome === 'Succeeded') {
    if (job.display.kind === 'Extract' && !job.relationships.resultJobId) return 'No job produced';
    return '';
  }
  if (job.lifecycle.terminalOutcome === 'Cancelled') {
    switch (job.lifecycle.cancellationSource) {
      case 'ParentJob': return 'Parent job cancelled';
      case 'UserRequestedJob': return 'Cancelled by you';
      case 'UserRequestedWorkflow': return 'Workflow cancelled';
      case 'UserRequestedAllJobs': return 'All jobs cancelled';
      case 'InternalEngine': return 'Cancelled by the engine';
      default: return '';
    }
  }
  if (job.lifecycle.terminalOutcome !== 'Failed' && job.lifecycle.terminalOutcome !== 'PartialSuccess') return '';
  // Use concise reasons for known failures; preserve the owner's explanation
  // for transfer/extractor failures that cannot be explained by an enum alone.
  switch (job.lifecycle.failureReason) {
    case 'NoSearchResults': return 'No search results';
    case 'NoMatchingResults': return 'No matching results';
    case 'InvalidSearchString': return 'Invalid search query';
    case 'Interrupted': return 'Interrupted';
    case 'ChildJobsFailed':
      if (Number(job.stats?.failedMemberCount) > 0) return '';
      break;
  }
  return job.lifecycle.failureMessage?.trim() || (job.lifecycle.failureReason === 'AllDownloadsFailed' ? 'All downloads failed'
    : job.lifecycle.failureReason === 'DownloadFailed' ? 'Download failed'
    : job.lifecycle.failureReason === 'OutOfDownloadRetries' ? 'Download retries exhausted'
    : job.lifecycle.failureReason === 'ExtractionFailed' ? 'Import failed' : '');
}

const rejectionReasons: Record<Schema<'ResultRejection'>, string> = {
  None: '',
  Format: 'wrong format',
  Length: 'length outside tolerance',
  Bitrate: 'bitrate outside range',
  SampleRate: 'sample rate outside range',
  BitDepth: 'bit depth outside range',
  StrictTitle: 'title not in filename',
  StrictArtist: 'artist not in path',
  StrictAlbum: 'album not in folder name',
  User: 'peer not allowed',
  Locked: 'locked',
  IgnoredPeer: 'peer ignored after failed downloads',
  FolderBelowMinimumTracks: 'too few tracks',
  FolderAboveMaximumTracks: 'too many tracks',
  FolderMissingRequiredTracks: 'missing required tracks',
  FolderQuality: 'tracks outside the format or quality conditions',
};

/** Why nothing matched, one line per condition: "41 files: wrong format". Empty unless the job failed for that reason. */
export function rejectionLines(payload: Schema<'JobPayloadDto'> | null | undefined): string[] {
  const rejections = payload?.kind === 'Song' || payload?.kind === 'Album' ? payload.rejections ?? [] : [];
  return rejections.map(({ reason, count }) =>
    `${formatCountWithNoun(count, reason.startsWith('Folder') ? 'folder' : 'file')}: ${rejectionReasons[reason]}`);
}

export function jobStatusClass(job: JobSummaryDto, transfer?: TransferStateDto): string {
  if (job.lifecycle.lifecycleState !== 'Terminal') {
    if (job.lifecycle.lifecycleState === 'Pending') return 'pending';
    return jobActivityClass(job.lifecycle, job.display.kind, transfer);
  }
  switch (job.lifecycle.terminalOutcome) {
    case 'Succeeded': return 'complete';
    case 'Cancelled': return 'cancelled';
    case 'Skipped': return 'skipped';
    case 'PartialSuccess': return 'partial';
    default: return 'failed';
  }
}

/** The file or folder a job downloads. */
export function jobOutput(payload: Schema<'JobDetailDto'>['payload']) {
  return payload?.kind === 'Song' || payload?.kind === 'RemoteFile' ? payload.file
    : payload?.kind === 'Album' || payload?.kind === 'RemoteDirectory' ? payload.directory : null;
}

/** Describe the execution decision, without claiming an occupied path has equivalent content. */
export function jobSkipExplanation(job: JobSummaryDto | null | undefined,
  output?: { existingFileSource?: Schema<'ServerExistingFileSource'> | null; recordedAtUtc?: string | null } | null): string {
  if (job?.lifecycle.terminalOutcome !== 'Skipped') return '';
  switch (output?.existingFileSource) {
    // The record says it was downloaded, not that the files are still where they were.
    case 'DownloadRecord': return output.recordedAtUtc
      ? `Downloaded before, on ${recordedDateFormat.format(new Date(output.recordedAtUtc))}` : 'Downloaded before';
    case 'CompletionHistory': return 'Recorded as downloaded by an earlier run of this list';
    case 'Library': return 'Matching music found in a local directory';
    case 'Destination': return 'Destination already exists';
  }
  switch (job.lifecycle.skipReason) {
    case 'NotFoundLastTime': return 'Not found during a previous search';
    case 'Manual': return 'Skipped manually';
    case 'AlreadyExists': return 'Already exists';
    default: return 'Skipped';
  }
}
