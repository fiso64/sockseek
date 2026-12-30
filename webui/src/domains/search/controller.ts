import { randomUUID } from '../../app/uuid';
import { DaemonApiClient, daemonApi, searchFilePageSize, searchDirectoryPageSize, nestedPageSize, type GroupOptionQuery, type SubmittedSearch } from '../../api/client';
import type {
  CommitSearchViewSelectionResponseDto,
  Schema,
  SearchViewAlbumGroupPageDto,
  SearchViewTrackGroupPageDto,
  SearchViewDirectoryPageDto,
  SearchViewFilePageDto,
  SearchViewSummaryDto,
  SearchViewRequest,
} from '../../api/types';
import { sameWireInteger, wireInteger } from '../../api/types';
import { searchModeFamily, type SearchDraft } from './model';
import { DaemonApiError } from '../../api/http';
import { readJobSummaries } from '../jobs/detail-reads';
import { SearchSelection, selectionCountKey,
  type GroupOption, type SearchSelectionState } from './selection';

interface SearchPage {
  rows: SearchRow[];
  revision: SearchViewSummaryDto['revision'];
  nextCursor?: string | null;
}

export type SearchRow =
  | { kind: 'file'; ref: string; value: SearchViewFilePageDto['items'][number] }
  | { kind: 'directory'; ref: string; value: SearchViewDirectoryPageDto['items'][number] }
  | { kind: 'track-group'; ref: string; value: SearchViewTrackGroupPageDto['items'][number] }
  | { kind: 'album-group'; ref: string; value: SearchViewAlbumGroupPageDto['items'][number] };

export interface SearchRangeItem {
  ref: string;
  parentRef?: string;
  folder?: boolean;
}

/** What a row downloads alone. A folder inside a result is its path within `parentRef`. */
export interface SearchDownloadTarget {
  ref: string | readonly string[];
  parentRef?: string;
  folder?: boolean;
}

/** A file count no folder reaches, within the API's 32-bit limit. */
const allFiles = 2 ** 31 - 1;

export interface GroupOptionsPanel {
  groupRef: string;
  kind: 'track' | 'album';
  title: string;
  artist: string | null;
  shareCount: number;
  optionCount: number;
  representativeRef: string;
  revision: number;
  filterText: string;
  items: (GroupOption & { position: number })[];
  nextCursor: string | null;
  loading: boolean;
  error: Error | null;
}

interface DirectoryFilesPage {
  items: Schema<'SearchViewDirectoryFileDto'>[];
  directorySummary?: Schema<'SearchViewDirectoryDto'>;
  /** Totals of the subfolders the loaded files end inside; the others are complete. */
  partialSubfolders?: Schema<'SearchViewSubfolderTotalsDto'>[] | null;
  nextCursor: string | null;
  loading: boolean;
  refreshing?: boolean;
  error: Error | null;
}

interface GroupOptionStep {
  loading: boolean;
  error: Error | null;
}

export interface SearchViewState extends SearchSelectionState {
  groupOptions: GroupOptionsPanel | null;
  optionSteps: ReadonlyMap<string, GroupOptionStep>;
  choiceValidationLoading: boolean;
  choiceValidationError: Error | null;
  retrievals: ReadonlyMap<string, { loading: boolean; error: Error | null }>;
  /** The view the search was opened in, which refinements replace with others. Opening it again, in any mode, is another. */
  openedView: string | null;
  /** The folder this view was opened for, which is its first row. */
  openedFolder: string | null;
  directoryFiles: ReadonlyMap<string, DirectoryFilesPage>;
  phase: 'idle' | 'loading' | 'ready' | 'failed';
  job: SubmittedSearch['job'] | null;
  draft: SearchDraft | null;
  summary: SearchViewSummaryDto | null;
  sortOrder: Schema<'SearchViewSortOrder'>;
  rows: SearchRow[];
  nextCursor: string | null;
  loadingMore: boolean;
  refining: boolean;
  refinementError: Error | null;
  selectionCountsLoading: boolean;
  selectionCountsError: Error | null;
  committing: boolean;
  canRetryPendingCommit: boolean;
  error: Error | null;
}

type Listener = (state: SearchViewState) => void;
type ObserveView = (viewId: string, next: (summary: SearchViewSummaryDto) => void,
  error: (error: Error) => void, complete: () => void) => () => void;

export function searchViewUnavailable(state: Pick<SearchViewState, 'error' | 'refinementError' | 'selectionCountsError' | 'choiceValidationError' | 'groupOptions' | 'directoryFiles'>): boolean {
  return [state.error, state.refinementError, state.selectionCountsError, state.choiceValidationError,
    state.groupOptions?.error, ...[...state.directoryFiles.values()].map(files => files.error)]
    .some(error => error instanceof DaemonApiError && error.status === 404);
}

type ViewState = Omit<SearchViewState, keyof SearchSelectionState | 'canRetryPendingCommit'>;

function initialState(): ViewState {
  return {
    groupOptions: null,
    optionSteps: new Map(),
    choiceValidationLoading: false,
    choiceValidationError: null,
    retrievals: new Map(),
    openedView: null,
    openedFolder: null,
    directoryFiles: new Map(),
    phase: 'idle',
    loadingMore: false,
    refining: false,
    refinementError: null,
    job: null,
    draft: null,
    summary: null,
    sortOrder: 'Relevance',
    rows: [],
    nextCursor: null,
    selectionCountsLoading: false,
    selectionCountsError: null,
    committing: false,
    error: null,
  };
}

export class SearchViewController {
  private readonly selection = new SearchSelection();
  private listeners = new Set<Listener>();
  private pages: SearchPage[] = [];
  private retrievalJobs = new Map<string, string>();
  private retrievalInFlight = new Map<string, symbol>();
  private retrievalRequests = new Map<string, {
    viewId: string;
    revision: number;
    directory: Schema<'PeerDirectoryRefDto'>;
    idempotencyKey: string;
  }>();
  private directoryFileCounts = new Map<string, number>();
  /** The file whose folder this view was opened for. */
  private folderOf: Schema<'SearchViewFileDto'> | null = null;
  private stopped = true;
  private visible = true;
  private request: AbortController | null = null;
  private updateRequest: AbortController | null = null;
  private timer: ReturnType<typeof setTimeout> | null = null;
  private refreshing: Promise<void> | null = null;
  private summaryError: Error | null = null;
  private observation: { viewId: string; release: () => void } | null = null;
  private observedSummary: SearchViewSummaryDto | null = null;
  private applyingObservation = false;
  private liveConnected = false;

  private generation = 0;
  private refinementGeneration = 0;
  private refinementRequest: AbortController | null = null;
  /** What the shown view was asked for. */
  shownRequest: SearchViewRequest | null = null;
  private countRequestKey: string | null = null;
  private countRequest: AbortController | null = null;
  private groupOptionsRequest: AbortController | null = null;
  private choiceRequest: AbortController | null = null;
  private choiceRequestKey: string | null = null;
  private state = initialState();

  constructor(
    private readonly api: DaemonApiClient = daemonApi,
    private readonly pollIntervalMs = 1_000,
    private readonly observeView?: ObserveView,
  ) {}

  setLiveConnected(connected: boolean): void {
    this.liveConnected = connected;
    if (!connected) this.stopObservation();
    else this.startObservation();
    this.schedulePoll();
  }

  private stopObservation(): void {
    const observation = this.observation;
    this.observation = null;
    this.observedSummary = null;
    observation?.release();
  }

