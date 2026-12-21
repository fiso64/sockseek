import type { JobSummaryDto, TransferStateDto } from '../../api/types';
import { liveTransferPresentation } from '../transfers/model';
import { formatCount, formatCountWithNoun } from '../../app/format';
import { formatBytes } from '../presentation/items';

/** One count of a job's stage. */
export interface JobCount {
  text: string;
  /** The outcome it counts, coloured as that outcome's share of a progress bar. */
  tone?: 'complete' | 'skipped' | 'failed' | 'cancelled';
}

/** Summarize the current stage using only authoritative, bounded job facts. */
export function automaticJobCountStats(job: JobSummaryDto): JobCount[] {
  const stats = job.stats;
  const values: JobCount[] = [];
  const counted = (count: number | string, noun: string) => {
    values.push({ text: formatCountWithNoun(Number(count), noun) });
  };
  const terminal = job.lifecycle.lifecycleState === 'Terminal';
  const discovering = job.lifecycle.lifecycleState === 'AwaitingSelection' || job.lifecycle.lifecycleState === 'Running'
    && ['WaitingForSearchConcurrency', 'SearchRateLimited', 'Searching', 'SearchingWildcards', 'ProcessingSearchResults'].includes(job.lifecycle.activityPhase ?? '');
  const directory = job.display.kind === 'Album' || job.display.kind === 'RemoteDirectory';
  const noun = directory ? 'file' : job.display.kind === 'SongGroups' ? 'song'
    : job.display.kind === 'AlbumGroups' ? 'album' : job.display.kind === 'JobList' ? 'job' : null;

  if (discovering && (job.display.kind === 'Song' || job.display.kind === 'Album')) {
    const count = job.display.kind === 'Song' ? stats?.candidateCount : stats?.folderCount;
    if (count != null && Number(count) > 0) counted(count, job.display.kind === 'Song' ? 'candidate' : 'candidate folder');
  } else if (noun && stats) {
    const total = stats.memberCount ?? (directory ? stats.fileCount : null);
    const finished = stats.completedMemberCount;
    // Zero before discovery finishes is not an empty download plan.
    if (total != null && (Number(total) > 0 || job.display.kind === 'JobList'
      || terminal && job.lifecycle.terminalOutcome === 'Succeeded')) {
      const showProgress = finished != null && Number(total) > 0
        && (terminal ? Number(finished) < Number(total) : job.lifecycle.lifecycleState !== 'Pending');
      if (showProgress) {
        values.push({ text: `${formatCount(finished)} / ${formatCountWithNoun(total, noun)} finished` });
      } else counted(total, noun);
    }
    if (job.lifecycle.lifecycleState !== 'Pending') {
      // A success count equal to the finished count restates it; show the
      // breakdown only when finished members differ in outcome.
      const outcome = (count: number, label: string, tone?: JobCount['tone']) => {
        if (count > 0) values.push({ text: `${formatCount(count)} ${label}`, tone });
      };
      const success = (count: number, label: string) => {
        if (count !== Number(finished)) outcome(count, label, 'complete');
      };
      if (directory) {
        success(Number(stats.downloadedMemberCount), 'downloaded');
        success(Number(stats.reusedMemberCount), 'reused');
      } else if (finished != null && stats.failedMemberCount != null && stats.skippedMemberCount != null) {
        // These are mutually exclusive terminal categories. "Succeeded" does
        // not imply every nested job performed a file transfer.
        success(Number(finished) - Number(stats.failedMemberCount) - Number(stats.skippedMemberCount), 'succeeded');
      }
      outcome(Number(stats.skippedMemberCount), 'skipped', 'skipped');
      // The server's failure aggregate includes cancellations and partial outcomes.
      outcome(Number(stats.failedMemberCount), 'unsuccessful', 'failed');
    }
  } else if ((job.display.kind === 'RemoteFile' || job.display.kind === 'Song') && stats?.knownBytes != null) {
    values.push({ text: formatBytes(Number(stats.knownBytes)) });
  } else if (job.display.kind === 'RetrieveFolder' && stats?.newFilesFoundCount != null
    && (terminal || Number(stats.newFilesFoundCount) > 0)) {
    counted(stats.newFilesFoundCount, 'new file');
  }

  return values;
}

/**
 * The one number a job row shows: how far it got while that matters, its size
 * or extent once it succeeded, nothing once cancelled or skipped. The full
 * breakdown stays in automaticJobCountStats for the row's hover and the detail view.
 */
