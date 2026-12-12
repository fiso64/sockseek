<script lang="ts">
  import ManualLink from './ManualLink.svelte';
  import SettingLink from './SettingLink.svelte';
  import { tick, untrack } from 'svelte';
  import SearchField from './SearchField.svelte';
  import { daemonApi } from '../api/client';
  import { DaemonApiError } from '../api/http';
  import { formatBytes } from '../app/format';
  import type { Schema } from '../api/types';
  import type { SearchDraft } from '../domains/search/model';
  import { draftInMode, groupCopiesLabel, isGroupSearchMode, searchFamilyOptions as modes, searchModeFor, searchModeOptions, parseSearchResultMode, searchModeFamily as family } from '../domains/search/model';
  import ModeIconToggle from './ModeIconToggle.svelte';
  import Icon from './Icon.svelte';
  import { pressed } from '../lib/shortcuts';
  import { isSoulseekLink } from '../domains/users/soulseek-link';
  import { keyboardShortcutsBlocked } from '../lib/keyboard';
  import Modal from './Modal.svelte';
  import SearchConfiguration from '../domains/search/SearchConfiguration.svelte';

  export interface UserBrowseDraft {
    query: string;
    /** Link opens a slsk:// link; a link typed into either bar switches to it. */
    mode: 'user' | 'shares' | 'link';
  }

  interface Props {
    variant?: 'content' | 'user';
    /** The daemon's search suggestions: null while they are off. */
    searchCompletions?: Schema<'SearchCompletionsStateDto'> | null;
    value: SearchDraft;
    userValue: UserBrowseDraft;
    busy?: boolean;
    onchange: (value: SearchDraft) => void;
    onsubmit: (value: SearchDraft) => void;
    ondownloadrequest: (value: SearchDraft) => void;
    onuserchange: (value: UserBrowseDraft) => void;
    onusersubmit: (value: UserBrowseDraft) => void;
  }

  let { variant = 'content', searchCompletions = null, value, userValue, busy = false, onchange, onsubmit, ondownloadrequest, onuserchange, onusersubmit }: Props = $props();
  let settingsOpen = $state(false);
  // Reported by the field: the index choice only shows while no suggestions do.
  let showCompletions = $state(false);
  let modeMenuOpen = $state(false);
  let modeHelpOpen = $state(false);
  let settingsMounted = $state(false);
  let configurationError = $state<string | null>(null);
  let configurationPending = $state(false);
  let queuedDownload = false;
  let queuedSubmitKey = $state<string | null>(null);
  let searchRoot: HTMLDivElement;
  let searchEngaged = $state(false);
  // Until an index is chosen, the suggestion window asks which, with what each costs; then it shows the download.
  // A choice shows at once; the live state takes over when it reflects the choice.
  let chosenIndex = $state<'standard' | 'full' | 'off' | null>(null);
  let choiceApplied = $derived(chosenIndex === 'off' ? !searchCompletions : searchCompletions?.index === chosenIndex);
  $effect(() => { if (chosenIndex && choiceApplied) chosenIndex = null; });
  let indexDownload = $derived(chosenIndex === 'standard' || chosenIndex === 'full' ? { receivedBytes: 0, totalBytes: 0, unpacking: false }
    : searchCompletions?.index ? searchCompletions.download ?? null : null);
  let indexChoice = $derived(!chosenIndex && Boolean(searchCompletions && !searchCompletions.index && !searchCompletions.ready));
  let indexSizes = $state<Schema<'SearchIndexSizesDto'> | null>(null);
  let indexSizesAsked = false;
  let indexError = $state<string | null>(null);
  let indexPending = $state(false);
  async function changeIndexSetting(name: string, text: string, choice: 'standard' | 'full' | 'off'): Promise<void> {
    indexPending = true;
    indexError = null;
    chosenIndex = choice;
    try {
      await daemonApi.changeSetting(name, text);
    } catch (cause) {
      chosenIndex = null;
      indexError = cause instanceof DaemonApiError && cause.code === 'settings-disabled'
        ? `Settings can only be changed in the config file: set ${name} = ${text} there.`
        : cause instanceof Error ? cause.message : 'The setting could not be saved.';
    } finally {
      indexPending = false;
    }
  }
  let showIndex = $derived(variant === 'content' && searchEngaged && !settingsOpen && !modeMenuOpen && family(value.resultMode) !== 'generic'
    && !value.query.trim() && !value.artist.trim() && !value.title.trim() && (indexChoice || Boolean(indexDownload)));
  // The sizes come from the published index, so they are asked for only when someone is choosing.
  $effect(() => {
    if (!showIndex || !indexChoice || indexSizesAsked) return;
    indexSizesAsked = true;
    daemonApi.getSearchIndexSizes().then(sizes => indexSizes = sizes).catch(() => { indexSizesAsked = false; });
  });
  let conditionsResolved = $state(false);
  let configurationCustomized = $state(false);
  // The settings panel judges this against resolved defaults once opened; until
  // then any setting the draft carries, such as a chosen suggestion's, counts.
  let settingsCustomized = $derived(settingsMounted ? configurationCustomized
    : Boolean(value.expectedLength || value.profileNames?.length
      || (value.searchSettings && Object.keys(value.searchSettings).length)));
  // A link typed into the search bar swaps it for the user bar, and clearing it swaps back: typing continues there.
  let typingBeforeSwap = false;
  $effect.pre(() => { variant; typingBeforeSwap = Boolean(searchRoot?.contains(document.activeElement)); });
  $effect(() => {
    variant;
    modeMenuOpen = false;
    modeHelpOpen = false;
    if (untrack(() => typingBeforeSwap)) focusSearch();
  });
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

  const userModes: { value: UserBrowseDraft['mode']; label: string }[] = [
    { value: 'user', label: 'Profile' },
    { value: 'shares', label: 'Files' },
    { value: 'link', label: 'Link' },
  ];
  /** A slsk:// link typed or pasted into a search field opens in the user bar's Link mode. */
  function linkTyped(text: string, previous: string, setField: (text: string) => void): boolean {
    if (!isSoulseekLink(text)) return false;
    // Typed, the link's first characters already reached the field.
    if (previous.trim() && 'slsk://'.startsWith(previous.trim().toLowerCase())) setField('');
    onuserchange({ query: text.trim(), mode: 'link' });
    return true;
  }

  function userInput(text: string): void {
    onuserchange({ ...userValue, query: text, mode: isSoulseekLink(text) ? 'link' : userValue.mode });
  }

  const userPlaceholder = (mode: UserBrowseDraft['mode']) =>
    mode === 'link' ? 'Paste a slsk:// link…' : mode === 'shares' ? 'Browse user files…' : 'Search users…';

  function setMode(next: string): void {
    const resultMode = parseSearchResultMode(next);
    if (!resultMode || resultMode === value.resultMode) return;
    // The daemon resolves defaults for the new concrete intent.
    onchange(draftInMode(value, resultMode));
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

  function focusSearch(): void {
    void tick().then(() => {
      const bar = searchRoot?.querySelector('.search-bar');
      if (!(document.activeElement instanceof HTMLInputElement && bar?.contains(document.activeElement)))
        bar?.querySelector<HTMLInputElement>('input')?.focus();
    });
  }

  function submitDraft(download: boolean): void {
    if (download) ondownloadrequest(value);
    else onsubmit(value);
    dismissSearch();
  }

  /** Keys the field leaves: the arrows change mode while no suggestions show, and Enter searches. */
  function keydown(event: KeyboardEvent): void {
    // Shift+Up and Shift+Down change mode even while suggestions show; the plain arrows do when none do.
    if ((event.key === 'ArrowUp' || event.key === 'ArrowDown') && !event.altKey && !event.ctrlKey && !event.metaKey) {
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
      submit(event.ctrlKey);
    }
  }

  function submit(download: boolean): void {
    if (busy) return;
    if (configurationPending) {
      queuedDownload = download;
      queuedSubmitKey = submissionKey();
      return;
    }
    if (queuedSubmitKey) return;
    if (!configurationError) submitDraft(download);
  }

  function userKeydown(event: KeyboardEvent): void {
    if (event.isComposing) return;
    if ((event.key === 'ArrowUp' || event.key === 'ArrowDown') && !event.altKey && !event.ctrlKey && !event.metaKey) {
      event.preventDefault();
      const index = userModes.findIndex(option => option.value === userValue.mode);
      onuserchange({ ...userValue, mode: userModes.at((index + (event.key === 'ArrowDown' ? 1 : -1)) % userModes.length)!.value });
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
    if (pressed(event, 'focusSearch') && !keyboardShortcutsBlocked(event)) {
      event.preventDefault();
      focusSearch();
    }
  }
</script>

<svelte:window onkeydown={windowKeydown} onpointerdown={outsidePointerDown} />

<div class:mode-menu-open={modeMenuOpen} class="global-search" bind:this={searchRoot} onfocusin={(event) => {
  searchEngaged = true;
}} aria-label={variant === 'user' ? 'Browse Soulseek user' : 'Global Sockseek search'}>
  <div class="search-controls-row">
    {#if variant === 'user'}
      <div class="search-entry">
        <ModeIconToggle value={userValue.mode} options={userModes} ariaLabel="User browse mode" onchange={(mode) => { const next = userModes.find(option => option.value === mode); if (next) onuserchange({ ...userValue, mode: next.value }); }} bind:open={modeMenuOpen} onfocussearch={focusSearch} />
        <div class="field-group search-bar simple has-mode-picker user-browser-global-search">
          <input id="global-user-search" value={userValue.query} placeholder={userPlaceholder(userValue.mode)} autocomplete="off" spellcheck="false" aria-label={userPlaceholder(userValue.mode).replace('…', '')} oninput={(event) => userInput((event.currentTarget as HTMLInputElement).value)} onkeydown={userKeydown} />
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
      <SearchField id="global-search" {value} placeholder={placeholder()} {searchCompletions} engaged={searchEngaged} suppressed={settingsOpen || modeMenuOpen}
        {busy} picker shortcut bind:showing={showCompletions} {onchange} ondownload={() => submit(true)} onkeydown={keydown} onintercept={linkTyped} />

    </div>
    <button type="button" data-testid="search-config-toggle" class="button search-settings-button" aria-label="New search settings" aria-expanded={settingsOpen} onclick={() => { settingsMounted = true; settingsOpen = !settingsOpen; }}><Icon name="sliders" />{#if settingsCustomized}<i class="settings-disclosure-customized" aria-hidden="true"></i>{/if}</button>
    {/if}
  </div>
  {#if showIndex && !showCompletions}
    <section class="popover-panel form search-index" aria-label="Search suggestions" data-testid="search-index">
      {#if indexChoice}
        <header>
          <strong>Suggest artists, albums and tracks as you type?</strong>
          <p>Sockseek downloads an index of them once and keeps it up to date.</p>
        </header>
        <div class="search-index-choices">
          {#each [
            { index: 'standard' as const, title: 'Standard', text: 'Music most people listen to', size: indexSizes?.standard },
            { index: 'full' as const, title: 'Full', text: 'Adds rarely played music', size: indexSizes?.full },
          ] as choice (choice.index)}
            <button type="button" class="surface-card selectable search-index-choice" data-action={`search-index-${choice.index}`} disabled={indexPending}
              onpointerdown={(event) => event.preventDefault()} onclick={() => changeIndexSetting('web-search-completion-index', choice.index, choice.index)}>
              <Icon name="download" />
              <span>
                <span class="search-index-title">
                  <strong>{choice.title}</strong>
                  {#if choice.size}<small>{formatBytes(choice.size.downloadBytes)} download · {formatBytes(choice.size.diskBytes)} on disk</small>{/if}
                </span>
                <small>{choice.text}</small>
              </span>
            </button>
          {/each}
        </div>
        <button type="button" class="button quiet" data-action="search-index-off" disabled={indexPending}
          onpointerdown={(event) => event.preventDefault()} onclick={() => changeIndexSetting('web-search-completions', 'false', 'off')}>
          Turn off suggestions
        </button>
      {:else if indexDownload?.error}
        <p>Downloading search suggestions failed: {indexDownload.error}</p>
        <button type="button" class="button" data-action="search-index-retry"
          onpointerdown={(event) => event.preventDefault()} onclick={() => { void daemonApi.retrySearchIndex().catch(() => {}); }}>Retry</button>
      {:else if indexDownload}
        <p>{indexDownload.unpacking ? 'Unpacking search suggestions…' : !indexDownload.totalBytes ? 'Starting the download of search suggestions…' : `Downloading search suggestions: ${formatBytes(indexDownload.receivedBytes)} of ${formatBytes(indexDownload.totalBytes)}`}</p>
        <span class="progress-track search-index-progress" role="progressbar" aria-label="Search suggestions downloaded"
          aria-valuemin={0} aria-valuemax={indexDownload.totalBytes} aria-valuenow={indexDownload.receivedBytes}>
          <span style:width={`${indexDownload.totalBytes ? 100 * indexDownload.receivedBytes / indexDownload.totalBytes : 0}%`}></span>
        </span>
      {/if}
      {#if indexError}<p role="alert">{indexError}</p>{/if}
    </section>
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
