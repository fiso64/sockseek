import { randomUUID } from '../../app/uuid';
import type { Schema, SearchViewSummaryDto } from '../../api/types';
import { sameWireInteger } from '../../api/types';

/** `position` is the option's one-based place in its group. */
export type GroupOption =
  | { kind: 'track'; ref: string; position?: number; value: Schema<'SearchViewFileDto'> }
  | { kind: 'album'; ref: string; position?: number; value: Schema<'SearchViewDirectoryDto'> };

/**
 * A group's chosen option. Its value and position describe the revision named by
 * `checkedAt`; `stale` means that revision no longer offers the option.
 */
export type ChosenOption = GroupOption & { readonly checkedAt: string | null; readonly stale: boolean };

export interface SearchSelectionState {
  readonly chosenOptions: ReadonlyMap<string, ChosenOption>;
  readonly albumFileSelections: ReadonlyMap<string, { optionRef: string; mode: 'Only' | 'AllExcept'; refs: ReadonlySet<string> }>;
  readonly selectedAll: boolean;
  readonly selectionRevision: number | null;
  readonly selectionNeedsReview: boolean;
  readonly selectionTopLevelCount: number | null;
  readonly selectionRefs: ReadonlySet<string>;
  readonly selectionCounts: Schema<'CountSearchViewSelectionResponseDto'> | null;
  /** Chosen items a later revision no longer held; reported until the selection next changes. */
  readonly selectionDroppedCount: number;
  readonly excludedFiles: ReadonlyMap<string, string>;
  readonly excludedFileIdentities: ReadonlyMap<string, Schema<'FileCandidateRefDto'>>;
  readonly includedFiles: ReadonlyMap<string, string>;
  readonly directoryPathRules: readonly Schema<'SearchViewDirectoryPathRuleDto'>[];
}

type DisplayedSelection = SearchSelectionState & { summary: SearchViewSummaryDto | null };
type CountRequest = Schema<'CountSearchViewSelectionRequestDto'>;
type Counts = Schema<'CountSearchViewSelectionResponseDto'>;
type DownloadOptions = Schema<'SubmissionOptionsDto'>;
export interface PendingSearchCommit {
  readonly viewId: string;
  readonly request: Schema<'CommitSearchViewSelectionRequestDto'>;
}

export interface SelectionRebase {
  readonly summary: SearchViewSummaryDto;
  readonly roots: readonly string[];
  readonly validation: CountRequest | null;
}

function hasPublishedProjection(summary: SearchViewSummaryDto | null): summary is SearchViewSummaryDto {
  return summary !== null && !sameWireInteger(summary.revision, 0);
}

export function selectionUsesEarlierRevision(state: DisplayedSelection): boolean {
  return state.summary !== null && state.selectionRevision !== null
    && !sameWireInteger(state.selectionRevision, state.summary.revision);
}

export function selectedSearchCount(state: DisplayedSelection): number {
  if (!hasPublishedProjection(state.summary) || state.selectionNeedsReview) return 0;
  // Counts are dropped whenever the selection changes. Those of the revision a
  // hand-picked selection just left stay on display until the recount arrives.
  if (state.selectionCounts && state.summary)
    return Number(state.selectionCounts.publicFileCount) === 0 ? 0
      : Number(state.summary.kind === 'Files' || state.summary.kind === 'TrackGroups'
        ? state.selectionCounts.publicFileCount : state.selectionCounts.selectedItemCount);
  return requestedSearchCount(state);
}

