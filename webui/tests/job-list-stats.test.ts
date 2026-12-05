import { jobSummary } from './job-fixture';
import { nestedPageSize } from '../api-defaults';
import { expect, test, vi } from 'vitest';
import { JobListController, jobsTabQuery } from '../src/domains/jobs/job-list.svelte';
import type { DaemonLiveClient } from '../src/api/live';
import type { JobSummaryDto, Schema } from '../src/api/types';
import { automaticJobProgressPercent, jobRowFact } from '../src/domains/jobs/list-stats';
import { jobOutcomeDetail } from '../src/domains/jobs/status';

function row(kind: JobSummaryDto['display']['kind'], stats?: JobSummaryDto['stats'], lifecycleState?: JobSummaryDto['lifecycle']['lifecycleState']): JobSummaryDto {
  return jobSummary({ stats, display: { kind }, lifecycle: { lifecycleState: lifecycleState ?? 'Running' } });
}

test('shows one fact per row: progress while running, extent while waiting', () => {
  expect(jobRowFact(row('JobList', { memberCount: 12, completedMemberCount: 8, failedMemberCount: 1 }))).toBe('8 / 12');
  expect(jobRowFact(row('Album', { memberCount: 9, completedMemberCount: 3, folderCount: 7, fileCount: 9 }))).toBe('3 / 9');
  for (const [kind, noun] of [['JobList', 'jobs'], ['SongGroups', 'songs'], ['AlbumGroups', 'albums'], ['RemoteDirectory', 'files']] as const)
    expect(jobRowFact(row(kind, { memberCount: 10 }, 'Pending'))).toBe(`10 ${noun}`);
  expect(jobRowFact(row('RemoteFile', { knownBytes: 12_000_000 }))).toBe('12.0 MB');
  expect(jobRowFact(row('RetrieveFolder', { newFilesFoundCount: 3 }))).toBe('3 new files');
  expect(jobRowFact(row('JobList'))).toBe('');
});

test('does not count discovery or a plan that is not known yet', () => {
  const job = row('Album', { candidateCount: 20, folderCount: 30, memberCount: 10, completedMemberCount: 0 });
  expect(jobRowFact(jobSummary({ lifecycle: { lifecycleState: 'Running', activityPhase: 'Searching' } }, job))).toBe('');
  for (const kind of ['Song', 'Album', 'SongGroups', 'AlbumGroups', 'Extract', 'RemoteDirectory'] as const) {
    expect(jobRowFact(row(kind, { memberCount: 0 }, 'Pending'))).toBe('');
    expect(jobRowFact(row(kind, { memberCount: 0 }))).toBe('');
  }
});

test('finished rows show the size or extent on success, what succeeded otherwise, nothing when stopped', () => {
  const terminal = (kind: JobSummaryDto['display']['kind'], terminalOutcome: Schema<'JobTerminalOutcome'>, stats: JobSummaryDto['stats']) =>
    jobRowFact(jobSummary({ stats, display: { kind }, lifecycle: { lifecycleState: 'Terminal', terminalOutcome } }));
  expect(terminal('Album', 'Succeeded', { memberCount: 9, completedMemberCount: 9, knownBytes: 412_000_000 })).toBe('412 MB');
  expect(terminal('Album', 'Succeeded', { memberCount: 9, completedMemberCount: 9 })).toBe('9 files');
  expect(terminal('JobList', 'Succeeded', { memberCount: 0, completedMemberCount: 0 })).toBe('0 jobs');
  const stats = { memberCount: 10, completedMemberCount: 4, failedMemberCount: 1, skippedMemberCount: 1 };
  expect(terminal('RemoteDirectory', 'PartialSuccess', stats)).toBe('3 / 10');
  expect(terminal('JobList', 'Failed', stats)).toBe('3 / 10');
  expect(terminal('RemoteDirectory', 'Cancelled', stats)).toBe('');
  expect(terminal('Album', 'Failed', { memberCount: 0 })).toBe('');
});