  private startObservation(): void {
    const summary = this.state.summary;
    if (!this.observeView || !this.liveConnected || !this.visible || this.stopped || !summary || summary.isComplete || searchViewUnavailable(this.state)) return;
    if (this.observation?.viewId === summary.viewId) return;
    this.stopObservation();
    const observation = { viewId: summary.viewId, release: () => {} };
    this.observation = observation;
    const ended = () => {
      if (this.observation !== observation) return;
      this.observation = null;
      this.schedulePoll();
    };
    try {
      observation.release = this.observeView(summary.viewId, (next) => {
        if (this.observation !== observation) return;
        this.observedSummary = next;
        void this.applyObservedSummary();
      }, (error) => {
        if (this.observation !== observation) return;
        this.summaryError = error;
        this.state = { ...this.state, error };
        this.emit();
        ended();
      }, ended);
    } catch (error) {
      ended();
      this.summaryError = asError(error);
      this.state = { ...this.state, error: this.summaryError };
      this.emit();
    }
  }

  private async applyObservedSummary(): Promise<void> {
    if (this.applyingObservation) return;
    this.applyingObservation = true;
    try {
      // One visible-page refresh at a time; keep the newest summary arriving
      // during it. A terminal update must not disappear behind an earlier read.
      while (this.observedSummary && !this.stopped && this.visible) {
        if (this.state.refining) return;
        if (this.refreshing) await this.refreshing;
        if (this.state.refining) return;
        const summary = this.observedSummary;
        this.observedSummary = null;
        if (summary && summary.viewId === this.state.summary?.viewId)
          await this.refresh(false, summary);
      }
    } finally { this.applyingObservation = false; }
  }

  subscribe(listener: Listener): () => void {
    this.listeners.add(listener);
    listener(this.current());
    return () => this.listeners.delete(listener);
  }

  current(): SearchViewState {
    return { ...this.state, ...this.selection.snapshot(),
      canRetryPendingCommit: this.selection.pendingCommit !== null };
  }

  async open(submitted: SubmittedSearch): Promise<void> {
    const replaced = this.viewInUse() ? null : this.state.summary?.viewId;
    this.stop();
    this.stopped = false;
    this.pages = [];
    this.selection.reset();
    this.summaryError = null;
    // Folders are read for the search, whichever of its views asked: another one shows them still loading.
    const sameSearch = submitted.job.jobId === this.state.job?.jobId;
    if (!sameSearch) {
      this.directoryFileCounts.clear();
      this.retrievalJobs.clear();
      this.retrievalInFlight.clear();
    }
    // A failed request would be repeated for the view it was made in.
    for (const ref of this.retrievalRequests.keys())
      if (!this.retrievalInFlight.has(ref)) this.retrievalRequests.delete(ref);
    this.folderOf = submitted.folderOf ?? null;
    this.shownRequest = submitted.request ?? null;
    this.state = {
      ...initialState(),
      phase: 'loading',
      job: submitted.job,
      openedView: submitted.view.viewId,
      draft: { ...submitted.draft },
      summary: submitted.view,
      sortOrder: submitted.view.sortOrder ?? 'Relevance',
    };
    this.emit();
    if (replaced) this.releaseView(replaced);
    await this.reloadVisiblePages(submitted.view, 1);
    this.startObservation();
    this.schedulePoll();
  }

  pause(): void {
    if (!this.visible) return;
    this.visible = false;
    this.stopObservation();
    if (this.timer) clearTimeout(this.timer);
    this.timer = null;
    const changed = this.state.loadingMore || this.state.refining;
    this.updateRequest?.abort();
    this.updateRequest = null;
    this.refreshing = null;
    this.refinementRequest?.abort();
    this.refinementRequest = null;
    this.refinementGeneration += 1;
    // An explicit open may still be loading its first page before the router
    // displays that job. Let that one requested page finish; cancel continuations.
    if (this.state.phase !== 'loading' || this.pages.length > 0) this.cancelPageRequest();
    if (this.state.refining) this.state = { ...this.state, refining: false };
    if (changed) this.emit();
  }

  async resume(): Promise<void> {
    if (this.visible) return;
    this.visible = true;
    if (this.stopped || !this.state.summary) return;
    this.startObservation();
    if (!this.observation) await this.refresh();
    this.schedulePoll();
  }

  stop(): void {
    this.stopObservation();
    this.groupOptionsRequest?.abort();
    this.cancelViewRequests();
    this.refinementGeneration += 1;
    this.refinementRequest?.abort();
    this.refinementRequest = null;
    this.state = { ...this.state, loadingMore: false };
    this.stopped = true;
  }

  /** Whether a download or folder retrieval under way may still name the shown view. */
  private viewInUse(): boolean {
    return this.state.committing || this.retrievalJobs.size > 0 || this.retrievalInFlight.size > 0;
  }

  private releaseView(viewId: string): void {
    if (viewId !== this.state.summary?.viewId) void this.api.releaseSearchView(viewId).catch(() => {});
  }

  /** Everything in flight for the view being shown: its updates, pages, counts and choices. */
  private cancelViewRequests(): void {
    this.generation += 1;
    this.updateRequest?.abort();
    this.updateRequest = null;
    this.cancelPageRequest();
    this.countRequest?.abort();
    this.countRequest = null;
    this.choiceRequest?.abort();
    this.choiceRequest = null;
    this.choiceRequestKey = null;
    this.countRequestKey = null;
    this.refreshing = null;
    if (this.timer) clearTimeout(this.timer);
    this.timer = null;
  }

  async refine(request: SearchViewRequest, resetSelection = false): Promise<boolean> {
    const jobId = this.state.job?.jobId;
    if (!jobId || this.stopped || (resetSelection && this.selection.pendingCommit)
      || (!resetSelection && searchViewUnavailable(this.state))) return false;
    const version = ++this.refinementGeneration;
    this.refinementRequest?.abort();
    const controller = new AbortController();
    this.refinementRequest = controller;
    this.state = { ...this.state, refining: true, refinementError: null };
    this.emit();
    const previous = this.state.summary?.viewId;
    let created: string | null = null;
    let shown = false;
    try {
      const checked = !resetSelection && request.filterText?.trim() && this.state.summary?.kind === 'GenericDirectories'
        ? this.selection.checkedFileIdentities() : [];
      let view = await this.api.createSearchView(jobId, { ...request,
        keepVisibleFiles: checked.length ? checked : undefined }, controller.signal);
      created = view.viewId;
      if (this.stopped || version !== this.refinementGeneration || controller.signal.aborted) return false;
      // A view is a replaceable projection of the same search. Selections and
      // group choices stay browser-owned; the daemon resolves their stable
      // refs against the new view. Validate folder references before rebinding:
      // an absent AllExcept exclusion must never silently broaden the selection.
      this.cancelViewRequests();
      // A retrieval still belongs to this source search after a projection
      // change. Keep observing its job so completion can refresh the new view;
      // only its old view-bound spinner is cleared.
      // Keep the displayed view until a replacement is usable. Historical
      // searches need the complete projection; live searches can show a prefix.
      while (!view.isComplete && (sameWireInteger(view.revision, 0) || this.state.job?.lifecycle.lifecycleState === 'Terminal')) {
        view = (await this.api.getSearchViewUpdate(view.viewId, view.revision, controller.signal,
          this.state.job?.lifecycle.lifecycleState === 'Terminal' ? true : undefined)).summary;
        if (this.stopped || version !== this.refinementGeneration || controller.signal.aborted) return false;
      }
      // Publish rows/counts/selection together, avoiding a destructive empty frame.
      if (!await this.reloadVisiblePages(view, 1, { request: controller, replaceProjection: true, resetSelection, sortOrder: view.sortOrder ?? 'Relevance' })) return false;
      shown = true;
      this.shownRequest = request;
      if (this.stopped || version !== this.refinementGeneration) return false;
      this.startObservation();
      this.schedulePoll();
      return true;
    } catch (error) {
      if (this.stopped || version !== this.refinementGeneration || controller.signal.aborted) return false;
      this.state = { ...this.state, refining: false, refinementError: asError(error) };
      this.emit();
      this.schedulePoll();
      return false;
    } finally {
      if (this.refinementRequest === controller) this.refinementRequest = null;
      // Each refinement, as each change of the text filter, is a new view of every
      // result. Release the one it replaced, or itself when it was never shown,
      // unless it may still be named.
      const unused = shown ? previous : created;
      if (unused && !this.viewInUse()) this.releaseView(unused);
      void this.applyObservedSummary();
    }
  }