/** Whole results, including unfetched pages; file/subfolder exclusions remain partial. */
export function allSearchResultsSelected(state: DisplayedSelection): boolean {
  if (!hasPublishedProjection(state.summary) || state.selectionNeedsReview) return false;
  const wholeRoots = state.excludedFiles.size === 0 && state.albumFileSelections.size === 0
    && !state.directoryPathRules.some(rule => !rule.selected);
  if (state.selectedAll) return state.selectionRefs.size === 0 && wholeRoots;
  // Ordinary views can also be fully selected one file at a time. Reuse the
  // exact counts already requested by the toolbar; group totals include
  // alternative sources, so their completeness is determined by group choices.
  if (state.summary.kind !== 'TrackGroups' && state.summary.kind !== 'AlbumGroups'
    && !state.directoryPathRules.some(rule => rule.includeFilteredFiles)
    && state.selectionCounts && sameWireInteger(state.selectionCounts.revision, state.summary.revision))
    return BigInt(state.summary.counters.projectedPublicFileCount) > 0n
      && BigInt(state.selectionCounts.publicFileCount) === BigInt(state.summary.counters.projectedPublicFileCount);
  // Album refs can name folders or individual files: their number alone cannot
  // establish that every folder is fully selected before the count arrives.
  return state.summary.kind !== 'AlbumDirectories' && wholeRoots && selectionScopeSize(state) > 0
    && state.selectionRefs.size === selectionScopeSize(state);
}

function requestedSearchCount(state: DisplayedSelection): number {
  if (!state.selectedAll) {
    const selectedRoots = new Set(state.selectionRefs);
    const selectedBranches = new Set(state.directoryPathRules
      .filter(rule => rule.selected && !selectedRoots.has(rule.directoryRef))
      .map(rule => rule.directoryRef));
    return state.selectionRefs.size + state.includedFiles.size + selectedBranches.size;
  }
  const selectedBranches = new Set(state.directoryPathRules
    .filter(rule => rule.selected && state.selectionRefs.has(rule.directoryRef))
    .map(rule => rule.directoryRef));
  return Math.max(0, selectionScopeSize(state) - state.selectionRefs.size) + state.includedFiles.size + selectedBranches.size;
}

function selectionScopeSize(state: DisplayedSelection): number {
  if (state.selectionTopLevelCount !== null)
    return state.selectionTopLevelCount;
  return Number(state.summary?.kind === 'Files'
    ? state.summary.counters.selectableOptionCount : state.summary?.counters.topLevelItemCount ?? 0);
}

function choiceRevisionKey(summary: SearchViewSummaryDto): string {
  return `${summary.viewId}:${String(summary.revision)}`;
}

/** The group's choice, once it has been checked against the shown revision and is still offered. */
export function currentChoice(chosenOptions: SearchSelectionState['chosenOptions'],
  summary: SearchViewSummaryDto | null | undefined, groupRef: string): ChosenOption | undefined {
  const choice = chosenOptions.get(groupRef);
  return choice && summary && !choice.stale && choice.checkedAt === choiceRevisionKey(summary) ? choice : undefined;
}

export function selectionCountKey(viewId: string, request: Schema<'CountSearchViewSelectionRequestDto'>): string {
  // Sorting set-derived refs ignores insertion order; revision and the complete
  // selection expression still invalidate any formerly exact count.
  return JSON.stringify([viewId, request.revision, request.selection.mode,
    [...request.selection.refs].sort(), [...(request.excludedFileRefs ?? [])].sort(),
    Object.entries(request.excludedFileIdentities ?? {}).sort(([a], [b]) => a.localeCompare(b)),
    [...(request.includedFileRefs ?? [])].sort(),
    Object.entries(request.chosenOptions ?? {}).sort(([a], [b]) => a.localeCompare(b)),
    Object.entries(request.albumFileSelections ?? {}).map(([ref, files]) =>
      [ref, files.mode, [...files.refs].sort()]).sort(([a], [b]) => String(a).localeCompare(String(b))),
    request.directoryPathRules ?? []]);
}

/** Browser-owned selection intent. Network operations only supply facts/results;
 * all changes to membership, revision binding, choices and retries happen here. */
