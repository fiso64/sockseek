import type { JobSummaryDto, Schema } from '../../api/types';
import { formatCountWithNoun, humanizeStateValue } from '../../app/format';
import { formatLength } from '../presentation/items';
import { automaticJobCountStats, type JobCount } from './list-stats';
import { jobOutcomeDetail, jobOutput, jobSkipExplanation, jobStatusLabel, rejectionLines } from './status';

/** What a request asked for beyond its name, as the detail heading lists it when known. */
export function jobRequestFacts(payload: Schema<'JobPayloadDto'> | null | undefined, album: string | null): string[] {
  if (payload?.kind === 'Song') {
    const facts = album ? [album] : [];
    const length = Number(payload.query.length ?? 0), min = Number(payload.minLength ?? 0), max = Number(payload.maxLength ?? 0);
    const wanted = min > 0 && max > 0 ? min === max ? formatLength(min) : `${formatLength(min)}–${formatLength(max)}`
      : min > 0 ? `at least ${formatLength(min)}` : max > 0 ? `at most ${formatLength(max)}` : length > 0 ? formatLength(length) : null;
    // The conditions are those the search required; they are known once the job has searched.
    if (wanted) facts.push(payload.lengthTolerance == null ? wanted : `${wanted} ±${payload.lengthTolerance} s`);
    return facts;
  }
  if (payload?.kind === 'Album') {
    const min = payload.minTrackCount == null ? null : Number(payload.minTrackCount);
    const max = payload.maxTrackCount == null ? null : Number(payload.maxTrackCount);
    if (min != null && max != null) return [min === max ? formatCountWithNoun(min, 'track') : `${min}–${max} tracks`];
    if (min != null) return [`at least ${formatCountWithNoun(min, 'track')}`];
    if (max != null) return [`at most ${formatCountWithNoun(max, 'track')}`];
  }
  return [];
}

export interface JobDetailInfo {
  message: string;
  facts: { label: string; value: string; peer?: boolean }[];
  counts: JobCount[];
  /** Why no result matched, when that is how the job failed. */
  rejections: string[];
  note?: string;
  /** How a collection's members finished so far: each outcome's share of all members. */
  progress?: { completed: number; total: number; segments: { tone: 'complete' | 'skipped' | 'failed' | 'cancelled' | 'active'; percent: number }[] };
}

/** What the job page's outcome ledger shows: the job's own facts beside its content. A content card carries a
 * successful download's status and its own counts, so only collections, and jobs without content, always have a ledger.
 * Imports/retrievals have no content card, so keep their input. Never derive totals from the currently loaded child page.
 */
export function jobDetailInfo(job: JobSummaryDto, payload: Schema<'JobPayloadDto'> | null | undefined,
  hasContent: boolean): JobDetailInfo | null {
  const terminal = job.lifecycle.lifecycleState === 'Terminal';
  const succeeded = job.lifecycle.terminalOutcome === 'Succeeded';
  const collection = ['JobList', 'SongGroups', 'AlbumGroups'].includes(job.display.kind ?? '');
  const stats = job.stats;
  const countsKnown = stats?.completedMemberCount != null && stats.failedMemberCount != null
    && stats.skippedMemberCount != null;
  if (succeeded && hasContent && !collection) return null;
  const info: JobDetailInfo = { message: '', facts: [], counts: collection || !hasContent ? automaticJobCountStats(job) : [], rejections: rejectionLines(payload) };
  const childFailuresCounted = job.lifecycle.failureReason === 'ChildJobsFailed' && Number(stats?.failedMemberCount) > 0;
  if (terminal && !succeeded) {
    // Lists show the short reason; the ledger has room for the owner's full
    // explanation when one was recorded.
    const concise = childFailuresCounted && collection ? '' : jobOutcomeDetail(job);
    const failed = job.lifecycle.terminalOutcome === 'Failed' || job.lifecycle.terminalOutcome === 'PartialSuccess';
    info.message = concise && failed && job.lifecycle.failureMessage?.trim() || concise;
  }

  if (collection) {
    // The unsuccessful aggregate includes cancellations: a cancelled collection's members were mostly cancelled with it, not failed.
    const cancelled = job.lifecycle.terminalOutcome === 'Cancelled';
    if (cancelled) info.counts = info.counts.map(count => count.tone === 'failed' ? { ...count, tone: 'cancelled' } : count);
    if (stats?.memberCount != null && stats.completedMemberCount != null && Number(stats.memberCount) > 0 && (!terminal || countsKnown)) {
      const total = Number(stats.memberCount), completed = Number(stats.completedMemberCount);
      const failed = Number(stats.failedMemberCount), skipped = Number(stats.skippedMemberCount);
      // Without the outcome totals a running bar still shows how many finished.
      const shares = countsKnown
        ? [['complete', completed - failed - skipped], ['skipped', skipped], [cancelled ? 'cancelled' : 'failed', failed]] as const
        : [['active', completed]] as const;
      info.progress = { total, completed, segments: shares.filter(([, count]) => count > 0)
        .map(([tone, count]) => ({ tone, percent: Math.max(0, Math.min(100, count / total * 100)) })) };
    }
    if (terminal && !succeeded && !countsKnown) info.note = 'Outcome totals are unavailable; the loaded jobs may be only part of this collection.';
  }

  const output = jobOutput(payload);
  const skipped = terminal && job.lifecycle.terminalOutcome === 'Skipped';
  if (skipped) {
    info.message = jobSkipExplanation(job, output);
    if (output?.downloadPath) info.facts.push({ label: output.existingFileSource === 'DownloadRecord' ? 'Downloaded to' : 'Existing path', value: output.downloadPath });
  }
  if (payload?.kind === 'Extract') {
    info.facts.push({ label: 'Input', value: payload.input });
    if (!info.message && terminal && !payload.resultJobId) info.message = 'The source did not produce any jobs.';
  } else if (payload?.kind === 'RetrieveFolder') {
    info.facts.push({ label: 'From', value: payload.username, peer: true }, { label: 'Folder', value: payload.folderPath });
    if (terminal && !info.message && payload.retrievalOutcome !== 'Completed' && payload.retrievalOutcome !== 'None') info.message = humanizeStateValue(payload.retrievalOutcome);
  } else if (payload?.kind === 'Generic' && payload.text !== job.display.itemName && payload.text !== info.message) {
    info.facts.push({ label: 'Detail', value: payload.text });
  }

  if (terminal && !hasContent && !info.message && !collection && !skipped) {
    if (payload?.kind === 'Song' || payload?.kind === 'RemoteFile') info.message = 'This job has no downloaded file to show.';
    if (payload?.kind === 'Album') info.message = 'This job has no downloaded folder to show.';
  }
  // An empty successful collection is useful information, not a missing result.
  if (collection && terminal && Number(stats?.memberCount) === 0 && stats?.memberCount != null && !info.message)
    info.message = `No ${job.display.kind === 'SongGroups' ? 'songs' : job.display.kind === 'AlbumGroups' ? 'albums' : 'jobs'} were produced.`;
  // The label already conveys the state; diagnostics remain in its modal.
  if (info.message === jobStatusLabel(job)) info.message = '';
  return info;
}