export function jobRowFact(job: JobSummaryDto): string {
  const stats = job.stats;
  if (!stats) return '';
  const { lifecycleState: state, terminalOutcome: outcome } = job.lifecycle;
  const kind = job.display.kind;
  if (kind === 'RemoteFile') return stats.knownBytes != null ? formatBytes(Number(stats.knownBytes)) : '';
  // A song is its one file: its size while it downloads and once it has, as an album shows.
  if (kind === 'Song') return stats.knownBytes != null && (state !== 'Terminal' || outcome === 'Succeeded')
    ? formatBytes(Number(stats.knownBytes)) : '';
  if (kind === 'RetrieveFolder') return stats.newFilesFoundCount != null && (state === 'Terminal' || Number(stats.newFilesFoundCount) > 0)
    ? formatCountWithNoun(stats.newFilesFoundCount, 'new file') : '';
  const directory = kind === 'Album' || kind === 'RemoteDirectory';
  const noun = directory ? 'file' : kind === 'SongGroups' ? 'song' : kind === 'AlbumGroups' ? 'album' : kind === 'JobList' ? 'job' : null;
  const total = Number(stats.memberCount ?? (directory ? stats.fileCount : NaN));
  // Zero before discovery finishes is not an empty download plan; the status says what it is doing.
  if (!noun || !Number.isFinite(total) || total <= 0 && kind !== 'JobList'
    || state === 'Running' && ['WaitingForSearchConcurrency', 'SearchRateLimited', 'Searching', 'SearchingWildcards', 'ProcessingSearchResults'].includes(job.lifecycle.activityPhase ?? '')) return '';
  if (state !== 'Terminal') return state === 'Running'
    ? `${formatCount(Number(stats.completedMemberCount ?? 0))} / ${formatCount(total)}` : formatCountWithNoun(total, noun);
  if (outcome === 'Succeeded') return directory && Number(stats.knownBytes) > 0 ? formatBytes(Number(stats.knownBytes)) : formatCountWithNoun(total, noun);
  if (outcome !== 'Failed' && outcome !== 'PartialSuccess') return '';
  // The failure aggregate includes cancellations, so what remains of the finished work succeeded.
  const succeeded = Math.max(0, Number(stats.completedMemberCount ?? 0) - Number(stats.failedMemberCount ?? 0));
  return `${formatCount(succeeded)} / ${formatCount(total)}`;
}

/** A row's progress: a folder's or batch's own, or the file a single-file job is receiving. */
export function jobRowProgressPercent(job: JobSummaryDto, transfer?: TransferStateDto): number | undefined {
  return automaticJobProgressPercent(job)
    ?? (transfer && !transfer.status.isTerminal ? liveTransferPresentation(transfer).progressPercent : undefined);
}

export function automaticJobProgressPercent(job: JobSummaryDto): number | undefined {
  if (job.lifecycle.lifecycleState === 'Terminal') return undefined;
  const stats = job.stats;
  if (!stats) return undefined;
  if ((job.display.kind === 'Album' || job.display.kind === 'RemoteDirectory')
    && stats.progressPercent != null && Number.isFinite(Number(stats.progressPercent)))
    return Math.max(0, Math.min(100, Number(stats.progressPercent)));
  if (!['Album', 'RemoteDirectory', 'SongGroups', 'AlbumGroups', 'JobList'].includes(job.display.kind ?? ''))
    return undefined;
  const total = Number(stats.memberCount);
  const completed = Number(stats.completedMemberCount);
  if (stats.memberCount == null || stats.completedMemberCount == null || !Number.isFinite(total)
    || !Number.isFinite(completed) || total <= 0) return undefined;
  return Math.max(0, Math.min(100, completed / total * 100));
}

export interface SearchJobStat {
  count: number;
  label: string;
}

/** Job lists show collected facts; projection/group counts belong to the results view. */
export function searchJobStats(job: JobSummaryDto): SearchJobStat[] {
  const files = job.discovery.publicFileCount ?? job.discovery.rawResultCount;
  const peers = job.discovery.observedPeerCount;
  const counts = [
    { count: files, label: files === 1 ? 'file' : 'files' },
    { count: job.discovery.lockedFileCount, label: 'locked' },
    { count: peers, label: peers === 1 ? 'peer' : 'peers' },
  ];
  return counts.filter((item): item is { count: number; label: string } => item.count != null);
}