export class SearchSelection {
  private state: SearchSelectionState = emptySelection();
  private summary: SearchViewSummaryDto | null = null;
  // Child selections retain their parent even when the displayed page changes.
  private selectedFileParents = new Map<string, string>();
  private knownFiles = new Map<string, { relativePath: string; identity: Schema<'FileCandidateRefDto'> }>();
  checkedFileIdentities(): Schema<'FileCandidateRefDto'>[] {
    return [...this.state.includedFiles.keys()].flatMap(ref => {
      const entry = this.knownFiles.get(ref);
      return entry ? [entry.identity] : [];
    });
  }
  private lockedRefs = new Set<string>();
  private pending: PendingSearchCommit | null = null;
  private countedSelection: string | null = null;

  get value(): SearchSelectionState { return this.state; }
  get pendingCommit(): PendingSearchCommit | null { return this.pending; }

  snapshot(): SearchSelectionState {
    return { ...this.state,
      selectionRefs: new Set(this.state.selectionRefs),
      excludedFiles: new Map(this.state.excludedFiles),
      excludedFileIdentities: new Map(this.state.excludedFileIdentities),
      includedFiles: new Map(this.state.includedFiles),
      directoryPathRules: [...this.state.directoryPathRules],
      chosenOptions: new Map(this.state.chosenOptions),
      albumFileSelections: new Map([...this.state.albumFileSelections]
        .map(([ref, selection]) => [ref, { ...selection, refs: new Set(selection.refs) }])),
    };
  }

  reset(): void {
    this.state = emptySelection();
    this.countedSelection = null;
    this.summary = null;
    this.pending = null;
    this.selectedFileParents.clear();
    this.knownFiles.clear();
    this.lockedRefs.clear();
  }

  observe(summary: SearchViewSummaryDto | null): void {
    this.summary = summary;
    if (!this.hasSelection()) {
      if (this.state.selectionRevision !== null)
        this.state = { ...this.state, selectionRevision: null, selectionTopLevelCount: null };
    } else if (!this.state.selectionNeedsReview && hasPublishedProjection(summary)
      // Results keep their refs between revisions, so hand-picked items follow the
      // latest one; its count names any that were retired. "Everything" stays with
      // the revision it was chosen in: later arrivals were never seen.
      // An uncertain download keeps the selection exactly as it was sent.
      && (this.state.selectionRevision === null || !this.state.selectedAll && !this.pending
        && !sameWireInteger(this.state.selectionRevision, summary.revision))) {
      this.state = { ...this.state, selectionRevision: summary.revision,
        selectionTopLevelCount: Number(summary.kind === 'Files'
          ? summary.counters.selectableOptionCount : summary.counters.topLevelItemCount) };
    }
  }

  rememberFiles(files: readonly Schema<'SearchViewDirectoryFileDto'>[]): void {
    for (const file of files) {
      this.knownFiles.set(file.ref, { relativePath: file.relativePath,
        identity: { username: file.file.peer.username, filename: file.file.remoteFilename } });
      this.rememberResult(file.ref, file.file.visibility === 'Locked');
    }
  }

  rememberResult(ref: string, locked: boolean): void {
    if (locked) this.lockedRefs.add(ref);
    else this.lockedRefs.delete(ref);
  }

  private changed(): void {
    this.pending = null;
    if (this.state.selectionDroppedCount) this.state = { ...this.state, selectionDroppedCount: 0 };
    this.observe(this.summary);
    if (!this.countedSelection || !this.summary || this.countedSelection !== selectionCountKey(this.summary.viewId, this.input()))
      this.clearCounts();
  }

  clearCounts(): void {
    this.countedSelection = null;
    if (this.state.selectionCounts) this.state = { ...this.state, selectionCounts: null };
  }

