import { daemonApi } from '../../api/client';
import type { Schema } from '../../api/types';
import type { PreviewState } from './preview-controller';
import { projectPreviewSelection, toggleSubtree, type SubtreeRule } from './preview-selection';

/** What a review chose, as both starting its jobs and saving it as a wishlist item take it. */
export type ReviewChoice = { selection: Schema<'RefSelectionExpressionDto'>; subtreeOverrides: SubtreeRule[] };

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
  #rules = $state<SubtreeRule[]>([]);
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
  readonly #projection = $derived.by(() => projectPreviewSelection(Number(this.#preview().summary?.selectableNodeCount ?? 0), this.counts, this.#all, this.#rules));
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
  get untouched(): boolean { return this.#all && this.#rules.length === 0; }
  selectedUnder(ref: string): number { return this.#projection.subtreeCount(ref); }

  get choice(): ReviewChoice {
    return { selection: { mode: this.#all ? 'AllExcept' : 'Only', refs: [] }, subtreeOverrides: this.#rules };
  }

  /** A new review, or none: rows of the last one mean nothing to it. */
  begin(all = true): void {
    this.#all = all;
    this.#rules = [];
    this.#excluded = [];
  }

  toggle(ref: string, selected: boolean): void {
    if (!this.awaitingExcluded) this.#rules = toggleSubtree(ref, selected, this.#all, this.#rules);
  }

  toggleAll(): void {
    if (this.awaitingExcluded) return;
    this.#all = !this.all;
    this.#rules = [];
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
    if (this.#all) this.#rules = refs.map(ref => ({ ref, selected: false }));
    this.#shown = reviewed;
  }
}
