<script lang="ts">
  import ManualLink from './ManualLink.svelte';
  import SettingLink from './SettingLink.svelte';
  import { tick, untrack } from 'svelte';
  import { daemonApi } from '../api/client';
  import type { Schema } from '../api/types';
  import { appPath } from '../app/paths';
  import type { SearchDraft } from '../domains/search/model';
  import { editableSearchDraft, groupCopiesLabel, isGroupSearchMode, searchDelimiter, searchFamilyOptions as modes, searchModeFor, searchModeOptions, parseSearchResultMode, searchModeFamily as family } from '../domains/search/model';
  import ModeIconToggle from './ModeIconToggle.svelte';
  import Icon from './Icon.svelte';
  import Modal from './Modal.svelte';
  import SearchConfiguration from '../domains/search/SearchConfiguration.svelte';

  export interface UserBrowseDraft {
    query: string;
    mode: 'user' | 'shares';
  }

  interface Props {
    variant?: 'content' | 'user';
    value: SearchDraft;
    userValue: UserBrowseDraft;
    busy?: boolean;
    onchange: (value: SearchDraft) => void;
    onsubmit: (value: SearchDraft) => void;
    ondownloadrequest: (value: SearchDraft) => void;
    onuserchange: (value: UserBrowseDraft) => void;
    onusersubmit: (value: UserBrowseDraft) => void;
  }

  let { variant = 'content', value, userValue, busy = false, onchange, onsubmit, ondownloadrequest, onuserchange, onusersubmit }: Props = $props();
  let suppressAutoSplit = $state(false);
  let settingsOpen = $state(false);
  let modeMenuOpen = $state(false);
  let modeHelpOpen = $state(false);
  let settingsMounted = $state(false);
  let configurationError = $state<string | null>(null);
  let configurationPending = $state(false);
  let queuedDownload = false;
  let queuedSubmitKey = $state<string | null>(null);
  let searchRoot: HTMLDivElement;
  let searchEngaged = $state(false);
  // Search modes are particular to Sockseek, even for Soulseek users: explain them
  // once, the first time the field is used, until they are found or dismissed.
  const modesHintKey = 'sockseek-search-modes-hint-seen';
  let modesHintSeen = $state(localStorage.getItem(modesHintKey) !== null);
  function dismissModesHint(): void {
    if (modesHintSeen) return;
    modesHintSeen = true;
    localStorage.setItem(modesHintKey, '1');
  }
  $effect(() => { if (modeMenuOpen || modeHelpOpen) dismissModesHint(); });
  // Album and track suggestions, when the operator turned web-search-completions on.
  const completionsEnabled = document.documentElement.dataset.searchCompletions !== undefined;
  let completions = $state<Schema<'SearchCompletionDto'>[]>([]);
  let completionIndex = $state(-1);
  let completionsClosed = $state(false);
  let completionsLoading = $state(false);
  // Where Deezer's next page starts; the list ends with "Show more" while there is one.
  let completionsNext = $state<number | null>(null);
  let completionsLoadingMore = $state(false);
  let moreRequest: AbortController | null = null;
  let completionList = $state<HTMLUListElement>();
  // The highlighted row stays in view as the keyboard moves past the list's edge.
  $effect(() => {
    const index = completionIndex;
    if (index >= 0) completionList?.querySelectorAll('[role="option"]')[index]?.scrollIntoView({ block: 'nearest' });
  });
  // The "Show more" row follows the suggestions in keyboard order.
  let completionRows = $derived(completions.length + (completionsNext != null && !completionsLoadingMore ? 1 : 0));
  // The text a chosen suggestion inserted: suggesting it again would only repeat it.
  let chosenText = '';
  let completionKind = $derived(value.resultMode === 'album' || value.resultMode === 'track' ? value.resultMode : null);
  let completionText = $derived(value.mode === 'split'
    ? [value.artist.trim(), value.title.trim()].filter(Boolean).join(' ') : value.query.trim());
  $effect(() => {
    const kind = completionKind, text = completionText, engaged = searchEngaged;
    completionIndex = -1;
    completionsClosed = false;
    moreRequest?.abort();
    completionsLoadingMore = false;
    if (!completionsEnabled || !kind || !engaged || text.length < 2 || text === chosenText) {
      completions = [];
      completionsNext = null;
      completionsLoading = false;
      return;
    }
    // The last list stays, dimmed, until the next arrives, so it does not flicker while typing.
    const request = new AbortController();
    completionsLoading = true;
    const timer = setTimeout(() => {
      daemonApi.getSearchCompletions(kind, text, request.signal)
        .then(page => {
          if (request.signal.aborted) return;
          completions = page.items;
          completionsNext = page.nextOffset ?? null;
        })
        .catch(() => { if (!request.signal.aborted) { completions = []; completionsNext = null; } })
        .finally(() => { if (!request.signal.aborted) completionsLoading = false; });
    }, 200);
    return () => { clearTimeout(timer); request.abort(); };
  });
  let showCompletions = $derived((completions.length > 0 || completionsLoading) && !completionsClosed && searchEngaged && !settingsOpen);

  /** Appends Deezer's next page, without the releases already listed. */
  function loadMoreCompletions(): void {
    const kind = completionKind, offset = completionsNext;
    if (!kind || offset == null || completionsLoadingMore) return;
    const request = new AbortController();
    moreRequest = request;
    completionsLoadingMore = true;
    const first = completions.length;
    daemonApi.getSearchCompletions(kind, completionText, request.signal, offset)
      .then(page => {
        if (request.signal.aborted) return;
        const listed = new Set(completions.map(item => `${item.artist}\n${item.title}`.toLowerCase()));
        completions = [...completions, ...page.items.filter(item => !listed.has(`${item.artist}\n${item.title}`.toLowerCase()))];
        completionsNext = page.nextOffset ?? null;
        // The keyboard continues at the first new suggestion.
        if (completionIndex >= first) completionIndex = Math.min(first, completions.length - 1);
        // New suggestions arrive below the fold: bring the first of them to the top.
        void tick().then(() => {
          const added = completionList?.querySelectorAll<HTMLElement>('[role="option"]')[first];
          if (added && completionList) completionList.scrollTo({ top: added.offsetTop - 5, behavior: 'smooth' });
        });
      })
      .catch(() => { if (!request.signal.aborted) completionsNext = null; })
      .finally(() => { if (!request.signal.aborted) completionsLoadingMore = false; });
  }

  // What the last chosen suggestion added to the search settings. Emptying the field
  // removes those values, unless they were changed since.
  let inserted: { expectedLength?: number; lengthTolerance?: number; trackCount?: number } | null = null;
  $effect(() => {
    // Read the text first: an effect only reruns for what it read.
    const empty = !value.query.trim() && !value.artist.trim() && !value.title.trim();
    if (!empty || !inserted) return;
    const added = inserted;
    inserted = null;
    untrack(() => {
      const next: SearchDraft = { ...value };
      if (added.expectedLength != null && next.expectedLength === added.expectedLength) next.expectedLength = undefined;
      const settings = { ...next.searchSettings };
      if (added.lengthTolerance != null && settings.necessaryCond?.lengthTolerance === added.lengthTolerance) {
        const { lengthTolerance: _, ...rest } = settings.necessaryCond;
        settings.necessaryCond = Object.keys(rest).length ? rest : undefined;
      }
      const folder = settings.necessaryFolderCond;
      if (added.trackCount != null && folder?.minTrackCount === added.trackCount && folder.maxTrackCount === added.trackCount) {
        const { minTrackCount: _, maxTrackCount: __, ...rest } = folder;
        settings.necessaryFolderCond = Object.keys(rest).length ? rest : undefined;
      }
      const kept = Object.fromEntries(Object.entries(settings).filter(([, entry]) => entry !== undefined));
      next.searchSettings = Object.keys(kept).length ? kept : undefined;
      onchange(next);
    });
  });

  /** A suggestion fills in artist and title, with its track count or length; Enter then searches. */
  function chooseCompletion(item: Schema<'SearchCompletionDto'>): void {
    completions = [];
    chosenText = `${item.artist.trim()} ${item.title.trim()}`;
    const next: SearchDraft = { ...editableSearchDraft(value), mode: 'split', query: '', artist: item.artist, title: item.title };
    inserted = {};
    if (value.resultMode === 'track') {
      next.expectedLength = item.lengthSeconds ?? undefined;
      // Rips and releases differ by a second or two from the catalogue's length.
      if (item.lengthSeconds) {
        const settings = next.searchSettings ?? {};
        next.searchSettings = { ...settings, necessaryCond: { ...settings.necessaryCond, lengthTolerance: 3 } };
        inserted = { expectedLength: item.lengthSeconds, lengthTolerance: 3 };
      }
    }
    else if (item.trackCount) {
      const settings = next.searchSettings ?? {};
      next.searchSettings = { ...settings, necessaryFolderCond: {
        ...settings.necessaryFolderCond, minTrackCount: item.trackCount, maxTrackCount: item.trackCount,
      } };
      inserted = { trackCount: item.trackCount };
    }
    onchange(next);
    void tick().then(() => searchRoot?.querySelector<HTMLInputElement>('#global-search-title')?.focus());
  }

  let modesHint = $derived({
    generic: 'File Search finds any shared file, as in other Soulseek clients.',
    track: 'Track Search looks for single songs and ranks them for music.',
    album: 'Album Search looks for whole album folders.',
    'song-groups': 'Track Search with grouping: copies of a song from different peers are combined.',
    'album-groups': 'Album Search with grouping: copies of an album from different peers are combined.',
  }[value.resultMode]);
  let conditionsResolved = $state(false);
  let configurationCustomized = $state(false);
  // The settings panel judges this against resolved defaults once opened; until
  // then any setting the draft carries, such as a chosen suggestion's, counts.
  let settingsCustomized = $derived(settingsMounted ? configurationCustomized
    : Boolean(value.expectedLength || value.profileNames?.length
      || (value.searchSettings && Object.keys(value.searchSettings).length)));
  $effect(() => { variant; modeMenuOpen = false; modeHelpOpen = false; });
  // Grouping survives a detour through File Search, which has nothing to group.
  let group = $state(false);
  $effect(() => { if (value.resultMode !== 'generic') group = isGroupSearchMode(value.resultMode); });
  let currentFamily = $derived(family(value.resultMode));
  let canGroup = $derived(currentFamily !== 'generic');
  let groupToggle = $derived({ label: groupCopiesLabel, checked: canGroup && group, disabled: !canGroup, onchange: setGroup });

  function submissionKey(): string {
    return JSON.stringify([value.resultMode, value.mode, value.query, value.artist, value.title]);
  }

  $effect(() => {
    const queued = queuedSubmitKey;
    if (!queued) return;
    if (queued !== submissionKey() || (configurationError && !configurationPending)) {
      queuedSubmitKey = null;
      return;
    }
    if (configurationPending || !conditionsResolved || configurationError) return;
    // SearchConfiguration publishes its sparse settings patch in the same
    // update cycle as readiness. Submit the settled draft, not stale defaults.
    void tick().then(() => {
      if (queuedSubmitKey !== queued || queued !== submissionKey()
        || configurationPending || configurationError || busy) return;
      queuedSubmitKey = null;
      submitDraft(queuedDownload);
    });
  });

  function dismissSearch(): void {
    queuedSubmitKey = null;
    if (configurationPending) configurationError = null;
    configurationPending = false;
    searchEngaged = false;
    settingsOpen = false;
    modeMenuOpen = false;
    if (document.activeElement instanceof HTMLElement && searchRoot?.contains(document.activeElement)) document.activeElement.blur();
  }

  function outsidePointerDown(event: PointerEvent): void {
    if ((searchEngaged || settingsOpen) && event.target instanceof Node && !searchRoot?.contains(event.target)) dismissSearch();
  }

  const userModes = [
    { value: 'user', label: 'Profile' },
    { value: 'shares', label: 'Files' },
  ];

  function setSimple(query: string): void {
    onchange({ ...editableSearchDraft(value), mode: 'simple', query, artist: '', title: '' });
  }

  function setSplit(artist: string, title: string): void {
    onchange({ ...editableSearchDraft(value), mode: 'split', query: '', artist, title });
  }

  function setMode(next: string): void {
    const resultMode = parseSearchResultMode(next);
    if (!resultMode || resultMode === value.resultMode) return;
    dismissModesHint();
    // The prototype starts a fresh condition set across the generic/music
    // boundary. The daemon then resolves defaults for the new concrete intent.
    const crossingGeneric = resultMode === 'generic' || value.resultMode === 'generic';
    const base = family(resultMode) === family(value.resultMode) ? value : editableSearchDraft(value);
    if (crossingGeneric) {
      base.searchSettings = undefined;
      base.expectedLength = undefined;
    }
    if (resultMode === 'generic' && value.mode === 'split') {
      onchange({ ...base, mode: 'simple', resultMode, query: [value.artist.trim(), value.title.trim()].filter(Boolean).join(' '), artist: '', title: '' });
    } else {
      onchange({ ...base, resultMode });
    }
  }

  function setFamily(next: string): void {
    const option = modes.find(mode => mode.value === next);
    if (option) setMode(searchModeFor(option.value, group));
  }

  function setGroup(next: boolean): void {
    setMode(searchModeFor(currentFamily, next));
  }

  function placeholder(): string {
    return {
      generic: 'Search files…',
      track: 'Track title…',
      album: 'Album title…',
      'song-groups': 'Artist…',
      'album-groups': 'Artist…',
    }[value.resultMode];
  }

  function handleInput(event: Event): void {
    const query = (event.currentTarget as HTMLInputElement).value;
    if (value.resultMode === 'generic' || (event instanceof InputEvent && event.isComposing)) return setSimple(query);
    const delimiter = searchDelimiter(query);
    if (!delimiter || suppressAutoSplit) {
      if (!delimiter) suppressAutoSplit = false;
      return setSimple(query);
    }
    splitQuery(query, delimiter);
  }

  function splitQuery(query: string, delimiter = searchDelimiter(query)): void {
    const loneTitle = !delimiter && !isGroupSearchMode(value.resultMode);
    const typed = searchRoot?.querySelector<HTMLInputElement>('#global-search-simple');
    const from = delimiter && typed ? {
      divider: (textX(typed, query.slice(0, delimiter.index)) + textX(typed, query.slice(0, delimiter.index + delimiter.length))) / 2,
      title: textX(typed, query.slice(0, delimiter.index + delimiter.length)),
    } : null;
    if (delimiter) setSplit(query.slice(0, delimiter.index), query.slice(delimiter.index + delimiter.length));
    else if (loneTitle) setSplit('', query);
    else setSplit(query, '');

    const field = loneTitle && query.trim() ? 'artist' : 'title';
    // The inputs only need the DOM update, not a later paint. A queued frame
    // could steal focus after the user has already chosen the artist field.
    void tick().then(() => {
      const input = searchRoot?.querySelector<HTMLInputElement>(`#global-search-${field}`);
      input?.focus();
      if (from) slideSplit(from);
    });
  }

  let measure: CanvasRenderingContext2D | null = null;

  /** Where `text` ends inside the input, in viewport pixels. */
  function textX(input: HTMLInputElement, text: string): number {
    const style = getComputedStyle(input);
    measure ??= document.createElement('canvas').getContext('2d');
    if (measure) measure.font = style.font;
    return input.getBoundingClientRect().left + parseFloat(style.paddingLeft) - input.scrollLeft
      + (measure?.measureText(text).width ?? 0);
  }

  /** The divider grows out of the typed delimiter and the title glides from
   * where it was typed, so splitting reads as one motion rather than a jump. */
  function slideSplit(from: { divider: number; title: number }): void {
    if (matchMedia('(prefers-reduced-motion: reduce)').matches) return;
    const divider = searchRoot?.querySelector<HTMLElement>('.search-divider');
    const title = searchRoot?.querySelector<HTMLInputElement>('#global-search-title');
    const field = title?.closest<HTMLElement>('.search-field');
    if (!divider || !title || !field) return;
    const rect = divider.getBoundingClientRect();
    const timing = { duration: 160, easing: 'cubic-bezier(.2, .7, .3, 1)' };
    divider.animate([{ transform: `translateX(${from.divider - rect.left - rect.width / 2}px)` }, { transform: 'none' }], timing);
    field.animate([{ transform: `translateX(${from.title - textX(title, '')}px)` }, { transform: 'none' }], timing);
  }

  function focusSearch(): void {
    void tick().then(() => {
      const bar = searchRoot?.querySelector('.search-bar');
      if (!(document.activeElement instanceof HTMLInputElement && bar?.contains(document.activeElement)))
        bar?.querySelector<HTMLInputElement>('input')?.focus();
    });
  }

  function clear(): void {
    suppressAutoSplit = false;
    setSimple('');
    void tick().then(() => searchRoot?.querySelector<HTMLInputElement>('#global-search-simple')?.focus());
  }

  let canMerge = $derived(!(isGroupSearchMode(value.resultMode)
    && !value.artist.trim() && value.title.trim()));

  function merge(): void {
    if (!canMerge) return;
    const combined = value.artist && value.title ? `${value.artist} - ${value.title}` : value.artist || value.title;
    suppressAutoSplit = true;
    setSimple(combined);
    void tick().then(() => {
      const input = searchRoot?.querySelector<HTMLInputElement>('#global-search-simple');
      input?.focus();
      input?.setSelectionRange(combined.length, combined.length);
    });
  }

  function submitDraft(download: boolean): void {
    dismissModesHint();
    if (download) ondownloadrequest(value);
    else onsubmit(value);
    dismissSearch();
  }

  function keydown(event: KeyboardEvent): void {
    if (event.isComposing) return;
    if (showCompletions && completions.length > 0 && !event.altKey && !event.ctrlKey && !event.metaKey && !event.shiftKey) {
      // While suggestions show, the arrows move through them instead of changing mode.
      if (event.key === 'ArrowDown' || event.key === 'ArrowUp') {
        event.preventDefault();
        const next = completionIndex + (event.key === 'ArrowDown' ? 1 : -1);
        // Down stops at the last row; up past the first returns to the field.
        completionIndex = Math.max(-1, Math.min(completionRows - 1, next));
        return;
      }
      if (event.key === 'Enter' && completionIndex >= 0) {
        event.preventDefault();
        if (completionIndex < completions.length) chooseCompletion(completions[completionIndex]!);
        else loadMoreCompletions();
        return;
      }
      if (event.key === 'Escape') {
        event.preventDefault();
        event.stopPropagation();
        completionsClosed = true;
        return;
      }
    }
    if ((event.key === 'ArrowUp' || event.key === 'ArrowDown') && !event.altKey && !event.ctrlKey && !event.metaKey && !event.shiftKey) {
      event.preventDefault();
      // The keys also step through the grouped variants, so every mode is reachable without the menu.
      const index = searchModeOptions.findIndex((mode) => mode.value === value.resultMode);
      const next = searchModeOptions.at((index + (event.key === 'ArrowDown' ? 1 : -1)) % searchModeOptions.length)!.value;
      const wasSplit = value.mode === 'split';
      setMode(next);
      if (wasSplit && next === 'generic') {
        focusSearch();
      }
      return;
    }
    if (event.key === 'Enter') {
      event.preventDefault();
      if (busy) return;
      const download = event.ctrlKey;
      if (configurationPending) {
        queuedDownload = download;
        queuedSubmitKey = submissionKey();
        return;
      }
      if (queuedSubmitKey) return;
      if (!configurationError) submitDraft(download);
    }
  }

  function splitKeydown(event: KeyboardEvent, field: 'artist' | 'title'): void {
    if (event.isComposing) return;
    if (event.key === 'Backspace' && !value[field]) {
      event.preventDefault();
      merge();
      return;
    }
    keydown(event);
  }

  function userKeydown(event: KeyboardEvent): void {
    if (event.isComposing) return;
    if ((event.key === 'ArrowUp' || event.key === 'ArrowDown') && !event.altKey && !event.ctrlKey && !event.metaKey && !event.shiftKey) {
      event.preventDefault();
      onuserchange({ ...userValue, mode: userValue.mode === 'user' ? 'shares' : 'user' });
      return;
    }
    if (event.key !== 'Enter') return;
    event.preventDefault();
    onusersubmit(userValue);
    dismissSearch();
  }

  function windowKeydown(event: KeyboardEvent): void {
    if (event.isComposing) return;
    const target = event.target as HTMLElement | null;
    if (event.key === 'Escape' && (modeMenuOpen || searchRoot?.contains(target))) {
      event.preventDefault();
      dismissSearch();
      return;
    }
    if (event.key === '/' && !target?.matches('input, textarea, select, [contenteditable="true"]')) {
      event.preventDefault();
      focusSearch();
    }
  }