  acceptCounts(request: CountRequest, counts: Counts): boolean {
    if (!this.summary || !sameWireInteger(counts.revision, request.revision)
      || selectionCountKey(this.summary.viewId, request)
        !== selectionCountKey(this.summary.viewId, this.input())) return false;
    this.state = { ...this.state, selectionCounts: counts };
    this.countedSelection = selectionCountKey(this.summary.viewId, request);
    // A live revision retired these, for example a folder absorbed by its parent.
    const missing = counts.missingRefs ?? [];
    if (missing.length && this.toggle(missing, false))
      this.state = { ...this.state, selectionDroppedCount: missing.length };
    return true;
  }

  /** Whether the displayed counts belong to the selection as it now stands. */
  hasCurrentCounts(): boolean {
    return this.state.selectionCounts !== null && this.summary !== null
      && this.countedSelection === selectionCountKey(this.summary.viewId, this.input());
  }

  selectedCount(): number { return selectedSearchCount({ ...this.state, summary: this.summary }); }

  needsCounts(visibleGroups: readonly string[]): boolean {
    // Exclusions from a wider projection cannot prove that AllExcept is empty.
    const displayed = { ...this.state, summary: this.summary };
    const maySelectUnexcludedItems = this.state.selectedAll
      && this.state.selectionRefs.size > 0 && selectionScopeSize(displayed) > 0;
    return hasPublishedProjection(this.summary) && !this.state.selectionNeedsReview
      && (maySelectUnexcludedItems || requestedSearchCount(displayed) > 0)
      && !this.hasUnreadySelectedChoices(visibleGroups);
  }

  hasUnreadySelectedChoices(visibleGroups: readonly string[]): boolean {
    if (selectionUsesEarlierRevision({ ...this.state, summary: this.summary })) return false;
    return visibleGroups.some(ref => this.state.chosenOptions.has(ref)
      && this.isSelected(ref) && !this.currentChoice(ref));
  }
  toggle(items: string | readonly string[], selected: boolean, parentRef?: string, files?: readonly Schema<'SearchViewDirectoryFileDto'>[]): boolean {
    if (this.selectionReadOnly()) return false;
    const targets = new Set((typeof items === 'string' ? [items] : items).filter(ref => !selected || !this.lockedRefs.has(ref)));
    if (!targets.size) return false;
    const refs = new Set(this.state.selectionRefs);
    const excludedFiles = new Map(this.state.excludedFiles);
    const excludedFileIdentities = new Map(this.state.excludedFileIdentities);
    const includedFiles = new Map(this.state.includedFiles);
    const generic = this.summary?.kind === 'GenericDirectories';
    for (const ref of targets) {
      refs.delete(ref);
      excludedFiles.delete(ref);
      excludedFileIdentities.delete(ref);
      includedFiles.delete(ref);
      if (parentRef && (generic || this.state.selectedAll || this.isSelected(parentRef))) {
        const inherited = generic ? this.directoryPathInheritance(parentRef, this.knownFiles.get(ref)?.relativePath) : this.isSelected(parentRef);
        if (selected && !inherited) includedFiles.set(ref, parentRef);
        if (!selected && inherited) excludedFiles.set(ref, parentRef);
      } else if (selected !== this.state.selectedAll) refs.add(ref);
      if (parentRef && refs.has(ref) && !this.state.selectedAll) this.selectedFileParents.set(ref, parentRef);
      else this.selectedFileParents.delete(ref);
    }
    if (!selected && files && excludedFiles.size) {
      for (const { ref, file } of files) if (targets.has(ref) && excludedFiles.has(ref))
        excludedFileIdentities.set(ref, { username: file.peer.username, filename: file.remoteFilename });
    }
    let directoryPathRules = this.state.directoryPathRules;
    let albumFileSelections = this.state.albumFileSelections;
    if (!parentRef) {
      directoryPathRules = directoryPathRules.filter(rule => !targets.has(rule.directoryRef));
      const albums = new Map(albumFileSelections);
      for (const ref of targets) albums.delete(ref);
      albumFileSelections = albums;
      for (const [fileRef, parent] of includedFiles) if (targets.has(parent)) includedFiles.delete(fileRef);
      for (const [fileRef, parent] of this.selectedFileParents) {
        if (targets.has(parent)) {
          refs.delete(fileRef);
          this.selectedFileParents.delete(fileRef);
        }
      }
      for (const [fileRef, parent] of excludedFiles) {
        if (targets.has(parent)) {
          excludedFiles.delete(fileRef);
          excludedFileIdentities.delete(fileRef);
        }
      }
    }
    this.state = { ...this.state, selectionRefs: refs, excludedFiles, excludedFileIdentities, includedFiles, directoryPathRules, albumFileSelections };
    this.changed();
    return true;
  }