  async sort(order: Schema<'SearchViewSortOrder'>): Promise<boolean> {
    const summary = this.state.summary;
    if (!summary || this.stopped || !this.visible) return false;
    if (!this.state.refining && order === this.state.sortOrder) return true;
    const version = ++this.refinementGeneration;
    this.refinementRequest?.abort();
    const request = new AbortController();
    this.refinementRequest = request;
    this.updateRequest?.abort();
    this.updateRequest = null;
    this.refreshing = null;
    this.cancelPageRequest();
    if (this.timer) clearTimeout(this.timer);
    this.timer = null;
    this.state = { ...this.state, refining: true, refinementError: null };
    this.emit();
    try {
      // Ordering changes neither membership nor selection. Keep the same View,
      // revision, counts, child pages and browser-owned choices.
      if (!await this.reloadVisiblePages(summary, Math.max(1, this.pages.length),
        { request, sortOrder: order })) return false;
      if (this.stopped || version !== this.refinementGeneration) return false;
      this.schedulePoll();
      return true;
    } catch (error) {
      if (this.stopped || version !== this.refinementGeneration || request.signal.aborted) return false;
      this.state = { ...this.state, refining: false, refinementError: asError(error) };
      this.emit();
      this.schedulePoll();
      return false;
    } finally {
      if (this.refinementRequest === request) this.refinementRequest = null;
      void this.applyObservedSummary();
    }
  }

  async refresh(reloadPages = false, observed?: SearchViewSummaryDto): Promise<void> {
    if (this.refreshing) return this.refreshing;
    const summary = this.state.summary;
    if (!summary || this.stopped || this.state.refining || searchViewUnavailable(this.state)) return;
    if (observed && wireInteger(observed.revision) < wireInteger(summary.revision)) return;
    const generation = this.generation;
    const updateRequest = new AbortController();
    this.updateRequest = updateRequest;
    let refilter = false;
    this.refreshing = (async () => {
      const completed: string[] = [];
      if (this.retrievalJobs.size) {
        // Many folders can be retrieved at once: one read answers for all of them.
        const reads = await readJobSummaries([...this.retrievalJobs.values()],
          (ids, signal) => this.api.getJobSummaries(ids, signal), updateRequest.signal);
        if (this.stopped || generation !== this.generation || updateRequest.signal.aborted) return;
        const retrievals = new Map(this.state.retrievals);
        let hasError = false;
        for (const [ref, jobId] of this.retrievalJobs) {
          const read = reads.get(jobId);
          // Accepted while the others were being read.
          if (!read) continue;
          const lifecycle = read.summary?.lifecycle;
          const ended = lifecycle?.lifecycleState === 'Terminal';
          const failed = ended && lifecycle.terminalOutcome !== 'Succeeded';
          const error = failed ? new Error(lifecycle.failureMessage ?? 'Folder retrieval failed.')
            : lifecycle ? null : read.error ?? new Error('The folder retrieval was not found.');
          if (failed) this.retrievalJobs.delete(ref);
          else if (ended) completed.push(ref);
          if (!this.hasVisibleDirectory(ref)) continue;
          retrievals.set(ref, { loading: !failed, error });
          hasError ||= error !== null;
        }
        this.state = { ...this.state, retrievals };
        if (hasError) this.emit();
      }
      const update = observed
        ? { summary: observed, hasNewRevision: !sameWireInteger(observed.revision, summary.revision) }
        : await this.api.getSearchViewUpdate(summary.viewId, summary.revision, updateRequest.signal,
          this.waitingForInitialResults() ? true : undefined);
      if (this.stopped || generation !== this.generation || updateRequest.signal.aborted) return;
      if (update.hasNewRevision || reloadPages || completed.length > 0 || this.pages.length === 0) {
        if (!await this.reloadVisiblePages(update.summary, Math.max(1, this.pages.length))) return;
      } else {
        // A successful summary poll cannot resolve a page or commit failure.
        this.state = { ...this.state, summary: update.summary,
          error: this.state.error === this.summaryError ? null : this.state.error };
        this.summaryError = null;
        this.emit();
      }
      // A completed Search View is not the job's terminal outcome. Once the
      // job leaves the bounded live snapshot, retain its authoritative status
      // for this open detail instead of relabeling cancellations as Complete.
      if (update.summary.isComplete && this.state.job?.jobId
        && this.state.job.lifecycle.lifecycleState !== 'Terminal') {
        try {
          const job = (await this.api.getJob(this.state.job.jobId, updateRequest.signal)).summary;
          if (this.stopped || generation !== this.generation || updateRequest.signal.aborted) return;
          this.state = { ...this.state, job };
          this.emit();
        } catch {
          // Keep the result page usable; the next summary poll retries status.
        }
      }
      for (const ref of completed) {
        if (!this.hasVisibleDirectory(ref)) {
          this.retrievalJobs.delete(ref);
          // Only the views of folders show what is in a retrieved one.
          refilter ||= Boolean(update.summary.filterText) && searchModeFamily(this.state.draft!.resultMode) !== 'track';
          continue;
        }
        await this.loadDirectoryFiles(ref);
        if (this.stopped || generation !== this.generation || updateRequest.signal.aborted) return;
        const files = this.state.directoryFiles.get(ref);
        if (!files || files.error || files.loading) continue;
        this.retrievalJobs.delete(ref);
        this.state = { ...this.state, retrievals: new Map(this.state.retrievals).set(ref, { loading: false, error: null }) };
      }
      // Once for all of them: each redraws the results.
      if (completed.length) this.emit();
    })().catch((error: unknown) => {
      if (!this.stopped && generation === this.generation && !updateRequest.signal.aborted) {
        const previousSummaryError = this.summaryError;
        this.summaryError = asError(error);
        this.state = { ...this.state, phase: this.state.phase === 'loading' ? 'failed' : this.state.phase,
          error: !this.state.error || this.state.error === previousSummaryError
          ? this.summaryError : this.state.error };
        this.emit();
      }
    }).finally(() => {
      if (this.updateRequest === updateRequest) {
        this.updateRequest = null;
        this.refreshing = null;
        // The filter was applied before the folder's contents arrived, and may match them. A view under way has them.
        if (refilter && this.shownRequest && !this.state.refining) void this.refine({ ...this.shownRequest, sortOrder: this.state.sortOrder });
      }
    });
    return this.refreshing;
  }