</script>

<svelte:window onkeydown={windowKeydown} onpointerdown={outsidePointerDown} />

<div class:mode-menu-open={modeMenuOpen} class="global-search" bind:this={searchRoot} onfocusin={() => searchEngaged = true} aria-label={variant === 'user' ? 'Browse Soulseek user' : 'Global Sockseek search'}>
  <div class="search-controls-row">
    {#if variant === 'user'}
      <div class="search-entry">
        <ModeIconToggle value={userValue.mode} options={userModes} ariaLabel="User browse mode" onchange={(mode) => { if (mode === 'user' || mode === 'shares') onuserchange({ ...userValue, mode }); }} bind:open={modeMenuOpen} onfocussearch={focusSearch} />
        <div class="field-group search-bar simple has-mode-picker user-browser-global-search">
          <input id="global-user-search" value={userValue.query} placeholder={userValue.mode === 'shares' ? 'Browse user files…' : 'Search users…'} autocomplete="off" spellcheck="false" aria-label={userValue.mode === 'shares' ? 'Browse user files' : 'Search users'} oninput={(event) => onuserchange({ ...userValue, query: (event.currentTarget as HTMLInputElement).value })} onkeydown={userKeydown} />
          {#if userValue.query}
            <button type="button" class="search-clear-button" aria-label="Clear search" title="Clear search" onclick={() => { onuserchange({ ...userValue, query: '' }); focusSearch(); }}><Icon name="x" /></button>
          {:else}
            <span class="search-shortcut" aria-hidden="true">/</span>
          {/if}
        </div>
      </div>
    {:else}
    <div class="search-entry">
      <ModeIconToggle value={currentFamily} options={modes} current={searchModeOptions.find(mode => mode.value === value.resultMode)} toggle={groupToggle} ariaLabel="Search result mode" onchange={setFamily} onhelp={() => { settingsOpen = false; modeHelpOpen = true; }} bind:open={modeMenuOpen} onfocussearch={focusSearch} />
      <div class="field-group search-bar has-mode-picker" class:simple={value.mode === 'simple'} class:split={value.mode === 'split'}>
        {#if value.mode === 'simple'}
          <input id="global-search-simple" value={value.query} disabled={busy} placeholder={placeholder()} autocomplete="off" spellcheck="false" aria-label={placeholder().replace('…', '')} oninput={handleInput} onkeydown={keydown} />
          {#if value.query}
            <button type="button" class="search-clear-button" aria-label="Clear search" title="Clear search" onclick={clear}><Icon name="x" /></button>
          {:else}
            <span class="search-shortcut" aria-hidden="true">/</span>
          {/if}
          {#if value.resultMode !== 'generic'}<button type="button" class="search-mode-button" aria-label="split" title="Split search fields" onclick={() => splitQuery(value.query)}><Icon name="search-split" /></button>{/if}
        {:else}
          <label class="search-field"><span>artist</span><input id="global-search-artist" value={value.artist} placeholder="artist…" autocomplete="off" spellcheck="false" oninput={(event) => setSplit((event.currentTarget as HTMLInputElement).value, value.title)} onkeydown={(event) => splitKeydown(event, 'artist')} /></label>
          <span class="search-divider" aria-hidden="true"></span>
          <label class="search-field"><span>{family(value.resultMode) === 'album' ? 'album' : 'track'}</span><input id="global-search-title" value={value.title} placeholder={family(value.resultMode) === 'album' ? 'album…' : 'track…'} autocomplete="off" spellcheck="false" oninput={(event) => setSplit(value.artist, (event.currentTarget as HTMLInputElement).value)} onkeydown={(event) => splitKeydown(event, 'title')} /></label>
          <!-- Always laid out, so the fields keep their width when it appears. -->
          <button type="button" class="search-clear-button" aria-label="Clear search" title="Clear search" disabled={!value.artist && !value.title} onclick={clear}><Icon name="x" /></button>
          <button type="button" class="search-mode-button" aria-label="merge"
            disabled={!canMerge}
            title={canMerge ? 'Merge search fields' : 'Enter an artist to merge these fields'} onclick={merge}><Icon name="search-merge" /></button>
        {/if}
      </div>

    </div>
    <button type="button" data-testid="search-config-toggle" class="button search-settings-button" aria-label="New search settings" aria-expanded={settingsOpen} onclick={() => { settingsMounted = true; settingsOpen = !settingsOpen; }}><Icon name="sliders" />{#if settingsCustomized}<i class="settings-disclosure-customized" aria-hidden="true"></i>{/if}</button>
    {/if}
  </div>
  {#if variant === 'content' && showCompletions}
    <ul bind:this={completionList} class="popover-panel search-completions" class:refreshing={completionsLoading && completions.length > 0} role="listbox"
      aria-label="Suggestions" aria-busy={completionsLoading} data-testid="search-completions">
      {#if !completions.length}
        {#each { length: 4 }, index (index)}
          <li class="search-completion search-completion-placeholder" aria-hidden="true">
            <span class="search-completion-cover"></span><span><i></i><i></i></span>
          </li>
        {/each}
      {/if}
      {#each completions as item, index (index)}
        <li role="option" aria-selected={index === completionIndex}>
          <button type="button" tabindex="-1" class="menu-item search-completion" class:active={index === completionIndex}
            onpointerdown={(event) => event.preventDefault()} onclick={() => chooseCompletion(item)}>
            {#if item.coverUrl}<img src={appPath(item.coverUrl)} alt="" loading="lazy" />{:else}<span class="search-completion-cover"></span>{/if}
            <span><strong>{item.title}</strong><small>{item.artist}</small></span>
          </button>
        </li>
      {/each}
      {#if completionsLoadingMore}
        {#each { length: 2 }, index (index)}
          <li class="search-completion search-completion-placeholder" aria-hidden="true">
            <span class="search-completion-cover"></span><span><i></i><i></i></span>
          </li>
        {/each}
      {:else if completionsNext != null && completions.length}
        <li class="search-completions-footer" role="option" aria-selected={completionIndex === completions.length}>
          <button type="button" tabindex="-1" class="menu-item search-completion-more" class:active={completionIndex === completions.length}
            data-action="more-search-completions" onpointerdown={(event) => event.preventDefault()} onclick={loadMoreCompletions}>
            Show more
            <svg viewBox="0 0 16 16" aria-hidden="true"><path d="m4 6 4 4 4-4" /></svg>
          </button>
        </li>
      {/if}
    </ul>
  {/if}
  {#if variant === 'content' && searchEngaged && !modesHintSeen && !settingsOpen && !showCompletions}
    <div class="popover-panel search-modes-hint" role="note" data-testid="search-modes-hint">
      <p>{modesHint} Switch modes with the button above.</p>
      <button type="button" class="button quiet icon-button" aria-label="Dismiss search modes hint" onclick={dismissModesHint}><Icon name="x" /></button>
    </div>
  {/if}
  {#if variant === 'content' && settingsMounted}
    <section data-shortcuts-blocked={settingsOpen} class="popover-panel form search-config-popover" aria-label="New search settings" style:display={settingsOpen ? undefined : 'none'}>
      <SearchConfiguration draft={value} active={settingsOpen} bind:resolved={conditionsResolved} bind:customized={configurationCustomized} {onchange} onvalidation={(message, pending) => { configurationError = message; configurationPending = pending; }} onclose={() => settingsOpen = false} />
    </section>
  {/if}
  {#if variant === 'content' && settingsOpen}
    <button class="search-focus-backdrop" type="button" tabindex="-1" aria-label="Close focused search" onclick={dismissSearch}></button>
  {/if}
  {#if variant === 'content' && !settingsOpen && configurationError}<p role="alert">{configurationError} Open the new search settings to resolve it.</p>{/if}
</div>


{#if modeHelpOpen}
  <Modal title="Search modes" closeLabel="Close search modes" onclose={() => { modeHelpOpen = false; focusSearch(); }}>
    <ul class="search-mode-help-list">
      {#each modes as mode}
        <li>
          <span class="search-mode-help-copy"><strong>{mode.label}</strong><span>{mode.description}</span></span>
        </li>
      {/each}
    </ul>
    <section class="search-mode-help-notes" aria-labelledby="search-mode-option-title">
      <h3 id="search-mode-option-title">Option for Track Search and Album Search</h3>
      <ul class="search-mode-help-list">
        <li>
          <span class="search-mode-help-copy"><strong>{groupCopiesLabel}</strong><span>Combines matching copies from different peers into one result per song or album. Choose a copy within each result. Supports artist-only searches to show all distinct songs or albums by an artist from Soulseek.</span></span>
        </li>
      </ul>
    </section>
    <section class="search-mode-help-notes" aria-labelledby="search-mode-notes-title">
      <h3 id="search-mode-notes-title">Notes</h3>
      <p>Write <code>Artist - Title</code> for better ranking and grouping. Without the hyphen, the query counts as a title (or as an artist when grouping copies).</p>
      <p class="search-mode-help-links">
        <SettingLink setting="web-default-search-mode" onfollow={() => modeHelpOpen = false}>Edit default mode</SettingLink>
        <ManualLink topic="downloadModes">Search modes documentation</ManualLink>
      </p>
    </section>
  </Modal>
{/if}
