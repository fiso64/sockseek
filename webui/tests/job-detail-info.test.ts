import { jobSummary } from './job-fixture';
import { expect, it } from 'vitest';
import { jobDetailInfo, jobRequestFacts } from '../src/domains/jobs/detail-info';
import type { JobSummaryDto, Schema } from '../src/api/types';
import { jobOutcomeDetail, jobStatusClass, jobStatusLabel, jobTransferTone } from '../src/domains/jobs/status';
import { searchJobStats } from '../src/domains/jobs/list-stats';

it('keeps unknown search counts absent while preserving explicit zero and public counts', () => {
  expect(searchJobStats(jobSummary())).toEqual([]);
  expect(searchJobStats(jobSummary({ discovery: { publicFileCount: 5, lockedFileCount: 0 } }))).toEqual([{ count: 5, label: 'files' }, { count: 0, label: 'locked' }]);
  expect(searchJobStats(jobSummary({ discovery: { observedPeerCount: 2 } }))).toEqual([{ count: 2, label: 'peers' }]);
  expect(searchJobStats(jobSummary({ discovery: { publicFileCount: 1, lockedFileCount: 0, observedPeerCount: 1 } })))
    .toEqual([{ count: 1, label: 'file' }, { count: 0, label: 'locked' }, { count: 1, label: 'peer' }]);
  for (const projection of ['Track', 'Album'] as const) {
    expect(searchJobStats(jobSummary({ display: { kind: 'Search', searchDefaultProjection: projection, searchGroupResults: true }, discovery: { publicFileCount: 5, observedPeerCount: 2 } })))
      .toEqual([{ count: 5, label: 'files' }, { count: 2, label: 'peers' }]);
  }
});

it('names the length a song was asked for with', () => {
  const facts = (query: object, required: object) => jobRequestFacts({ kind: 'Song', query, ...required } as Schema<'JobPayloadDto'>, 'Album');
  expect(facts({ length: 248 }, { lengthTolerance: 3 })).toEqual(['Album', '4:08 ±3 s']);
  expect(facts({ length: 342 }, { lengthTolerance: 3, minLength: 224, maxLength: 342 })).toEqual(['Album', '3:44–5:42 ±3 s']);
  expect(facts({}, { minLength: 224 })).toEqual(['Album', 'at least 3:44']);
  expect(facts({}, {})).toEqual(['Album']);
});

it('shares prototype lifecycle labels without presenting skipped jobs as failed', () => {
  expect(jobStatusLabel(jobSummary({ lifecycle: { lifecycleState: 'Terminal', terminalOutcome: 'Succeeded' } }))).toBe('Complete');
  expect(jobStatusClass(jobSummary({ lifecycle: { lifecycleState: 'Terminal', terminalOutcome: 'Skipped' } }))).toBe('skipped');
  expect(jobStatusClass(jobSummary({ lifecycle: { lifecycleState: 'Terminal', terminalOutcome: 'PartialSuccess' } }))).toBe('partial');
  expect(jobStatusLabel(jobSummary({ display: { kind: 'Song' }, lifecycle: { lifecycleState: 'Running', activityPhase: 'Downloading' } }))).toBe('Downloading');
  expect(jobStatusLabel(jobSummary({ lifecycle: { lifecycleState: 'AwaitingSelection' } }))).toBe('Awaiting selection');
  expect(jobTransferTone(jobSummary({ lifecycle: { lifecycleState: 'Terminal', terminalOutcome: 'Succeeded' } }))).toBe('complete');
  expect(jobTransferTone(jobSummary({ lifecycle: { lifecycleState: 'Terminal', terminalOutcome: 'Cancelled' } }))).toBe('cancelled');
  expect(jobTransferTone(jobSummary({ lifecycle: { lifecycleState: 'Terminal', terminalOutcome: 'Failed' } }))).toBe('failed');
  expect(jobTransferTone(jobSummary({ lifecycle: { lifecycleState: 'Terminal', terminalOutcome: 'PartialSuccess' } }))).toBe('partial');
  expect(jobTransferTone(jobSummary({ lifecycle: { lifecycleState: 'Terminal', terminalOutcome: 'Skipped' } }))).toBeUndefined();
  expect(jobTransferTone(jobSummary({ lifecycle: { lifecycleState: 'Running' } }))).toBe('active');
});

it('leaves a successful download to its content card, but explains one without content', () => {
  const song = { kind: 'Song', query: { artistMaybeWrong: false }, candidateCount: 0,
    file: { reused: false, bytesTransferred: 10, downloadPath: '/music/song.flac' } } satisfies Schema<'JobPayloadDto'>;
  for (const kind of ['Song', 'Album', 'RemoteFile', 'RemoteDirectory'] as const)
    expect(jobDetailInfo(jobSummary({ display: { kind }, lifecycle: { lifecycleState: 'Terminal', terminalOutcome: 'Succeeded' } }), null, true)).toBeNull();
  expect(jobDetailInfo(jobSummary({ display: { kind: 'Song' }, lifecycle: { lifecycleState: 'Terminal', terminalOutcome: 'Succeeded' } }), { ...song, file: { reused: false, bytesTransferred: 0 } }, false)!.message).toBeTruthy();
  // Unsuccessful downloads keep the ledger, without the counts their content card shows.
  const failed = jobDetailInfo(jobSummary({ display: { kind: 'Song' }, stats: { knownBytes: 10 }, lifecycle: { lifecycleState: 'Terminal', terminalOutcome: 'Failed' } }), song, true)!;
  expect(failed.counts).toEqual([]);
  expect(failed.facts).toEqual([]);
});