  async loadMore(): Promise<void> {
    const generation = this.generation;
    const requestedView = this.state.summary?.viewId;
    // A refresh can publish usable pages before its final job-status lookup
    // finishes. Keep an enabled-button click until that operation settles.
    while (this.refreshing && !this.stopped && this.visible) await this.refreshing;
    const summary = this.state.summary;
    if (!summary || summary.viewId !== requestedView || generation !== this.generation
      || !this.state.nextCursor || this.stopped || !this.visible || this.state.loadingMore || this.state.refining) return;
    const pages = this.pages;
    const request = new AbortController();
    this.request = request;
    this.state = { ...this.state, loadingMore: true };
    this.emit();
    try {
      const page = await this.loadPage(summary, this.state.nextCursor, this.state.sortOrder, request.signal);
      if (this.stopped || request.signal.aborted || generation !== this.generation || pages !== this.pages || !sameWireInteger(page.revision, summary.revision)) return;
      this.pages = [...this.pages, page];
      this.publishPages(summary);
    } catch (error) {
      if (this.stopped || request.signal.aborted || generation !== this.generation || pages !== this.pages) return;
      this.state = { ...this.state, error: asError(error) };
      this.emit();
    } finally {
      if (this.request === request) {
        this.request = null;
        this.state = { ...this.state, loadingMore: false };
        this.emit();
      }
    }
  }

  toggle(ref: string | readonly string[], selected: boolean, parentRef?: string): void {
    const files = parentRef ? this.state.directoryFiles.get(parentRef)?.items : undefined;
    if (!this.selection.toggle(ref, selected, parentRef, files)) return;
    this.state = { ...this.state };
    this.emit();
  }

  beginRange(additive: boolean): (items: SearchRangeItem[], selected: boolean) => void {
    const restore = this.selection.rangeBaseline(additive);
    return (items, selected) => {
      if (this.state.committing || this.state.refining || !restore()) return;
      const roots = new Set(items.filter(item => !item.parentRef).map(item => item.ref));
      this.selection.toggle([...roots], selected);
      const children = new Map<string, string[]>();
      for (const { ref, parentRef, folder } of items) {
        if (!parentRef || roots.has(parentRef)) continue;
        if (folder) this.selection.toggleDirectoryPath(parentRef, ref, selected);
        else {
          const files = children.get(parentRef);
          if (files) files.push(ref);
          else children.set(parentRef, [ref]);
        }
      }
      for (const [parent, files] of children) {
        if (this.state.summary?.kind === 'AlbumGroups') this.setAlbumGroupFiles(parent, files, selected);
        else this.selection.toggle(files, selected, parent, this.state.directoryFiles.get(parent)?.items);
      }
      this.state = { ...this.state };
      this.emit();
    };
  }

  async openGroupOptions(ref: string): Promise<void> {
    const summary = this.state.summary;
    const row = this.state.rows.find(row => row.ref === ref);
    if (!summary || !row || (row.kind !== 'track-group' && row.kind !== 'album-group')) return;
    this.state = { ...this.state, groupOptions: this.groupOptionsPanel(row, summary.revision) };
    this.emit();
    await this.loadMoreGroupOptions();
  }

  private groupOptionsPanel(
    row: Extract<SearchRow, { kind: 'track-group' | 'album-group' }>,
    revision: number,
    filterText = '',
  ): GroupOptionsPanel {
    return {
      groupRef: row.ref,
      kind: row.kind === 'track-group' ? 'track' : 'album',
      title: row.kind === 'track-group' ? row.value.query.title ?? 'Untitled track' : row.value.query.album ?? 'Untitled album',
      artist: row.value.query.artist ?? null,
      shareCount: Number(row.value.shareCount),
      optionCount: Number(row.value.optionCount),
      representativeRef: row.value.representative.ref,
      revision, filterText,
      items: [], nextCursor: null, loading: false, error: null,
    };
  }

  async filterGroupOptions(filterText: string): Promise<void> {
    const panel = this.state.groupOptions;
    if (!panel || panel.filterText === filterText) return;
    this.state = { ...this.state, groupOptions: { ...panel, filterText, items: [], nextCursor: null, loading: false, error: null } };
    await this.loadMoreGroupOptions();
  }

  closeGroupOptions(): void {
    this.groupOptionsRequest?.abort();
    this.state = { ...this.state, groupOptions: null };
    this.emit();
  }

  private async readGroupOptions(kind: GroupOptionsPanel['kind'], viewId: string, groupRef: string,
    revision: number, query: GroupOptionQuery, loaded = 0, signal?: AbortSignal) {
    const page = kind === 'track'
      ? await this.api.getSearchViewTrackGroupOptions(viewId, groupRef, revision, query, signal)
      : await this.api.getSearchViewAlbumGroupOptions(viewId, groupRef, revision, query, signal);
    if (!sameWireInteger(page.revision.revision, revision) || page.groupRef !== groupRef)
      throw new Error('Group alternatives do not match the selected group and revision.');
    const items: GroupOptionsPanel['items'] = page.items.map((value, index) => {
      const position = Number(page.positions?.[index] ?? loaded + index + 1);
      return 'filename' in value
        ? { position, kind: 'track', ref: value.ref, value }
        : { position, kind: 'album', ref: value.ref, value };
    });
    return { items, nextCursor: page.nextCursor ?? null };
  }

  async loadMoreGroupOptions(): Promise<void> {
    const summary = this.state.summary;
    const panel = this.state.groupOptions;
    if (!summary || !panel || panel.loading || (panel.items.length > 0 && !panel.nextCursor && !panel.error)) return;
    const generation = this.generation;
    this.groupOptionsRequest?.abort();
    const request = new AbortController();
    this.groupOptionsRequest = request;
    const pending = { ...panel, loading: true, error: null };
    this.state = { ...this.state, groupOptions: pending };
    this.emit();
    try {
      const { items, nextCursor } = await this.readGroupOptions(panel.kind, summary.viewId, panel.groupRef, panel.revision,
        { cursor: panel.nextCursor, filterText: panel.filterText || undefined }, panel.items.length, request.signal);
      if (this.stopped || generation !== this.generation || this.state.groupOptions !== pending) return;
      const directoryFiles = new Map(this.state.directoryFiles);
      for (const item of items) if (item.kind === 'album') this.seedDirectoryPreview(item.value, directoryFiles);
      this.state = { ...this.state, directoryFiles, groupOptions: {
        ...pending, items: [...pending.items, ...items], nextCursor, loading: false,
      } };
    } catch (error) {
      if (this.stopped || generation !== this.generation || this.state.groupOptions !== pending) return;
      this.state = { ...this.state, groupOptions: { ...pending, loading: false, error: asError(error) } };
    }
    this.emit();
  }

  chooseGroupOption(groupRef: string, option: GroupOption): void {
    const panel = this.state.groupOptions;
    const chosen = panel?.items.find(item => item.ref === option.ref);
    if (!panel || panel.groupRef !== groupRef || panel.kind !== option.kind || !chosen) return;
    this.applyGroupOption(groupRef, chosen);
  }

  private applyGroupOption(groupRef: string, option: GroupOption, select = true): void {
    if (!this.selection.choose(groupRef, option, select)) return;
    const directoryFiles = new Map(this.state.directoryFiles);
    if (option.kind === 'album') this.seedDirectoryPreview(option.value, directoryFiles);
    this.state = { ...this.state, directoryFiles, groupOptions: null, choiceValidationError: null };
    this.emit();
    if (this.state.summary) this.validateVisibleChoices(this.state.summary);
    if (option.kind === 'album' && !option.value.initialFiles) void this.loadDirectoryFiles(option.ref);
  }