  /** Reapply a moving range over its original membership, keeping current group choices. */
  rangeBaseline(additive: boolean): () => boolean {
    const base = additive ? this.state : emptySelection();
    const parents = additive ? new Map(this.selectedFileParents) : new Map<string, string>();
    return () => {
      if (this.selectionReadOnly()) return false;
      this.state = { ...this.state, selectedAll: base.selectedAll, selectionRefs: base.selectionRefs,
        excludedFiles: base.excludedFiles, excludedFileIdentities: base.excludedFileIdentities, includedFiles: base.includedFiles,
        directoryPathRules: base.directoryPathRules, albumFileSelections: base.albumFileSelections };
      this.selectedFileParents = new Map(parents);
      this.changed();
      return true;
    };
  }

  selectAll(selected: boolean): boolean {
    if (selected && this.selectionReadOnly()) return false;
    this.selectedFileParents.clear();
    this.state = {
      ...this.state,
      selectedAll: selected,
      selectionRevision: null,
      selectionNeedsReview: false,
      selectionTopLevelCount: null,
      selectionRefs: new Set(),
      excludedFiles: new Map(),
      excludedFileIdentities: new Map(),
      includedFiles: new Map(),
      directoryPathRules: [],
      albumFileSelections: new Map(),
    };
    this.changed();
    return true;
  }

  isSelected(ref: string, parentRef?: string): boolean {
    if (this.selectionReadOnly() || this.lockedRefs.has(ref)) return false;
    if (parentRef) {
      if (this.summary?.kind === 'GenericDirectories') {
        if (this.state.excludedFiles.has(ref)) return false;
        if (this.state.includedFiles.has(ref)) return true;
        return this.directoryPathInheritance(parentRef, this.knownFiles.get(ref)?.relativePath);
      }
      const album = this.state.albumFileSelections.get(parentRef);
      if (album) return this.isSelected(parentRef) && (album.mode === 'Only' ? album.refs.has(ref) : !album.refs.has(ref));
      if (this.state.excludedFiles.has(ref)) return false;
      if (this.isSelected(parentRef)) return true;
      if (this.state.selectedAll) return this.state.includedFiles.has(ref);
    }
    return this.selectedRef(ref);
  }

  private selectedRef(ref: string): boolean {
    return this.state.selectedAll ? !this.state.selectionRefs.has(ref) : this.state.selectionRefs.has(ref);
  }

  private directoryPathInheritance(directoryRef: string, relativePath?: string, includeExact = false, filtered = false): boolean {
    let selected = !filtered && this.isSelected(directoryRef);
    if (relativePath === undefined) return selected;
    const normalized = relativePath.replace(/\\/g, '/');
    let bestLength = -1;
    for (const rule of this.state.directoryPathRules) {
      if (rule.directoryRef !== directoryRef || rule.relativePath.length <= bestLength
        || !(rule.relativePath === '' || normalized.startsWith(`${rule.relativePath}/`)
          || includeExact && normalized === rule.relativePath)) continue;
      bestLength = rule.relativePath.length;
      selected = rule.selected && (!filtered || rule.includeFilteredFiles);
    }
    return selected;
  }

  isDirectoryPathSelected(directoryRef: string, relativePath: string, filtered = false): boolean {
    return this.directoryPathInheritance(directoryRef, relativePath, true, filtered);
  }