it('explains a job that matched nothing with the recorded reason and what each condition rejected', () => {
  const explanation = '58 results found, but none matched.';
  const failed = jobSummary({ display: { kind: 'Song' }, lifecycle: { lifecycleState: 'Terminal', terminalOutcome: 'Failed', failureReason: 'NoMatchingResults', failureMessage: explanation } });
  const song = { kind: 'Song', query: { artistMaybeWrong: false }, candidateCount: 0, file: { reused: false, bytesTransferred: 0 },
    rejections: [{ reason: 'Format', count: 41 }, { reason: 'FolderBelowMinimumTracks', count: 1 }] } satisfies Schema<'JobPayloadDto'>;
  const info = jobDetailInfo(failed, song, false)!;
  expect(info.message).toBe(explanation);
  expect(info.rejections).toHaveLength(2);
  // The list entry keeps its short reason.
  expect(jobOutcomeDetail(failed)).not.toBe(explanation);
  expect(jobDetailInfo(failed, { ...song, rejections: null }, false)!.rejections).toEqual([]);
});

it('shows a successful collection\'s skipped members without turning them or missing totals into a warning', () => {
  for (const kind of ['JobList', 'SongGroups', 'AlbumGroups'] as const) {
    const unknown = jobDetailInfo(jobSummary({ display: { kind }, lifecycle: { lifecycleState: 'Terminal', terminalOutcome: 'Succeeded' } }), null, false)!;
    expect(unknown.message).toBe('');
    expect(unknown.note).toBeUndefined();
    const skipped = jobDetailInfo(jobSummary({ stats: { memberCount: 6, completedMemberCount: 6, failedMemberCount: 0, skippedMemberCount: 1 }, display: { kind }, lifecycle: { lifecycleState: 'Terminal', terminalOutcome: 'Succeeded' } }), null, false)!;
    expect(skipped.message).toBe('');
    expect(skipped.counts.map(count => count.text)).toContain('1 skipped');
    expect(skipped.progress?.segments.map(segment => segment.tone)).toEqual(['complete', 'skipped']);
  }
});

it('splits authoritative collection progress by outcome, and keeps the split after termination', () => {
  for (const kind of ['JobList', 'SongGroups', 'AlbumGroups'] as const) {
    const job: JobSummaryDto = jobSummary({ stats: { memberCount: 100, completedMemberCount: 90, failedMemberCount: 5, skippedMemberCount: 2 }, display: { kind }, lifecycle: { lifecycleState: 'Running', activityPhase: 'RunningChildren' } });
    const split = { total: 100, completed: 90, segments: [{ tone: 'complete', percent: 83 }, { tone: 'skipped', percent: 2 }, { tone: 'failed', percent: 5 }] };
    expect(jobDetailInfo(job, null, false)!.progress).toEqual(split);
    const stopped = jobDetailInfo(jobSummary({ lifecycle: { lifecycleState: 'Terminal', terminalOutcome: 'PartialSuccess', failureReason: 'ChildJobsFailed', failureMessage: 'Some entries did not finish successfully.' } }, job), null, false)!;
    expect(stopped.progress).toEqual(split);
    expect(stopped.message).toBe(''); // Authoritative outcome counts already explain this.
    expect(stopped.counts).toContainEqual({ text: '83 succeeded', tone: 'complete' });
    expect(stopped.counts).toContainEqual({ text: '5 unsuccessful', tone: 'failed' });
  }
  // Without outcome totals a running collection shows only how many finished.
  const running = jobSummary({ stats: { memberCount: 4, completedMemberCount: 1 }, display: { kind: 'JobList' }, lifecycle: { lifecycleState: 'Running', activityPhase: 'RunningChildren' } });
  expect(jobDetailInfo(running, null, false)!.progress).toEqual({ total: 4, completed: 1, segments: [{ tone: 'active', percent: 25 }] });
});

it('does not infer missing outcomes or progress from absent totals', () => {
  const info = jobDetailInfo(jobSummary({ stats: { memberCount: 100 }, display: { kind: 'JobList' }, lifecycle: { lifecycleState: 'Terminal', terminalOutcome: 'PartialSuccess' } }), null, false)!;
  expect(info.progress).toBeUndefined();
  expect(info.note).toBeTruthy();
  expect(info.counts.map(count => count.text)).toEqual(['100 jobs']);
});

it('keeps skip provenance and the existing path together', () => {
  const info = jobDetailInfo(jobSummary({ display: { kind: 'Song' }, lifecycle: { lifecycleState: 'Terminal', terminalOutcome: 'Skipped', skipReason: 'AlreadyExists' } }), {
    kind: 'Song', query: { artistMaybeWrong: false }, candidateCount: 0,
    file: { reused: false, bytesTransferred: 0, existingFileSource: 'Library', downloadPath: '/music/song.flac' },
  }, false)!;
  expect(info.facts).toEqual([{ label: 'Existing path', value: '/music/song.flac' }]);
  expect(info.message).toBeTruthy();
  expect(info.progress).toBeUndefined();
});

it('preserves the import failure and input without adding generic failure explanations', () => {
  const info = jobDetailInfo(jobSummary({ display: { kind: 'Extract' }, lifecycle: { lifecycleState: 'Terminal', terminalOutcome: 'Failed', failureMessage: 'Invalid row 4', hasFailureDetail: true } }),
  { kind: 'Extract', inputType: 'CSV', input: '/lists/input.csv' }, false)!;
  expect(info.message).toBe('Invalid row 4');
  expect(info.facts).toEqual([{ label: 'Input', value: '/lists/input.csv' }]);
  expect(info.counts).toEqual([]);
});