  async stepGroupOption(groupRef: string, direction: -1 | 1): Promise<void> {
    const summary = this.state.summary;
    const row = this.state.rows.find(item => item.ref === groupRef);
    if (!summary || !row || (row.kind !== 'track-group' && row.kind !== 'album-group') || this.state.optionSteps.get(groupRef)?.loading) return;
    const representative = row.value.representative.ref;
    const chosen = this.selection.value.chosenOptions.get(groupRef);
    const currentRef = this.selection.currentChoice(groupRef)?.ref ?? representative;
    const setStatus = (status: GroupOptionStep) => {
      this.state = { ...this.state, optionSteps: new Map(this.state.optionSteps).set(groupRef, status) };
      this.emit();
    };
    const pending = { loading: true, error: null };
    const ownsRequest = () => !this.stopped && this.state.optionSteps.get(groupRef) === pending;
    setStatus(pending);
    try {
      const query = direction === -1 ? { previousTo: currentRef } : { nextTo: currentRef };
      const { items: [target] } = await this.readGroupOptions(row.kind === 'track-group' ? 'track' : 'album',
        summary.viewId, groupRef, summary.revision, query);
      if (!ownsRequest()) return;
      if (this.state.summary?.viewId !== summary.viewId || !sameWireInteger(this.state.summary.revision, summary.revision)
        || this.selection.value.chosenOptions.get(groupRef)?.ref !== chosen?.ref) {
        setStatus({ loading: false, error: null });
        return;
      }
      if (target) this.applyGroupOption(groupRef, target, false);
      setStatus({ loading: false, error: null });
    } catch (error) {
      if (ownsRequest()) setStatus({ ...pending, loading: false, error: asError(error) });
    }
  }

  private hasVisibleDirectory(ref: string): boolean {
    if (this.state.rows.some(row => row.kind === 'directory' && row.ref === ref)) return true;
    if (this.state.rows.some(row => row.kind === 'album-group'
      && (row.value.representative.ref === ref
        || (this.selection.value.chosenOptions.get(row.ref)?.kind === 'album'
          && (this.selection.value.chosenOptions.get(row.ref)?.value as Schema<'SearchViewDirectoryDto'>).ref === ref)))) return true;
    return this.state.groupOptions?.items.some(option => option.kind === 'album' && option.ref === ref) ?? false;
  }

  async retrieveDirectory(ref: string): Promise<void> {
    const summary = this.state.summary;
    const row = this.state.rows.find(row => row.kind === 'directory' && row.ref === ref);
    const groupDirectory = this.state.rows
      .filter(row => row.kind === 'album-group')
      .map(row => this.selection.value.chosenOptions.get(row.ref)?.kind === 'album'
        ? this.selection.value.chosenOptions.get(row.ref)!.value as Schema<'SearchViewDirectoryDto'>
        : row.kind === 'album-group' ? row.value.representative : null)
      .find(directory => directory?.ref === ref);
    const panelDirectory = this.state.groupOptions?.items.find(option => option.kind === 'album' && option.ref === ref);
    const directory = row?.kind === 'directory' ? row.value : groupDirectory
      ?? (panelDirectory?.kind === 'album' ? panelDirectory.value : null);
    if (!summary || !directory || this.state.retrievals.get(ref)?.loading
      || this.retrievalJobs.has(ref) || this.retrievalInFlight.has(ref)) return;
    const generation = this.generation;
    // A lost response retries the exact accepted request, including its
    // revision and key. A received job response ends this logical request.
    const request = this.retrievalRequests.get(ref) ?? {
      viewId: summary.viewId,
      revision: summary.revision,
      directory: { ref, username: directory.username, folderPath: directory.folderPath },
      idempotencyKey: randomUUID(),
    };
    this.retrievalRequests.set(ref, request);
    // The full contents are every page: those already known now, the rest when the peer answers.
    this.directoryFileCounts.set(ref, allFiles);
    if (this.state.directoryFiles.get(ref)?.nextCursor) void this.loadDirectoryFiles(ref);
    const inFlight = Symbol();
    this.retrievalInFlight.set(ref, inFlight);
    this.state = { ...this.state, retrievals: new Map(this.state.retrievals).set(ref, { loading: true, error: null }) };
    this.emit();
    try {
      const job = await this.api.retrieveSearchViewDirectory(
        request.viewId, request.revision, request.directory, request.idempotencyKey);
      if (this.stopped || this.retrievalRequests.get(ref) !== request) return;
      if (!job.jobId) throw new Error('Folder retrieval did not return a job ID.');
      this.retrievalRequests.delete(ref);
      this.retrievalJobs.set(ref, job.jobId);
      if (generation !== this.generation) {
        this.schedulePoll();
        return;
      }
      await this.refresh();
      this.schedulePoll();
    } catch (error) {
      if (this.stopped || this.retrievalRequests.get(ref) !== request
        || (generation !== this.generation && !this.hasVisibleDirectory(ref))) return;
      this.state = { ...this.state, retrievals: new Map(this.state.retrievals).set(ref, { loading: false, error: asError(error) }) };
      this.emit();
    } finally {
      if (this.retrievalInFlight.get(ref) === inFlight) this.retrievalInFlight.delete(ref);
    }
  }

  async loadDirectoryFiles(ref: string): Promise<void> {
    const summary = this.state.summary;
    const generation = this.generation;
    const previous = this.state.directoryFiles.get(ref);
    if (!summary || this.stopped || previous?.loading || (previous && !previous.error && !previous.nextCursor)) return;
    const requestedCount = previous?.error
      ? this.directoryFileCounts.get(ref) ?? previous.items.length + nestedPageSize
      : Math.min(allFiles, Math.max(this.directoryFileCounts.get(ref) ?? 0, previous?.items.length ?? 0) + nestedPageSize);
    this.directoryFileCounts.set(ref, requestedCount);
    const pending = { ...previous, items: previous?.items ?? [],
      nextCursor: previous?.nextCursor ?? null, loading: true, error: null };
    this.state = { ...this.state, directoryFiles: new Map(this.state.directoryFiles).set(ref, pending) };
    this.emit();
    try {
      const page = await this.api.getSearchViewDirectoryFiles(summary.viewId, ref, summary.revision,
        pending.nextCursor, requestedCount - pending.items.length);
      if (generation !== this.generation || this.state.directoryFiles.get(ref) !== pending) return;
      if (!sameWireInteger(page.revision.revision, summary.revision) || page.directory.ref !== ref) {
        throw new Error('Directory file page does not match the requested directory and revision.');
      }
      this.selection.rememberFiles(page.items);
      this.state = { ...this.state, directoryFiles: new Map(this.state.directoryFiles).set(ref, {
        items: [...pending.items, ...page.items], directorySummary: page.directorySummary, partialSubfolders: page.partialSubfolders,
        nextCursor: page.nextCursor ?? null, loading: false, error: null,
      }) };
    } catch (error) {
      if (generation !== this.generation || this.state.directoryFiles.get(ref) !== pending) return;
      this.state = { ...this.state, directoryFiles: new Map(this.state.directoryFiles).set(ref, { ...pending, loading: false, error: asError(error) }) };
    }
    this.emit();
  }

  selectAll(selected: boolean): void {
    if (!this.selection.selectAll(selected)) return;
    this.state = { ...this.state };
    this.emit();
  }

  isSelected(ref: string, parentRef?: string): boolean {
    return this.selection.isSelected(ref, parentRef);
  }

  isDirectoryPathSelected(directoryRef: string, relativePath: string, filtered = false): boolean {
    return this.selection.isDirectoryPathSelected(directoryRef, relativePath, filtered);
  }

