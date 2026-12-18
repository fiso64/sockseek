import { untrack } from 'svelte';
import { defaultPageSize, nestedPageSize, type DaemonApiClient } from '../../api/client';
import type { DaemonLiveClient } from '../../api/live';
import { TransferRows, updatedTransfer } from '../../api/state.svelte';
import { wireInteger, type Schema, type TransferStateDto } from '../../api/types';
import { mergeTransferHistory, transferGroupKeyId } from './history';

type TransferDirection = 'download' | 'upload';
/** A folder's totals, with the rate its time left is estimated from. */
export type TransferGroupSummary = Schema<'TransferGroupSummaryDto'> & { estimateBytesPerSecond?: number };
type FolderRate = { bytes: number; at: number; rate: number };
/** How long the time-left rate takes to follow a change in speed. Longer than
 * the pause between one file and the next, so the estimate survives it. */
const estimateTimeConstantMs = 10_000;
type TransferTimelineState = Readonly<{
  items: readonly TransferStateDto[];
  cursor: string | null;
  coverage: Schema<'TransferRetainedCoverageDto'> | null;
  summaries: readonly TransferGroupSummary[];
  summaryCoverage: Schema<'TransferRetainedCoverageDto'> | null;
  summaryError: Error | null;
  /** Everything the scope covers in visible history; null until the daemon reports it. */
  totals: Schema<'TransferScopeTotalsDto'> | null;
  /** The text filter these rows and totals were read with. */
  filterText: string;
  loading: boolean;
  error: Error | null;
}>;

/** One requested extent owns its rows, whole-folder totals and observation.
 * The daemon decides what it holds: the newest transfers, plus the older members
 * that make their folders whole within a fixed row budget. Showing more of a
 * large folder widens that same extent.
 * Connected readers start with the observation's snapshot. HTTP supplies the
 * same snapshot when live delivery is unavailable; its fresh successor scope
 * reconciles the gap. No summary polling or client-side paging.
 */
export class TransferTimelineController {
  connected = false;
  readonly rows = { download: new TransferRows(), upload: new TransferRows() };
  // Each response replaces a snapshot; individual wire fields are not mutable
  // UI state. Deep proxies would create subscriptions for every file property.
  timeline = $state.raw<Readonly<Record<TransferDirection, TransferTimelineState>>>({
    download: { items: [], cursor: null, coverage: null, summaries: [], summaryCoverage: null, summaryError: null, totals: null, filterText: '', loading: false, error: null },
    upload: { items: [], cursor: null, coverage: null, summaries: [], summaryCoverage: null, summaryError: null, totals: null, filterText: '', loading: false, error: null },
  });
  /** The text filter each direction asks for; its rows follow once they are read. */
  readonly filters = $state({ download: '', upload: '' });
  private scopeRevision = $state({ download: 0, upload: 0 });
  private pageLimit = { download: defaultPageSize, upload: defaultPageSize };
  private httpRead = { download: false, upload: false };
  private expandedGroups: Record<TransferDirection, Map<string, Schema<'TransferGroupExtentDto'>>> = { download: new Map(), upload: new Map() };
  /** Folders whose wider extent has been requested and not yet delivered. */
  expandingGroups = $state.raw<Record<TransferDirection, readonly string[]>>({ download: [], upload: [] });
  private folderRates: Record<TransferDirection, Map<string, FolderRate>> = { download: new Map(), upload: new Map() };
  private observationFailed = false;
  private epochs: Partial<Record<TransferDirection, string>> = {};
  private observedDirection: TransferDirection | null = null;
  private activeDirection: TransferDirection | null = null;
  private activeObservation: (() => void) | null = null;

  constructor(
    private readonly api: Pick<DaemonApiClient, 'getTransferTimeline'>,
    private readonly observeTimeline: DaemonLiveClient['observeTransferTimeline'],
  ) {}

  stop(direction?: TransferDirection): void {
    untrack(() => {
      if (!direction || direction === this.activeDirection) this.activeObservation?.();
    });
  }