  toggleDirectoryPath(directoryRef: string, relativePath: string, selected: boolean, includeFilteredFiles = false): boolean {
    if (this.summary?.kind !== 'GenericDirectories') return false;
    if (this.selectionReadOnly()) return false;
    if (relativePath === '') this.toggle(directoryRef, selected);
    const rules = this.state.directoryPathRules.filter(rule => rule.directoryRef !== directoryRef
      || (rule.relativePath !== relativePath && !rule.relativePath.startsWith(`${relativePath}/`)));
    rules.push({ directoryRef, relativePath, selected, includeFilteredFiles });
    const excludedFiles = new Map(this.state.excludedFiles);
    const excludedFileIdentities = new Map(this.state.excludedFileIdentities);
    const includedFiles = new Map(this.state.includedFiles);
    for (const [ref, parent] of [...includedFiles, ...excludedFiles]) {
      if (parent !== directoryRef || !this.knownFiles.get(ref)?.relativePath.replace(/\\/g, '/').startsWith(`${relativePath}/`)) continue;
      includedFiles.delete(ref);
      excludedFiles.delete(ref);
      excludedFileIdentities.delete(ref);
    }
    this.state = { ...this.state, directoryPathRules: rules, includedFiles, excludedFiles, excludedFileIdentities };
    this.changed();
    return true;
  }

  currentChoice(groupRef: string): ChosenOption | undefined {
    return currentChoice(this.state.chosenOptions, this.summary, groupRef);
  }

  input(revision: number = this.state.selectionRevision ?? this.summary!.revision): Schema<'CountSearchViewSelectionRequestDto'> {
    const albumFileSelections = Object.fromEntries([...this.state.albumFileSelections]
      .filter(([ref]) => this.selectedRef(ref))
      .map(([ref, selection]) => [ref, { mode: selection.mode, refs: [...selection.refs] }]));
    return {
      revision,
      selection: { mode: this.state.selectedAll ? 'AllExcept' : 'Only', refs: [...this.state.selectionRefs] },
      excludedFileRefs: [...this.state.excludedFiles.keys()],
      excludedFileIdentities: Object.fromEntries(this.state.excludedFileIdentities),
      includedFileRefs: [...this.state.includedFiles.keys()],
      chosenOptions: Object.fromEntries([...this.state.chosenOptions]
        .filter(([ref]) => this.selectedRef(ref))
        .map(([ref, option]) => [ref, option.ref])),
      albumFileSelections,
      directoryPathRules: [...this.state.directoryPathRules],
    };
  }

  private hasSelection(): boolean {
    return this.state.selectedAll || this.state.selectionRefs.size > 0
      || this.state.includedFiles.size > 0 || this.state.directoryPathRules.length > 0;
  }

  private selectionReadOnly(): boolean {
    return this.state.selectionNeedsReview || selectionUsesEarlierRevision({ ...this.state, summary: this.summary });
  }

  choose(groupRef: string, option: GroupOption, select = true): boolean {
    if (this.selectionReadOnly() || (select && option.value.visibility === 'Locked')) return false;
    this.rememberResult(groupRef, option.value.visibility === 'Locked');
    const chosenOptions = new Map(this.state.chosenOptions).set(groupRef, { ...option, stale: false,
      checkedAt: this.summary ? choiceRevisionKey(this.summary) : this.state.chosenOptions.get(groupRef)?.checkedAt ?? null });
    const refs = new Set(this.state.selectionRefs);
    const albumFileSelections = new Map(this.state.albumFileSelections);
    const subset = albumFileSelections.get(groupRef);
    if (subset || select) {
      // File refs belong to one pressing. Previewing another starts unchecked.
      // Returning to the same pressing restores its exact track selection.
      const selected = select || subset?.optionRef === option.ref;
      if (selected === this.state.selectedAll) refs.delete(groupRef); else refs.add(groupRef);
      if (select && subset?.optionRef !== option.ref) albumFileSelections.delete(groupRef);
    }
    this.state = { ...this.state, chosenOptions, albumFileSelections, selectionRefs: refs };
    this.changed();
    return true;
  }