  toggleDirectoryPath(directoryRef: string, relativePath: string, selected: boolean, includeFilteredFiles = false): void {
    if (!this.selection.toggleDirectoryPath(directoryRef, relativePath, selected, includeFilteredFiles)) return;
    this.state = { ...this.state };
    this.emit();
  }

  selectedCount(): number { return this.selection.selectedCount(); }

  private syncSelectionCounts(): void {
    const summary = this.state.summary;
    if (!summary || this.stopped || !this.selection.needsCounts(this.visibleGroupRefs())) {
      this.countRequest?.abort();
      this.countRequest = null;
      this.countRequestKey = null;
      this.selection.clearCounts();
      if (this.state.selectionCountsLoading || this.state.selectionCountsError)
        this.state = { ...this.state, selectionCountsLoading: false, selectionCountsError: null };
      return;
    }
    const request = this.selection.input();
    const key = selectionCountKey(summary.viewId, request);
    // A selection can return to an earlier value after its count was cleared
    // (a click resets the range, then selects the same row). Reuse only a count
    // that is still pending or present for this exact selection.
    if (key === this.countRequestKey && (this.countRequest || this.selection.value.selectionCounts
      || this.state.selectionCountsError)) return;
    this.countRequest?.abort();
    this.countRequest = null;
    this.countRequestKey = key;
    // A refinement's membership check may already have supplied this exact count.
    if (this.selection.hasCurrentCounts()) {
      this.state = { ...this.state, selectionCountsLoading: false, selectionCountsError: null };
      return;
    }
    const controller = new AbortController();
    this.countRequest = controller;
    // Following a live revision recounts behind the counts already on display.
    this.state = { ...this.state, selectionCountsLoading: !this.selection.value.selectionCounts, selectionCountsError: null };
    void this.api.countSearchViewSelection(summary.viewId, request, controller.signal).then(counts => {
      if (this.stopped || this.countRequestKey !== key || controller.signal.aborted) return;
      if (!this.selection.acceptCounts(request, counts))
        throw new Error('Selection count does not match the requested selection and revision.');
      this.countRequest = null;
      this.state = { ...this.state, selectionCountsLoading: false };
      this.emit();
    }).catch(error => {
      if (this.stopped || this.countRequestKey !== key || controller.signal.aborted) return;
      this.countRequest = null;
      this.selection.clearCounts();
      this.state = { ...this.state, selectionCountsLoading: false, selectionCountsError: asError(error) };
      this.emit();
    });
  }

  private visibleGroupRefs(): string[] {
    return this.state.rows.filter(row => row.kind === 'track-group' || row.kind === 'album-group')
      .map(row => row.ref);
  }

  toggleAlbumGroupFile(groupRef: string, fileRefs: string[], selected: boolean): void {
    if (!this.setAlbumGroupFiles(groupRef, fileRefs, selected)) return;
    this.state = { ...this.state, choiceValidationError: null };
    this.emit();
    if (this.state.summary) this.validateVisibleChoices(this.state.summary);
  }

  private setAlbumGroupFiles(groupRef: string, fileRefs: string[], selected: boolean): boolean {
    const row = this.state.rows.find(row => row.kind === 'album-group' && row.ref === groupRef);
    if (row?.kind !== 'album-group') return false;
    const choice = this.selection.currentChoice(groupRef);
    const directoryRef = choice?.kind === 'album' ? choice.ref : row.value.representative.ref;
    const files = this.state.directoryFiles.get(directoryRef);
    const completeRefs = files && (!files.loading || files.refreshing) && !files.error && !files.nextCursor
      ? files.items.filter(file => file.file.visibility !== 'Locked').map(file => file.ref) : undefined;
    return this.selection.toggleAlbumFile(groupRef, row.value.representative, fileRefs, selected, completeRefs);
  }

  /** Resolves with the outcome to report, or null when nothing was sent or the view changed meanwhile. */
  async commit(options?: Schema<'SubmissionOptionsDto'>): ReturnType<SearchViewController['send']> {
    const outcome = await this.send(options);
    // What was requested is done with: left selected, the next download would request it again.
    if (outcome && 'receipt' in outcome && Number(outcome.receipt.submittedCount) > 0) this.selectAll(false);
    return outcome;
  }

  private async send(options?: Schema<'SubmissionOptionsDto'>): Promise<{ receipt: CommitSearchViewSelectionResponseDto } | { error: Error } | null> {
    const summary = this.state.summary;
    if (!summary || this.state.committing) return null;
    const generation = this.generation;
    const retry = this.selection.retry(options);
    if (!retry && (this.state.refining || this.state.refinementError || searchViewUnavailable(this.state))) return null;
    if (!retry && this.selectedCount() === 0) return null;
    if (!retry && this.selection.hasUnreadySelectedChoices(this.visibleGroupRefs()))
      return { error: new Error('A chosen source changed. Recheck or reselect it before downloading.') };
    const pending = retry ?? this.selection.captureCommit(options);
    this.state = { ...this.state, committing: true, error: null };
    this.emit();
    try {
      const receipt = await this.api.commitSearchView(pending.viewId, pending.request);
      if (generation !== this.generation) return null;
      this.state = { ...this.state, committing: false };
      this.selection.finishCommit(pending);
      this.emit();
      return { receipt };
    } catch (error) {
      if (generation !== this.generation) return null;
      // The daemon replays accepted receipts before resolving the issuing View.
      // A received 404 therefore rejects this request; an unknown outcome keeps
      // its exact command/key so a lost response can still be recovered.
      if (error instanceof DaemonApiError && error.status === 404)
        this.selection.finishCommit(pending);
      this.state = { ...this.state, committing: false };
      this.emit();
      return { error: asError(error) };
    }
  }

  /** Downloads these rows alone, whatever else is selected, and leaves the selection as it was. */
  async commitOnly({ ref, parentRef, folder }: SearchDownloadTarget, options?: Schema<'SubmissionOptionsDto'>): ReturnType<SearchViewController['commit']> {
    // A command whose outcome is unknown is retried as it was, before anything new.
    if (this.state.committing || this.selection.retry(options)) return null;
    const restore = this.selection.rangeBaseline(true);
    if (!this.selection.rangeBaseline(false)()) return null;
    if (folder && parentRef && typeof ref === 'string') this.selection.toggleDirectoryPath(parentRef, ref, true);
    else this.selection.toggle(ref, true, parentRef, parentRef ? this.state.directoryFiles.get(parentRef)?.items : undefined);
    // The command is captured before the first wait, so the selection can go straight back.
    const outcome = this.send(options);
    restore();
    this.state = { ...this.state };
    this.emit();
    return outcome;
  }

  async resolveSelectionSettings(options?: Schema<'SubmissionOptionsDto'>, signal?: AbortSignal): Promise<Schema<'ResolveSearchViewSelectionSettingsResponseDto'>> {
    const summary = this.state.summary;
    if (!summary) throw new Error('Search results are not available.');
    const { revision, selection, includedFileRefs, directoryPathRules } = this.selection.input();
    return this.api.resolveSearchViewSelectionSettings(summary.viewId,
      { revision, selection, includedFileRefs, directoryPathRules, options }, signal);
  }

  private cancelPageRequest(): void {
    this.request?.abort();
    this.request = null;
    this.state = { ...this.state, loadingMore: false };
  }

