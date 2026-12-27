<script lang="ts">
  import { onMount, tick } from 'svelte';
  import ModeIconToggle from '../../components/ModeIconToggle.svelte';
  import SearchField from '../../components/SearchField.svelte';
  import SearchSettingsButton from '../search/SearchSettingsButton.svelte';
  import type { Schema } from '../../api/types';
  import { draftInMode, emptySearchDraft, type SearchDraft } from '../search/model';
  import { newJobStartFromSearch, wishlistItemFromSearch, type NewJobStart } from '../jobs/submission';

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
  let settings = $state<SearchSettingsButton>();
  let settingsOpen = $state(false);
  let settingsError = $state<string | null>(null);
  const focus = () => root?.querySelector<HTMLInputElement>('.search-bar input')?.focus();
  onMount(focus);
  const text = (draft: SearchDraft) => (draft.mode === 'split' ? draft.artist + draft.title : draft.query).trim();

  /** A track suggestion can put in its album, which is another kind. */
  function change(next: SearchDraft): void {
    typed = next;
    if (next.resultMode !== mode) onmode(next.resultMode as Mode);
  }

  function choose(next: string): void {
    if (next === 'more') onmore(text(value) ? newJobStartFromSearch(value) : null);
    else onmode(next as Mode);
  }

  // The next item starts with the same settings: only the text and what came with a suggestion go.
  const cleared = (): SearchDraft => ({ ...emptySearchDraft, resultMode: mode, profileNames: value.profileNames, searchSettings: value.searchSettings });

  function add(): void {
    if (disabled || !text(value)) return;
    settings?.submit(() => {
      onadd(wishlistItemFromSearch(value));
      typed = cleared();
      // The split fields give way to the single one, which takes the next item.
      void tick().then(focus);
    });
  }

  function keydown(event: KeyboardEvent): void {
    if (event.key === 'Enter') {
      event.preventDefault();
      add();
    } else if (event.key === 'Escape') {
      // Escape first discards what was typed, then puts the bar away.
      event.preventDefault();
      if (!text(value)) return onclose();
      typed = cleared();
      void tick().then(focus);
    }
  }
</script>

<div class="wishlist-add-bar" data-testid="wishlist-add-bar" bind:this={root} onfocusin={() => (engaged = true)}
  onfocusout={(event) => {
    if (event.relatedTarget instanceof Node && event.currentTarget.contains(event.relatedTarget)) return;
    engaged = false;
    // Splitting and merging replace the focused input: only focus that stays away closes the bar.
    setTimeout(() => { if (!settingsOpen && !root?.contains(document.activeElement) && !text(value)) onclose(); });
  }}>
  <div class="search-controls-row">
    <div class="search-entry">
      <ModeIconToggle value={mode} options={modes} ariaLabel="What to add" onchange={choose} bind:open={menuOpen}
        onfocussearch={focus} />
      <SearchField id="wishlist-add" {value} placeholder={mode === 'album' ? 'Add an album…' : 'Add a track…'} {searchCompletions}
        {engaged} suppressed={menuOpen} busy={disabled} picker compact commitOnChoose oncancel={onclose} onchange={change} ondownload={add} onkeydown={keydown} />
    </div>
    <SearchSettingsButton bind:this={settings} draft={value} busy={disabled} anchored bind:open={settingsOpen} bind:error={settingsError}
      onchange={(next) => (typed = next)} />
  </div>
  {#if !settingsOpen && settingsError}<p role="alert">{settingsError} Open the search settings to resolve it.</p>{/if}
</div>
