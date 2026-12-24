import { daemonApi } from '../../api/client';
import type { Schema } from '../../api/types';
import { projectSelection, selectSubtrees } from '../../app/tree-selection';
import type { PreviewState } from './preview-controller';

/** What a review chose, as both starting its jobs and saving it as a wishlist item take it. */
export type ReviewChoice = { selection: Schema<'RefSelectionExpressionDto'>; subtreeOverrides: Schema<'JobPreviewSelectionOverrideDto'>[] };

/** A row's ref is its path in the review: its parent's, a slash and its place there. */
function parentRef(ref: string): string | null {
  const separator = ref.lastIndexOf('/');
  return separator < 0 ? null : ref.slice(0, separator);
}

/**
 * The choice made in a review of a job preview: everything or nothing, and the rows that differ.
 *
 * A review of a wishlist item starts from what the item excludes now. Saving it stores exactly what
 * the review leaves unchosen, so until those rows are shown nothing can be chosen or saved: a review
 * saved before then would drop every exclusion.
 */
export class ReviewSelection {
  #preview: () => PreviewState;
  #itemId: () => string | undefined;
  #newOnly: () => boolean | undefined;
  #all = $state(true);
  #chosen = $state.raw<ReadonlySet<string>>(new Set());
  #unchosen = $state.raw<ReadonlySet<string>>(new Set());
  // The rows the wishlist item excludes, and the preview they were read for.
  #excluded = $state<string[]>([]);
  #shown = $state<string | null>(null);
  #asked: string | null = null;

  /** `newOnly`: whether the item also excludes what it does not list yet. Undefined where that is not asked, and as it stands. */
  constructor(preview: () => PreviewState, itemId: () => string | undefined, newOnly: () => boolean | undefined) {
    this.#preview = preview;
    this.#itemId = itemId;
    this.#newOnly = newOnly;
  }

  /** Rows an item excludes count as one each, loaded or not. */
  readonly counts = $derived.by(() => new Map([...this.#excluded.map((ref) => [ref, 1] as const),
    ...[...this.#preview().branches.values()].flatMap((page) => page.items.map((node) => [node.ref, Number(node.selectableSubtreeCount)] as const))]));
  readonly #projection = $derived.by(() => projectSelection(this.#chosen, this.#unchosen, parentRef,
    ref => this.counts.get(ref) ?? 0, this.#all, Number(this.#preview().summary?.selectableNodeCount ?? 0)));
  /** The item's exclusions are still to be shown. */
  readonly awaitingExcluded = $derived.by(() => {
    const summary = this.#preview().summary;
    return Boolean(this.#itemId() && summary && this.#shown !== summary.previewId);
  });

  /** Everything is chosen, or was but for some rows unticked since. */
  get all(): boolean {
    const chosen = this.selectedCount;
    return chosen === Number(this.#preview().summary?.selectableNodeCount ?? 0) || chosen > 0 && this.#all;
  }
  get selectedCount(): number { return this.#projection.total; }
  /** Nothing was unticked: everything is chosen as the review began. */
  get untouched(): boolean { return this.#all && !this.#chosen.size && !this.#unchosen.size; }
  selectedUnder(ref: string): number { return this.#projection.subtreeCount(ref); }

  get choice(): ReviewChoice {
    return { selection: { mode: this.#all ? 'AllExcept' : 'Only', refs: [] },
      subtreeOverrides: [...[...this.#chosen].map(ref => ({ ref, selected: true })), ...[...this.#unchosen].map(ref => ({ ref, selected: false }))] };
  }

  /** A new review, or none: rows of the last one mean nothing to it. */
  begin(all = true): void {
    this.#chooseAll(all);
    this.#excluded = [];
  }

  #chooseAll(all: boolean): void {
    this.#all = all;
    this.#chosen = new Set();
    this.#unchosen = new Set();
  }

  toggle(ref: string, selected: boolean): void { this.beginRange()([ref], selected); }

  /** Each range replaces the last from the choice as it is now, so that a range can also shrink. */
  beginRange(): (refs: string[], selected: boolean) => void {
    const chosen = this.#chosen, unchosen = this.#unchosen;
    return (refs, selected) => {
      if (this.awaitingExcluded) return;
      const next = selectSubtrees(refs, selected, chosen, unchosen, parentRef, this.#all);
      this.#chosen = next.included;
      this.#unchosen = next.excluded;
    };
  }

  toggleAll(): void {
    if (this.awaitingExcluded) return;
    this.#chooseAll(!this.all);
  }

  /** Shows what the item excludes in a preview that is ready, once per preview. Rejects when that could not be read. */
  async showExcluded(): Promise<void> {
    const summary = this.#preview().summary, itemId = this.#itemId();
    if (!itemId || !summary || summary.previewId === this.#asked || (summary.state !== 'Ready' && summary.state !== 'PartiallyReady')) return;
    const reviewed = this.#asked = summary.previewId;
    const refs = await daemonApi.getWishlistItemExcludedPreviewRows(itemId, reviewed, summary.revision, this.#newOnly());
    if (this.#preview().summary?.previewId !== reviewed) return;
    this.#excluded = refs;
    // A review that began with nothing chosen has no exclusions to show.
    if (this.#all) this.#unchosen = new Set(refs);
    this.#shown = reviewed;
  }
}