  toggleAlbumFile(groupRef: string, representative: Schema<'SearchViewDirectoryDto'>,
    files: string | readonly string[], selected: boolean, completeFileRefs?: readonly string[]): boolean {
    if (this.selectionReadOnly()) return false;
    const targets = (typeof files === 'string' ? [files] : files).filter(ref => !selected || !this.lockedRefs.has(ref));
    if (!targets.length) return false;
    // File refs belong to one folder, so ticking them pins the folder shown: the representative unless another is chosen.
    const chosenOptions = this.currentChoice(groupRef)?.kind === 'album' ? this.state.chosenOptions
      : new Map(this.state.chosenOptions).set(groupRef, {
        kind: 'album', ref: representative.ref.ref, position: 1, value: representative,
        checkedAt: choiceRevisionKey(this.summary!), stale: false,
      });
    const wasSelected = this.isSelected(groupRef);
    const optionRef = chosenOptions.get(groupRef)!.ref;
    const saved = this.state.albumFileSelections.get(groupRef);
    const previous = saved?.optionRef === optionRef ? saved : undefined;
    const mode = previous?.mode ?? (wasSelected ? 'AllExcept' : 'Only');
    const refs = new Set(previous?.refs ?? []);
    for (const ref of targets) {
      if (selected === (mode === 'Only')) refs.add(ref);
      else refs.delete(ref);
    }
    const allLoadedRefsMatch = completeFileRefs !== undefined && completeFileRefs.length > 0
      && completeFileRefs.every(ref => refs.has(ref));
    const selectionRefs = new Set(this.state.selectionRefs);
    const groupSelected = mode === 'AllExcept' ? !allLoadedRefsMatch : refs.size > 0;
    if (groupSelected === this.state.selectedAll) selectionRefs.delete(groupRef);
    else selectionRefs.add(groupRef);
    const albumFileSelections = new Map(this.state.albumFileSelections);
    if (!groupSelected || (mode === 'AllExcept' && refs.size === 0) || (mode === 'Only' && allLoadedRefsMatch)) albumFileSelections.delete(groupRef);
    else albumFileSelections.set(groupRef, { optionRef, mode, refs });
    this.state = { ...this.state, selectionRefs, chosenOptions, albumFileSelections };
    this.changed();
    return true;
  }

  choicesToValidate(visibleGroups: readonly string[]): Record<string, string> {
    return Object.fromEntries(visibleGroups.flatMap(ref => {
      const choice = this.state.chosenOptions.get(ref);
      return choice && this.summary && choice.checkedAt !== choiceRevisionKey(this.summary)
        ? [[ref, choice.ref]] : [];
    }));
  }

  acceptChoices(summary: SearchViewSummaryDto, choices: Record<string, string>,
    resolved: Schema<'ResolveSearchViewChosenOptionsResponseDto'>): Schema<'SearchViewDirectoryDto'>[] {
    if (this.summary?.viewId !== summary.viewId
      || !sameWireInteger(this.summary.revision, summary.revision)) return [];
    const byGroup = new Map(resolved.items.map(item => [item.groupRef, item]));
    const chosenOptions = new Map(this.state.chosenOptions);
    const albums: Schema<'SearchViewDirectoryDto'>[] = [];
    for (const [groupRef, optionRef] of Object.entries(choices)) {
      const choice = chosenOptions.get(groupRef);
      if (choice?.ref !== optionRef) continue;
      const item = byGroup.get(groupRef);
      const checked = { ref: optionRef, checkedAt: choiceRevisionKey(summary), stale: false,
        position: item?.position == null ? undefined : Number(item.position) };
      if (item?.optionRef !== optionRef || !(item.track || item.album)) chosenOptions.set(groupRef, { ...choice, ...checked, stale: true });
      else if (item.track) chosenOptions.set(groupRef, { ...checked, kind: 'track', value: item.track });
      else if (item.album) {
        chosenOptions.set(groupRef, { ...checked, kind: 'album', value: item.album });
        albums.push(item.album);
      }
    }
    this.state = { ...this.state, chosenOptions };
    return albums;
  }

