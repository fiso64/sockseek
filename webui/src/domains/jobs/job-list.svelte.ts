import { SvelteMap } from 'svelte/reactivity';
import { jobPageSize, type DaemonApiClient } from '../../api/client';
import type { DaemonLiveClient, LiveConnectionStatus } from '../../api/live';
import { TransferRows, updatedJob, updatedTransfer } from '../../api/state.svelte';
import type { JobSummaryDto, Schema, TransferStateDto } from '../../api/types';

export type JobsTab = 'searches' | 'downloads';
type JobQuery = Schema<'JobQuery'>;

/** A Jobs page tab: newest-first execution roots. */
export function jobsTabQuery(tab: JobsTab): JobQuery {
  return { kind: tab === 'searches' ? 'Search' : null, includeAll: false, newestFirst: true,
    excludeExtractResults: true, excludeKinds: tab === 'downloads' ? ['Search', 'RetrieveFolder'] : null };
}

/** Direct children of one job in execution order, optionally of one kind. */
export function childJobsQuery(parentJobId: string, kind: JobSummaryDto['display']['kind'] | null = null): JobQuery {
  return { parentJobId, kind, includeAll: false, newestFirst: false, excludeExtractResults: true };
}

/**
 * Listed jobs that are still running, observed as an open job is: their current
 * rows, and the file each single-file job is receiving. The list provides the
 * first value of a row.
 */
export class RunningJobs {
  rows = $state.raw<ReadonlyMap<string, JobSummaryDto>>(new Map());
  private transfers = new TransferRows();
  // Which transfer a job is running. It changes when a transfer starts, not as one progresses,
  // so a row follows its own transfer only.
  private transferOfJob = new SvelteMap<string, string>();

  /** The transfer a single-file job is running, for its row's status and progress. */
  readonly transfer = (jobId: string | null | undefined): TransferStateDto | undefined => {
    const id = jobId ? this.transferOfJob.get(jobId) : undefined;
    const row = id ? this.transfers.read(id) : undefined;
    return row && !row.status.isTerminal ? row : undefined;
  };

  /** Observes these jobs until the returned function is called. A failure only stops live progress. */
  observe(observeJobs: DaemonLiveClient['observeJobs'], ids: string[]): () => void {
    const known = new Map<string, JobSummaryDto>();
    const stop = observeJobs(ids[0]!, ids, update => {
      const next = new Map(this.rows);
      for (const delta of update.state.jobs) {
        const row = updatedJob(known.get(delta.jobId), delta);
        if (!row) continue;
        known.set(row.jobId, row);
        next.set(row.jobId, row);
      }
      this.rows = next;
      for (const delta of update.state.transfers) {
        const row = updatedTransfer(this.transfers.get(delta.transferId), delta);
        if (!row) continue;
        this.transfers.set(delta.transferId, row);
        const jobId = row.identity.jobId;
        if (jobId && !row.status.isTerminal && this.transferOfJob.get(jobId) !== delta.transferId)
          this.transferOfJob.set(jobId, delta.transferId);
      }
      for (const id of update.state.removedTransferIds) this.transfers.delete(id);
    }, () => {});
    return () => { stop(); this.transfers.clear(); this.transferOfJob.clear(); };
  }
}

/** One displayed server scope; it never interprets live/history retirement. */
export class JobListController {
  items = $state.raw<JobSummaryDto[]>([]);
  /** Result jobs of displayed extractions, as linked by the server. */
  linkedResults = $state.raw<ReadonlyMap<string, JobSummaryDto>>(new Map());
  cursor = $state<string | null>(null);
  loading = $state(false);
  error = $state<Error | null>(null);
  scrollTop = 0;
  private rows = new Map<string, JobSummaryDto>();
  private ids: string[] = [];
  private limit = jobPageSize;
  private active = false;
  private status: LiveConnectionStatus = 'connecting';
  private generation = 0;
  private cancel?: () => void;
  private newestFirst = true;

  constructor(private readonly api: Pick<DaemonApiClient, 'getJobListSnapshot'>,
    private readonly observe: DaemonLiveClient['observeJobList'],
    private readonly query: () => JobQuery) {}

  setActive(active: boolean, status: LiveConnectionStatus): void {
    if (this.active === active && this.status === status) return;
    this.active = active;
    this.status = status;
    if (active) this.refresh();
    else this.stop();
  }

  stop(): void {
    this.generation++;
    this.cancel?.();
    this.cancel = undefined;
    this.loading = false;
  }

  loadMore(): void {
    if (!this.cursor || this.loading) return;
    this.limit += jobPageSize;
    this.refresh();
  }

  afterArchive(submissionId: string): void {
    this.items = this.items.filter(row => row.display.submissionId !== submissionId);
    // Commands may finish while an old snapshot is in flight. Replace its scope
    // after acceptance rather than maintaining deletion tombstones in the client.
    if (this.active) this.refresh();
  }

  refresh(): void {
    this.stop();
    if (!this.active) return;
    const generation = this.generation;
    this.loading = true;
    this.error = null;
    if (this.status === 'connecting' || this.status === 'reconnecting') return;
    const query = this.query();
    this.newestFirst = query.newestFirst;
    const scope: Schema<'JobListScopeDto'> = { query, limit: this.limit };
    const next = (value: Schema<'JobListUpdateDto'>) => {
      if (generation !== this.generation) return;
      this.apply(value);
      this.loading = false;
    };
    const fail = (cause: unknown) => {
      if (generation !== this.generation) return;
      this.loading = false;
      this.error = cause instanceof Error ? cause : new Error(String(cause));
    };
    if (this.status === 'connected') {
      try { this.cancel = this.observe(scope, next, fail); }
      catch (cause) { fail(cause); }
    } else {
      const request = new AbortController();
      this.cancel = () => request.abort();
      void this.api.getJobListSnapshot(scope, request.signal).then(next).catch(fail);
    }
  }

  private apply(update: Schema<'JobListUpdateDto'>): void {
    const initial = update.windowJobIds != null;
    if (initial) {
      // A fresh scope is authoritative even with lower retained revisions.
      this.rows.clear();
      this.ids = [...update.windowJobIds!];
      this.linkedResults = new Map();
    }
    if (update.linkedResults?.length)
      this.linkedResults = new Map([...this.linkedResults, ...update.linkedResults.map(job => [job.jobId, job] as const)]);
    let membershipChanged = initial;
    for (const delta of update.jobs) {
      const before = this.rows.get(delta.jobId);
      const row = updatedJob(before, delta);
      if (!row) continue;
      this.rows.set(row.jobId, row);
      membershipChanged ||= !before || before.display.displayId !== row.display.displayId;
    }
    for (const id of update.removedJobIds) { this.rows.delete(id); membershipChanged = true; }
    const direction = this.newestFirst ? -1 : 1;
    if (membershipChanged) this.ids = [...this.rows.values()]
      .sort((a, b) => direction * (Number(a.display.displayId) - Number(b.display.displayId) || a.jobId.localeCompare(b.jobId)))
      .map(row => row.jobId);
    this.items = this.ids.map(id => this.rows.get(id)!);
    this.cursor = update.nextCursor ?? null;
  }
}