  observe(direction: TransferDirection): (() => void) | undefined {
    this.scopeRevision[direction];
    if (!this.scopeRevision[direction] || this.httpRead[direction]) return;
    this.stop();
    let disposed = false;
    this.activeDirection = direction;
    const stop = untrack(() => {
      const limit = this.pageLimit[direction];
      const filterText = this.filters[direction];
      const scope: Schema<'TransferTimelineScopeDto'> = {
        direction: direction === 'download' ? 'Download' : 'Upload', limit,
        knownRevisions: Object.fromEntries(this.timeline[direction].items.map(row => [row.transferId, this.rows[direction].get(row.transferId)?.revision ?? row.revision])),
        includeGroupSummaries: true, includeScopeTotals: true, folderCompletionLimit: nestedPageSize,
        expandedGroups: [...this.expandedGroups[direction].values()], filterText,
      };
      let ids = new Set<string>();
      return this.observeTimeline(scope, update => {
        if (disposed) return;
        if (update.windowTransferIds) {
          this.observedDirection = direction;
          this.observationFailed = false;
        }
        ids = this.applyUpdate(direction, update, ids, filterText);
      }, cause => {
        if (disposed) return;
        this.observedDirection = null;
        this.observationFailed = true;
        this.timeline = { ...this.timeline, [direction]: { ...this.timeline[direction], loading: false, error: cause } };
      });
    });
    const dispose = () => {
      if (disposed) return;
      disposed = true;
      this.observedDirection = null;
      this.activeDirection = null;
      stop();
      if (this.activeObservation === dispose) this.activeObservation = null;
    };
    this.activeObservation = dispose;
    return dispose;
  }

  private applyUpdate(direction: TransferDirection, update: Schema<'TransferTimelineUpdateDto'>,
    ids: Set<string>, filterText: string): Set<string> {
    const current = this.timeline[direction];
    if (update.windowTransferIds) {
      ids = new Set(update.windowTransferIds);
      if (this.expandingGroups[direction].length) this.expandingGroups = { ...this.expandingGroups, [direction]: [] };
    }
    for (const row of update.items) ids.add(row.transferId);
    for (const id of update.removedTransferIds) ids.delete(id);
    const records = this.rows[direction];
    const epoch = update.readPosition?.epoch;
    const replacedEpoch = Boolean(update.windowTransferIds && epoch && this.epochs[direction]
      && this.epochs[direction] !== epoch);
    if (epoch) this.epochs[direction] = epoch;
    for (const row of update.items) {
      const prior = untrack(() => records.get(row.transferId));
      if (replacedEpoch || !prior || wireInteger(row.revision) >= wireInteger(prior.revision))
        records.set(row.transferId, row);
    }
    for (const delta of update.changes ?? []) {
      const next = updatedTransfer(untrack(() => records.get(delta.transferId)), delta);
      if (next) records.set(delta.transferId, next);
    }
    if (update.windowTransferIds)
      for (const id of [...records.keys()]) if (!ids.has(id)) records.delete(id);
    for (const id of update.removedTransferIds) records.delete(id);
    const membership = Boolean(update.windowTransferIds || update.items.length || update.removedTransferIds.length);
    const rows = membership ? mergeTransferHistory([], [...ids]
      .map(id => records.get(id)).filter((row): row is TransferStateDto => row !== undefined)) : current.items;
    const summaries = update.groupSummaries ? this.withEstimateRates(direction, update.groupSummaries.items) : current.summaries;
    this.timeline = { ...this.timeline, [direction]: {
      ...current, items: rows, coverage: update.retainedCoverage, cursor: update.nextCursor ?? null,
      summaries, summaryCoverage: update.groupSummaries?.retainedCoverage ?? current.summaryCoverage,
      summaryError: update.groupSummaries ? summaryFailure(update.groupSummaries) : current.summaryError,
      totals: update.scopeTotals ?? current.totals, filterText,
      loading: update.windowTransferIds ? false : current.loading,
      error: update.windowTransferIds ? null : current.error,
    } };
    return ids;
  }