test('terminal reasons work without statistics and do not leak into active jobs', () => {
  for (const kind of ['Song', 'Album', 'SongGroups', 'AlbumGroups', 'JobList', 'Extract', 'RemoteFile', 'RemoteDirectory'] as const) {
    const job = jobSummary({ display: { kind }, lifecycle: { failureReason: 'NoMatchingResults' as const, skipReason: 'AlreadyExists' as const } });
    expect(jobOutcomeDetail(jobSummary({ lifecycle: { lifecycleState: 'Terminal', terminalOutcome: 'Failed' } }, job))).toBe('No matching results');
    expect(jobOutcomeDetail(jobSummary({ lifecycle: { lifecycleState: 'Terminal', terminalOutcome: 'Skipped' } }, job))).toBe('Already exists');
    expect(jobOutcomeDetail(jobSummary({ lifecycle: { lifecycleState: 'Running' } }, job))).toBe('');
  }
  expect(jobOutcomeDetail(jobSummary({ display: { kind: 'RemoteFile' }, lifecycle: { lifecycleState: 'Terminal', terminalOutcome: 'Failed', failureMessage: 'Size mismatch' } }))).toBe('Size mismatch');
  expect(jobOutcomeDetail(jobSummary({ display: { kind: 'Extract' }, lifecycle: { lifecycleState: 'Terminal', terminalOutcome: 'Succeeded' } }))).toBe('No job produced');
});

test('uses byte progress for directories and count progress for running containers', () => {
  expect(automaticJobProgressPercent(row('Album', {
    memberCount: 4, completedMemberCount: 1, progressPercent: 45.5,
  }, 'Running'))).toBe(45.5);
  expect(automaticJobProgressPercent(row('SongGroups', {
    memberCount: 5, completedMemberCount: 2,
  }, 'Running'))).toBe(40);
  expect(automaticJobProgressPercent(row('AlbumGroups', {
    memberCount: 0, completedMemberCount: 0,
  }, 'Running'))).toBeUndefined();
  expect(automaticJobProgressPercent(row('JobList', {
    memberCount: 5, completedMemberCount: null,
  }, 'Running'))).toBeUndefined();
  expect(automaticJobProgressPercent(row('Album', {
    memberCount: 4, completedMemberCount: 4, progressPercent: 100,
  }, 'Terminal'))).toBeUndefined();
});

function listFixture() {
  const subscriptions: { next: Parameters<DaemonLiveClient['observeJobList']>[1]; error: Parameters<DaemonLiveClient['observeJobList']>[2]; stop: ReturnType<typeof vi.fn> }[] = [];
  const getJobListSnapshot = vi.fn().mockResolvedValue({ jobs: [], removedJobIds: [], windowJobIds: [], nextCursor: null });
  const observe = vi.fn<DaemonLiveClient['observeJobList']>((_, next, error) => {
    const stop = vi.fn();
    subscriptions.push({ next, error, stop });
    return stop;
  });
  const controller = new JobListController({ getJobListSnapshot }, observe, () => jobsTabQuery('searches'));
  return { controller, getJobListSnapshot, observe, subscriptions };
}

function listedJob(id: string, revision = 1): Schema<'JobSummaryDto'> {
  return { jobId: id, revision, display: { displayId: Number(id), itemName: id, submissionId: id },
    lifecycle: { lifecycleState: 'Running' }, discovery: {}, relationships: {} } as Schema<'JobSummaryDto'>;
}

function listSnapshot(...rows: Schema<'JobSummaryDto'>[]): Schema<'JobListUpdateDto'> {
  return { jobs: rows.map(added => ({ jobId: added.jobId, revision: added.revision, added })),
    windowJobIds: rows.map(row => row.jobId), removedJobIds: [], nextCursor: 'older' };
}