  private roots(): Set<string> {
    return new Set([...this.state.selectionRefs,
      ...this.state.directoryPathRules.map(rule => rule.directoryRef),
      ...this.state.includedFiles.values(), ...this.state.excludedFiles.values()]);
  }

  prepareRebase(summary: SearchViewSummaryDto, visibleRoots: ReadonlySet<string>): SelectionRebase | null {
    if (summary.kind !== 'GenericDirectories' || !hasPublishedProjection(summary)) return null;
    const roots = [...this.roots()];
    return { summary, roots, validation: roots.some(ref => !visibleRoots.has(ref))
      ? { revision: summary.revision, selection: { mode: 'Only', refs: roots } } : null };
  }

  replaceProjection(summary: SearchViewSummaryDto, rebase: SelectionRebase | null, counts?: Counts): void {
    this.pending = null;
    this.countedSelection = null;
    this.state = { ...this.state, selectionRevision: null, selectionTopLevelCount: null,
      selectionCounts: null, selectionNeedsReview: summary.kind === 'GenericDirectories' && this.hasSelection() };
    if (rebase && rebase.summary === summary) {
      const roots = this.roots();
      const valid = rebase.roots.length === roots.size && rebase.roots.every(ref => roots.has(ref))
        && (!rebase.validation || counts && sameWireInteger(counts.revision, summary.revision)
          && Number(counts.selectedItemCount) === roots.size);
      if (valid) {
        this.state = { ...this.state, selectionNeedsReview: false,
          selectionRevision: summary.revision,
          selectionTopLevelCount: Number(summary.counters.topLevelItemCount) };
        // Validation of roots is reusable only when it is the entire count request.
        if (counts && rebase.validation && selectionCountKey(summary.viewId, rebase.validation)
          === selectionCountKey(summary.viewId, this.input(summary.revision))) {
          this.state = { ...this.state, selectionCounts: counts };
          this.countedSelection = selectionCountKey(summary.viewId, rebase.validation);
        }
      }
    }
    this.observe(summary);
  }

  retry(options?: DownloadOptions): PendingSearchCommit | null {
    if (this.pending && JSON.stringify(this.pending.request.options) !== JSON.stringify(options))
      this.pending = null;
    return this.pending;
  }

  captureCommit(options?: DownloadOptions): PendingSearchCommit {
    if (!this.summary) throw new Error('Search results are not available.');
    // Sever nested UI settings/rules once; an uncertain command is never edited.
    return this.pending ??= {
      viewId: this.summary.viewId,
      request: structuredClone({ ...this.input(), options,
        useRepresentativeWhenUnchosen: this.summary.kind === 'TrackGroups' || this.summary.kind === 'AlbumGroups',
        idempotencyKey: randomUUID() }),
    };
  }

  finishCommit(pending: PendingSearchCommit): void {
    if (this.pending === pending) this.pending = null;
  }
}

function emptySelection(): SearchSelectionState {
  return {
    chosenOptions: new Map(),
    albumFileSelections: new Map(),
    selectedAll: false,
    selectionRevision: null,
    selectionNeedsReview: false,
    selectionTopLevelCount: null,
    selectionRefs: new Set(),
    selectionCounts: null,
    selectionDroppedCount: 0,
    excludedFiles: new Map(),
    excludedFileIdentities: new Map(),
    includedFiles: new Map(),
    directoryPathRules: [],
  };
}