  /** Smooth each folder's byte rate across updates. The live speed sums the
   * files moving right now, so it drops to nothing between files; time left
   * needs the folder's rate over the last several seconds instead. */
  private withEstimateRates(direction: TransferDirection,
    items: readonly Schema<'TransferGroupSummaryDto'>[]): TransferGroupSummary[] {
    const now = performance.now();
    const previous = this.folderRates[direction];
    const next = new Map<string, FolderRate>();
    const summaries = items.map(summary => {
      const key = transferGroupKeyId(summary.key);
      const bytes = Number(summary.transferredBytes);
      const prior = previous.get(key);
      let rate = Number(summary.speedBytesPerSecond) || 0;
      // A retried file restarts its bytes; start over from the live speed.
      if (prior && bytes >= prior.bytes) {
        const elapsed = now - prior.at;
        rate = prior.rate;
        if (elapsed > 0) rate += (1 - Math.exp(-elapsed / estimateTimeConstantMs))
          * ((bytes - prior.bytes) / elapsed * 1000 - prior.rate);
      }
      next.set(key, { bytes, at: now, rate });
      return { ...summary, estimateBytesPerSecond: rate };
    });
    this.folderRates[direction] = next;
    return summaries;
  }

  /** Show a folder's members beyond those the extent brought: one more page. */
  expandGroup(direction: TransferDirection, username: string | null, groupRef: string, shown: number): void {
    const key = transferGroupKeyId({ direction: direction === 'download' ? 'Download' : 'Upload', username, groupRef });
    if (this.expandingGroups[direction].includes(key)) return;
    this.expandedGroups[direction].set(key, { username, groupRef, memberLimit: shown + defaultPageSize });
    this.expandingGroups = { ...this.expandingGroups, [direction]: [...this.expandingGroups[direction], key] };
    if (this.connected && !this.observationFailed) this.scopeRevision[direction]++;
    else void this.load(direction, true);
  }

  /** Show only transfers whose peer or path contains the text, starting from the newest again. */
  setFilter(direction: TransferDirection, text: string): void {
    if (this.filters[direction] === text) return;
    this.filters[direction] = text;
    this.pageLimit[direction] = defaultPageSize;
    this.expandedGroups[direction].clear();
    void this.load(direction, true);
  }

  afterMutation(direction: TransferDirection): Promise<void> | void {
    if (this.observedDirection !== direction) return this.load(direction, true);
  }

  async load(direction: TransferDirection, reset = false): Promise<void> {
    if (this.httpRead[direction] || !reset && this.timeline[direction].loading) return;
    const limit = this.pageLimit[direction] + (!reset && this.scopeRevision[direction] ? defaultPageSize : 0);
    // A fresh stream already supplies the whole requested extent. Reading it
    // over HTTP first duplicates that work on connected navigation and Retry.
    if (this.connected && !this.observationFailed) {
      this.pageLimit[direction] = limit;
      this.timeline = { ...this.timeline, [direction]: { ...this.timeline[direction], loading: true, error: null } };
      this.scopeRevision[direction]++;
      return;
    }
    this.stop(direction);
    const filterText = this.filters[direction];
    this.httpRead[direction] = true;
    this.timeline = { ...this.timeline, [direction]: { ...this.timeline[direction], loading: true, error: null } };
    try {
      // HTTP and live observe the same newest-first extent. One read supplies
      // its rows/totals; a refresh needs no stale cursors or per-page merging.
      const page = await this.api.getTransferTimeline({
        direction: direction === 'download' ? 'Download' : 'Upload', limit,
        includeGroupSummaries: true, includeScopeTotals: true, folderCompletionLimit: nestedPageSize,
        expandedGroups: [...this.expandedGroups[direction].values()], filterText,
      });
      this.pageLimit[direction] = limit;
      this.applyUpdate(direction, page, new Set(), filterText);
      if (this.activeDirection === null || this.activeDirection === direction) this.observationFailed = false;
    } catch (error) {
      this.timeline = { ...this.timeline, [direction]: { ...this.timeline[direction], loading: false, error: asError(error) } };
    } finally {
      this.httpRead[direction] = false;
      this.scopeRevision[direction]++;
    }
    // The filter changed while this read was out; it could not start then.
    if (this.filters[direction] !== filterText) void this.load(direction, true);
  }
}

function summaryFailure(value: Schema<'TransferGroupSummariesResponseDto'>): Error | null {
  return value.retainedCoverage.state === 'Unavailable'
    ? new Error(value.retainedCoverage.reason ?? 'Transfer folder totals are unavailable.') : null;
}

function asError(error: unknown): Error {
  return error instanceof Error ? error : new Error(String(error));
}