test('Jobs uses one server scope for navigation, expansion and authoritative reconnect', () => {
  const f = listFixture();
  f.controller.setActive(true, 'connecting');
  expect(f.controller.loading).toBe(true);
  expect(f.observe).not.toHaveBeenCalled();
  f.controller.setActive(true, 'connected');
  expect(f.observe.mock.lastCall?.[0].limit).toBe(nestedPageSize);
  expect(f.observe.mock.lastCall?.[0].query.kind).toBe('Search');
  f.subscriptions[0]!.next(listSnapshot(listedJob('2', 20), listedJob('1')));
  const unchanged = f.controller.items[1];
  f.subscriptions[0]!.next({ jobs: [{ jobId: '2', revision: 21,
    lifecycle: { ...listedJob('2').lifecycle, lifecycleState: 'Terminal', terminalOutcome: 'Succeeded' } }],
    removedJobIds: [], nextCursor: 'older' });
  expect(f.controller.items[1]).toBe(unchanged);
  expect(f.controller.items[0]!.lifecycle.terminalOutcome).toBe('Succeeded');
  f.controller.loadMore();
  expect(f.subscriptions[0]!.stop).toHaveBeenCalledOnce();
  expect(f.observe.mock.lastCall?.[0].limit).toBe(2 * nestedPageSize);
  f.subscriptions[1]!.next(listSnapshot(listedJob('2', 0), listedJob('1', 0)));
  expect(f.controller.items[0]!.lifecycle.lifecycleState).toBe('Running');
  f.subscriptions[1]!.error(new Error('Connection interrupted'));
  expect(f.controller.error).not.toBeNull();
  f.controller.setActive(true, 'reconnecting');
  expect(f.controller.loading).toBe(true);
  expect(f.controller.error).toBeNull();
  expect(f.controller.items.map(row => row.jobId)).toEqual(['2', '1']);
  f.controller.setActive(true, 'connected');
  expect(f.observe.mock.lastCall?.[0].limit).toBe(2 * nestedPageSize);
  f.subscriptions[2]!.next(listSnapshot(listedJob('3', 0)));
  f.subscriptions[1]!.next(listSnapshot(listedJob('99')));
  expect(f.controller.items.map(row => row.jobId)).toEqual(['3']);
  expect(f.getJobListSnapshot).not.toHaveBeenCalled();
  f.controller.setActive(false, 'connected');
  expect(f.subscriptions[2]!.stop).toHaveBeenCalledOnce();
  f.subscriptions[2]!.next(listSnapshot(listedJob('99')));
  expect(f.controller.items.map(row => row.jobId)).toEqual(['3']);
});

test('Job deletion discards an in-flight snapshot and disconnected reads use the same contract', async () => {
  const f = listFixture();
  f.controller.setActive(true, 'connected');
  f.subscriptions[0]!.next(listSnapshot(listedJob('2'), listedJob('1')));
  f.controller.afterArchive('2');
  f.subscriptions[0]!.next(listSnapshot(listedJob('2')));
  expect(f.controller.items.map(row => row.jobId)).toEqual(['1']);
  f.subscriptions[1]!.next(listSnapshot(listedJob('1')));
  f.controller.setActive(false, 'connected');
  f.controller.afterArchive('1');
  expect(f.observe).toHaveBeenCalledTimes(2);
  f.controller.setActive(true, 'failed');
  await Promise.resolve();
  expect(f.getJobListSnapshot).toHaveBeenCalledOnce();
  expect(f.controller.items).toEqual([]);
  expect(f.controller.loading).toBe(false);
});


test('Download jobs scopes exclude searches and retrievals before paging and retain their own window', () => {
  const f = listFixture();
  const downloads = new JobListController({ getJobListSnapshot: f.getJobListSnapshot }, f.observe, () => jobsTabQuery('downloads'));
  downloads.setActive(true, 'connected');
  expect(f.observe.mock.lastCall?.[0].query).toMatchObject({ kind: null, excludeKinds: ['Search', 'RetrieveFolder'] });
  f.subscriptions[0]!.next({ ...listSnapshot(listedJob('1')), linkedResults: [listedJob('9')] });
  expect(downloads.linkedResults.get('9')?.display.itemName).toBe('9');
  downloads.loadMore();
  downloads.setActive(false, 'connected');
  f.controller.setActive(true, 'connected');
  expect(f.observe.mock.lastCall?.[0]).toMatchObject({ limit: nestedPageSize, query: { kind: 'Search' } });
  f.controller.setActive(false, 'connected');
  downloads.setActive(true, 'connected');
  expect(f.observe.mock.lastCall?.[0].limit).toBe(2 * nestedPageSize);
});
