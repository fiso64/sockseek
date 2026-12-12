<script lang="ts">
  import { onMount, tick } from 'svelte';
  import ModeIconToggle from '../../components/ModeIconToggle.svelte';
  import SearchField from '../../components/SearchField.svelte';
  import type { Schema } from '../../api/types';
  import { draftInMode, emptySearchDraft, type SearchDraft } from '../search/model';
  import { buildJobPreviewRequest, newJobStartFromSearch, type NewJobStart } from '../jobs/submission';

  /** Adds tracks and albums to a wishlist one line at a time; anything else goes through the dialog.
   *  Opened by the add button, it stays open for the next item until it is left empty. */
  type Mode = 'track' | 'album';

  let { mode, searchCompletions, disabled, more = true, onmode, onadd, onmore, onclose }: {
    /** Offer the full dialog beside the two kinds. */
    more?: boolean;
    mode: Mode;
    searchCompletions: Schema<'SearchCompletionsStateDto'> | null;
    disabled: boolean;
    onmode: (mode: Mode) => void;
    /** The owner shows the item at once and reports a failure itself. */
    onadd: (item: Schema<'WishlistItemRequestDto'>) => void;
    /** Opens the dialog, with what was typed so far. */
    onmore: (start: NewJobStart | null) => void;
    /** Left without anything typed, or dismissed: the add button returns. */
    onclose: () => void;
  } = $props();

  const modes = $derived([{ value: 'track', label: 'Track' }, { value: 'album', label: 'Album' }, ...(more ? [{ value: 'more', label: 'More…' }] : [])]);
  let root = $state<HTMLDivElement>();
  let typed = $state<SearchDraft>(emptySearchDraft);
  // The text follows the mode, which the owner keeps.
  let value = $derived(typed.resultMode === mode ? typed : draftInMode(typed, mode));
  let engaged = $state(false);
  let menuOpen = $state(false);
  const focus = () => root?.querySelector<HTMLInputElement>('.search-bar input')?.focus();
  onMount(focus);
  const text = (draft: SearchDraft) => (draft.mode === 'split' ? draft.artist + draft.title : draft.query).trim();

  function choose(next: string): void {
    if (next === 'more') onmore(text(value) ? newJobStartFromSearch(value) : null);
    else onmode(next as Mode);
  }

  function add(): void {
    if (disabled || !text(value)) return;
    const start = newJobStartFromSearch(value);
    onadd({ job: { ...buildJobPreviewRequest(start.draft).job, downloadSettings: start.settings ?? null }, profileNames: [] });
    typed = { ...emptySearchDraft, resultMode: mode };
    // The split fields give way to the single one, which takes the next item.
    void tick().then(focus);
  }

  function keydown(event: KeyboardEvent): void {
    if (event.key === 'Enter') {
      event.preventDefault();
      add();
    } else if (event.key === 'Escape') {
      // Escape first discards what was typed, then puts the bar away.
      event.preventDefault();
      if (!text(value)) return onclose();
      typed = { ...emptySearchDraft, resultMode: mode };
      void tick().then(focus);
    }
  }
</script>

<div class="wishlist-add-bar" data-testid="wishlist-add-bar" bind:this={root} onfocusin={() => (engaged = true)}
  onfocusout={(event) => {
    if (event.relatedTarget instanceof Node && event.currentTarget.contains(event.relatedTarget)) return;
    engaged = false;
    // Splitting and merging replace the focused input: only focus that stays away closes the bar.
    setTimeout(() => { if (!root?.contains(document.activeElement) && !text(value)) onclose(); });
  }}>
  <div class="search-controls-row">
    <div class="search-entry">
      <ModeIconToggle value={mode} options={modes} ariaLabel="What to add" onchange={choose} bind:open={menuOpen}
        onfocussearch={focus} />
      <SearchField id="wishlist-add" {value} placeholder={mode === 'album' ? 'Add an album…' : 'Add a track…'} {searchCompletions}
        {engaged} suppressed={menuOpen} busy={disabled} picker compact commitOnChoose oncancel={onclose} onchange={(next) => (typed = next)} ondownload={add} onkeydown={keydown} />
    </div>
  </div>
</div>