  private async reloadVisiblePages(summary: SearchViewSummaryDto, count: number,
    options?: { request?: AbortController; replaceProjection?: boolean; resetSelection?: boolean; sortOrder?: Schema<'SearchViewSortOrder'> }): Promise<boolean> {
    this.cancelPageRequest();
    // Opening a finished search rebuilds its projection from stored inputs.
    // Observe that catch-up without fetching or displaying intermediate pages.
    if (!options?.replaceProjection && this.pages.length === 0
      && this.state.job?.lifecycle.lifecycleState === 'Terminal' && !summary.isComplete) {
      this.state = { ...this.state, summary, phase: 'loading', error: null };
      this.emit();
      return true;
    }
    const replacing = options?.replaceProjection ?? false;
    const request = options?.request ?? new AbortController();
    const order = options?.sortOrder ?? this.state.sortOrder;
    this.request = request;
    try {
      const pages: SearchPage[] = [];
      let cursor: string | null = null;
      // The summary already proves an empty projection. Fetching its page
      // adds latency and traffic but cannot yield any cards.
      for (let index = 0; Number(summary.counters.topLevelItemCount) > 0 && index < count; index += 1) {
        const page = await this.loadPage(summary, cursor, order, request.signal);
        if (!sameWireInteger(page.revision, summary.revision)) {
          throw new Error('Search View page revision does not match its summary.');
        }
        pages.push(page);
        cursor = page.nextCursor ?? null;
        if (!cursor) break;
      }
      if (this.stopped || request.signal.aborted) return false;
      const directories: Schema<'SearchViewDirectoryDto'>[] = [];
      for (const page of pages) {
        for (const row of page.rows) {
          if (row.kind === 'directory') directories.push(row.value);
          if (row.kind === 'album-group') directories.push(row.value.representative);
        }
      }
      const orderingOnly = Boolean(options?.request) && !replacing;
      // Reordering the same snapshot cannot invalidate cached child pages or
      // advance a pinned selection. Retry/validation belongs to an actual refresh.
      const directoryFiles = orderingOnly ? new Map(this.state.directoryFiles)
        : await this.refreshDirectoryPages(summary, directories, request.signal);
      if (this.stopped || request.signal.aborted) return false;
      if (options?.resetSelection) this.selection.reset();
      const visibleRoots = new Set(directories.map(directory => directory.ref));
      const rebase = replacing ? this.selection.prepareRebase(summary, visibleRoots) : null;
      let checked: Schema<'CountSearchViewSelectionResponseDto'> | undefined;
      if (rebase?.validation) {
        try { checked = await this.api.countSearchViewSelection(summary.viewId, rebase.validation, request.signal); }
        catch { /* A replacement remains unbound when its roots cannot be validated. */ }
      }
      if (this.stopped || request.signal.aborted) return false;
      if (replacing) {
        this.selection.replaceProjection(summary, rebase, checked);
        this.state = { ...this.state, refining: false, refinementError: null, loadingMore: false,
          groupOptions: null, retrievals: new Map(),
          selectionCountsLoading: false, selectionCountsError: null,
          choiceValidationLoading: false, choiceValidationError: null };
      }
      this.state = { ...this.state, sortOrder: order,
        ...(options?.request ? { refining: false, refinementError: null } : {}) };
      this.pages = pages;
      this.publishPages(summary, directoryFiles);
      return true;
    } catch (error) {
      if (request.signal.aborted || this.stopped) return false;
      if (options?.request) throw error;
      this.state = { ...this.state, phase: this.pages.length ? 'ready' : 'failed', error: asError(error) };
      this.emit();
      return false;
    } finally {
      if (this.request === request) this.request = null;
    }
  }

  private async loadPage(summary: SearchViewSummaryDto, cursor: string | null, sortOrder: Schema<'SearchViewSortOrder'>, signal?: AbortSignal): Promise<SearchPage> {
    function page<T>(response: { revision: SearchViewFilePageDto['revision']; nextCursor?: string | null; items: T[] },
      row: (value: T) => SearchRow): SearchPage {
      return { revision: response.revision.revision, nextCursor: response.nextCursor, rows: response.items.map(row) };
    }
    const { viewId, revision } = summary;
    switch (this.state.draft?.resultMode ?? 'track') {
      case 'generic':
      case 'album':
        return page(await this.api.getSearchViewDirectories(viewId, revision, cursor, searchDirectoryPageSize, sortOrder, signal, this.folderOf?.ref),
          value => ({ kind: 'directory', ref: value.ref, value }));
      case 'song-groups':
        return page(await this.api.getSearchViewTrackGroups(viewId, revision, cursor, searchFilePageSize, signal),
          value => ({ kind: 'track-group', ref: value.ref, value }));
      case 'album-groups':
        return page(await this.api.getSearchViewAlbumGroups(viewId, revision, cursor, searchDirectoryPageSize, signal),
          value => ({ kind: 'album-group', ref: value.ref, value }));
      case 'track':
        return page(await this.api.getSearchViewFiles(viewId, revision, cursor, searchFilePageSize, sortOrder, signal),
          value => ({ kind: 'file', ref: value.ref, value }));
    }
  }

  private publishPages(summary: SearchViewSummaryDto, refreshedDirectories?: Map<string, DirectoryFilesPage>): void {
    const rows = this.pages.flatMap(page => page.rows);
    const directoryFiles = refreshedDirectories ?? (sameWireInteger(this.state.summary?.revision ?? -1, summary.revision)
      ? new Map(this.state.directoryFiles) : new Map<string, DirectoryFilesPage>());
    const retrievals = new Map(this.state.retrievals);
    for (const row of rows) {
      const choice = this.selection.currentChoice(row.ref);
      const value = row.kind === 'file' || row.kind === 'directory' ? row.value : choice?.value ?? row.value.representative;
      this.selection.rememberResult(row.ref, value.visibility === 'Locked');
      if (row.kind === 'directory') {
        if (!directoryFiles.has(row.ref)) this.seedDirectoryPreview(row.value, directoryFiles);
        if (!retrievals.has(row.ref)
          && (this.retrievalJobs.has(row.ref) || this.retrievalInFlight.has(row.ref)))
          retrievals.set(row.ref, { loading: true, error: null });
      } else if (row.kind === 'album-group') {
        if (!directoryFiles.has(row.value.representative.ref))
          this.seedDirectoryPreview(row.value.representative, directoryFiles);
        const ref = row.value.representative.ref;
        if (!retrievals.has(ref)
          && (this.retrievalJobs.has(ref) || this.retrievalInFlight.has(ref)))
          retrievals.set(ref, { loading: true, error: null });
      }
    }
    for (const files of directoryFiles.values())
      this.selection.rememberFiles(files.items);
    const previousPanel = this.state.groupOptions;
    const panelNeedsNewRevision = Boolean(previousPanel && !sameWireInteger(previousPanel.revision, summary.revision));
    const panelRow = panelNeedsNewRevision && previousPanel
      ? rows.find((row): row is Extract<SearchRow, { kind: 'track-group' | 'album-group' }> =>
        row.ref === previousPanel.groupRef && (row.kind === 'track-group' || row.kind === 'album-group')
        && (row.kind === 'track-group' ? 'track' : 'album') === previousPanel.kind)
      : null;
    const groupOptions = panelNeedsNewRevision
      ? panelRow ? this.groupOptionsPanel(panelRow, summary.revision, previousPanel?.filterText) : null
      : previousPanel;
    const { folderOf } = this;
    const [first] = rows;
    const opened = folderOf && !this.state.openedFolder && first?.kind === 'directory'
      && first.value.username === folderOf.username && folderOf.filename.startsWith(first.value.folderPath)
      && '\\/'.includes(folderOf.filename[first.value.folderPath.length]!) ? first : null;
    this.state = {
      ...this.state,
      phase: 'ready',
      openedFolder: opened?.ref ?? this.state.openedFolder,
      groupOptions,
      directoryFiles,
      retrievals,
      summary,
      rows,
      nextCursor: this.pages.at(-1)?.nextCursor ?? null,
      error: null,
    };
    this.emit();
    this.validateVisibleChoices(summary);
    if (panelRow) void this.loadMoreGroupOptions();
    if (opened && opened.value.retrievalState !== 'Complete') void this.retrieveDirectory(opened.ref);
  }

  private validateVisibleChoices(summary: SearchViewSummaryDto): void {
    const choices = this.selection.choicesToValidate(this.visibleGroupRefs());
    if (Object.keys(choices).length === 0) {
      this.choiceRequest?.abort();
      this.choiceRequest = null;
      this.choiceRequestKey = null;
      if (this.state.choiceValidationLoading || this.state.choiceValidationError) {
        this.state = { ...this.state, choiceValidationLoading: false, choiceValidationError: null };
        this.emit();
      }
      return;
    }
    const key = JSON.stringify([summary.viewId, summary.revision, choices]);
    if (this.choiceRequest && this.choiceRequestKey === key) return;
    this.choiceRequest?.abort();
    const request = new AbortController();
    this.choiceRequest = request;
    this.choiceRequestKey = key;
    this.state = { ...this.state, choiceValidationLoading: true, choiceValidationError: null };
    this.emit();
    void this.api.resolveSearchViewChosenOptions(summary.viewId,
      { revision: summary.revision, chosenOptions: choices }, request.signal).then(async resolved => {
      if (this.stopped || request.signal.aborted || this.choiceRequest !== request
        || !sameWireInteger(this.state.summary?.revision ?? -1, summary.revision)
        || this.state.summary?.viewId !== summary.viewId) return;
      if (!sameWireInteger(resolved.revision.revision, summary.revision))
        throw new Error('Chosen sources do not match the visible Search View revision.');
      const albums = resolved.items.flatMap(item => item.album
        && this.selection.value.chosenOptions.get(item.groupRef)?.ref === item.optionRef
        && !this.state.directoryFiles.has(item.album.ref) ? [item.album] : []);
      const restored = await this.refreshDirectoryPages(summary, albums, request.signal);
      if (this.stopped || request.signal.aborted || this.choiceRequest !== request
        || this.state.summary?.viewId !== summary.viewId
        || !sameWireInteger(this.state.summary.revision, summary.revision)) return;
      const directoryFiles = new Map(this.state.directoryFiles);
      for (const album of this.selection.acceptChoices(summary, choices, resolved)) {
        const files = restored.get(album.ref);
        if (files) {
          directoryFiles.set(album.ref, files);
          this.selection.rememberFiles(files.items);
        } else this.seedDirectoryPreview(album, directoryFiles);
      }
      this.state = { ...this.state, directoryFiles, choiceValidationLoading: false, choiceValidationError: null };
      this.emit();
    }).catch(error => {
      if (this.stopped || request.signal.aborted || this.choiceRequest !== request) return;
      this.state = { ...this.state, choiceValidationLoading: false,
        choiceValidationError: asError(error) };
      this.emit();
    }).finally(() => {
      if (this.choiceRequest === request) {
        this.choiceRequest = null;
        this.choiceRequestKey = null;
      }
    });
  }

  private async refreshDirectoryPages(summary: SearchViewSummaryDto,
    directories: Schema<'SearchViewDirectoryDto'>[], signal: AbortSignal): Promise<Map<string, DirectoryFilesPage>> {
    const result = new Map<string, DirectoryFilesPage>();
    const pending = new Map(this.state.directoryFiles);
    let loadingChanged = false;
    const reads = directories.map(async directory => {
      const ref = directory.ref;
      const current = this.state.directoryFiles.get(ref);
      if (this.state.summary?.viewId === summary.viewId
        && sameWireInteger(this.state.summary.revision, summary.revision) && current && !current.error) {
        result.set(ref, current);
        return;
      }
      const preview = directory.initialFiles;
      const requestedCount = Math.max(preview?.items.length ?? 0,
        this.directoryFileCounts.get(ref) ?? 0);
      const initial: DirectoryFilesPage = { items: [...(preview?.items ?? [])],
        directorySummary: directory, partialSubfolders: preview?.partialSubfolders, nextCursor: preview?.nextCursor ?? null, loading: false, error: null };
      result.set(ref, initial);
      // Only continued folders need another read. Never reuse a cursor or
      // append children from the previous revision: new arrivals can reorder.
      if (requestedCount <= initial.items.length || (preview && !preview.nextCursor)) return;
      if (current && !current.loading) {
        pending.set(ref, { ...current, loading: true, refreshing: true, error: null });
        loadingChanged = true;
      }
      try {
        const page = await this.api.getSearchViewDirectoryFiles(summary.viewId, ref, summary.revision,
          initial.nextCursor, requestedCount - initial.items.length, signal);
        if (!sameWireInteger(page.revision.revision, summary.revision) || page.directory.ref !== ref)
          throw new Error('Directory file page does not match the requested directory and revision.');
        result.set(ref, { items: [...initial.items, ...page.items],
          directorySummary: page.directorySummary ?? directory, partialSubfolders: page.partialSubfolders,
          nextCursor: page.nextCursor ?? null, loading: false, error: null });
      } catch (error) {
        result.set(ref, { ...initial, error: asError(error) });
      }
    });
    if (loadingChanged) {
      this.state = { ...this.state, directoryFiles: pending };
      this.emit();
    }
    await Promise.all(reads);
    return result;
  }

  private seedDirectoryPreview(directory: Schema<'SearchViewDirectoryDto'>, target: Map<string, DirectoryFilesPage>): void {
    const preview = directory.initialFiles;
    if (!preview) return;
    const ref = directory.ref;
    const previous = target.get(ref);
    if (previous && !previous.error) return;
    this.selection.rememberFiles(preview.items);
    target.set(ref, { items: [...preview.items], directorySummary: directory, partialSubfolders: preview.partialSubfolders,
      nextCursor: preview.nextCursor ?? null, loading: false, error: null });
  }

  private waitingForInitialResults(): boolean {
    return this.state.job?.lifecycle.lifecycleState === 'Terminal' && !this.state.summary?.isComplete
      && this.pages.length === 0 && !this.state.error;
  }

  private schedulePoll(): void {
    if (this.timer) clearTimeout(this.timer);
    if (this.observation && this.retrievalJobs.size === 0) return;
    if (this.stopped || !this.visible || searchViewUnavailable(this.state) || (this.state.summary?.isComplete && this.retrievalJobs.size === 0
      && this.state.job?.lifecycle.lifecycleState === 'Terminal')) return;
    this.timer = setTimeout(async () => {
      this.timer = null;
      await this.refresh();
      this.schedulePoll();
    }, this.waitingForInitialResults() ? 0 : this.pollIntervalMs);
  }

  private emit(): void {
    if (searchViewUnavailable(this.state)) {
      this.stopObservation();
      if (this.timer) clearTimeout(this.timer);
      this.timer = null;
    }
    this.selection.observe(this.state.summary);
    this.syncSelectionCounts();
    const value = this.current();
    for (const listener of this.listeners) listener(value);
  }

}

function asError(error: unknown): Error {
  return error instanceof Error ? error : new Error(String(error));
}
