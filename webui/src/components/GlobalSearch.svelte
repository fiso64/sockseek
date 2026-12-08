<script lang="ts">
  import ManualLink from './ManualLink.svelte';
  import SettingLink from './SettingLink.svelte';
  import { tick, untrack } from 'svelte';
  import { daemonApi } from '../api/client';
  import { DaemonApiError } from '../api/http';
  import { formatBytes } from '../app/format';
  import type { Schema } from '../api/types';
  import { appPath } from '../app/paths';
  import { formatLength } from '../domains/presentation/items';
  import type { SearchDraft } from '../domains/search/model';
  import { draftInMode, editableSearchDraft, groupCopiesLabel, searchJobDraft, isGroupSearchMode, mergedSearchQuery, searchDelimiter, searchFamilyOptions as modes, searchModeFor, searchModeOptions, parseSearchResultMode, searchModeFamily as family } from '../domains/search/model';
  import ModeIconToggle from './ModeIconToggle.svelte';
  import Icon from './Icon.svelte';
  import { pressed } from '../lib/shortcuts';
  import { isSoulseekLink } from '../domains/users/soulseek-link';
  import { keyboardShortcutsBlocked } from '../lib/keyboard';
  import type { AppIconName } from '../app/icons';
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
  let suppressAutoSplit = $state(false);
  // The delimiter typed to split the fields, which merging puts back.
  let splitDelimiter: string | null = null;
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
  // Artist, album and track suggestions, once the daemon has its index.
  let completionsEnabled = $derived(searchCompletions?.ready ?? false);
  // With covers on, every suggestion has a picture: its cover, or an icon for what it is.
  let completionCovers = $derived(searchCompletions?.covers ?? false);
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
  let failedCovers = $state(new Set<string>());
  // A cover seen once shows at once afterwards; a new one fades in over its icon.
  let loadedCovers = $state(new Set<string>());
  let completions = $state<Schema<'SearchCompletionDto'>[]>([]);
  let completionIndex = $state(-1);
  let completionsClosed = $state(false);
  let completionsLoading = $state(false);
  // Where the next page starts; the list ends with "Show more" while there is one.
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
  // Kept with the kind of suggestion: an artist chosen in the artist field still leads to
  // album or track suggestions for it in the empty title field.
  let chosenText = '';
  // The split field last focused: the artist field suggests artists.
  let splitField = $state<'artist' | 'title'>('title');
  let artistField = $derived(value.mode === 'split' && splitField === 'artist');
  // Grouped searches start from an artist; split fields name the album or track again.
  let completionKind = $derived<'album' | 'track' | 'artist' | null>(value.resultMode === 'generic' ? null
    : artistField || isGroupSearchMode(value.resultMode) && value.mode !== 'split' ? 'artist'
    : family(value.resultMode) === 'album' ? 'album' : 'track');
  let completionText = $derived(artistField ? value.artist.trim() : value.mode === 'split'
    ? [value.artist.trim(), value.title.trim()].filter(Boolean).join(' ') : value.query.trim());
  // Split fields are asked separately, so the artist's words rank the artist and the title's the title.
  let completionQuery = $derived(artistField ? { q: value.artist.trim(), artist: null }
    : value.mode === 'split' ? { q: value.title.trim(), artist: value.artist.trim() } : { q: value.query.trim(), artist: null });
  $effect(() => {
    const kind = completionKind, text = completionText, query = completionQuery, engaged = searchEngaged;
    completionIndex = -1;
    insertOptionsFor = null;
    completionsClosed = false;
    moreRequest?.abort();
    completionsLoadingMore = false;
    if (!completionsEnabled || !kind || !engaged || text.length < 2 || `${kind}\n${text}` === chosenText) {
      completions = [];
      completionsNext = null;
      completionsLoading = false;
      return;
    }
    // The last list stays, dimmed, until the next arrives, so it does not flicker while typing.
    // The local index answers within milliseconds: ask on every keystroke, abandoning the last.
    const request = new AbortController();
    completionsLoading = true;
    daemonApi.getSearchCompletions(kind, query.q, query.artist, request.signal)
      .then(page => {
        if (request.signal.aborted) return;
        completions = page.items;
        completionsNext = page.nextOffset ?? null;
      })
      .catch(() => { if (!request.signal.aborted) { completions = []; completionsNext = null; } })
      .finally(() => { if (!request.signal.aborted) completionsLoading = false; });
    return () => request.abort();
  });
  // The menu opens once there is something to choose: text that matches nothing never shows it.
  // Nothing opens behind the mode menu: opening it also engages the search.
  let showCompletions = $derived(completions.length > 0 && !completionsClosed && searchEngaged && !settingsOpen && !modeMenuOpen);

  /** Appends the next page, without the releases already listed. */
  function loadMoreCompletions(): void {
    const kind = completionKind, offset = completionsNext;
    if (!kind || offset == null || completionsLoadingMore) return;
    const request = new AbortController();
    moreRequest = request;
    completionsLoadingMore = true;
    const first = completions.length;
    daemonApi.getSearchCompletions(kind, completionQuery.q, completionQuery.artist, request.signal, offset)
      .then(page => {
        if (request.signal.aborted) return;
        const listed = new Set(completions.map(completionKey));
        completions = [...completions, ...page.items.filter(item => !listed.has(completionKey(item)))];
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

  // What the last chosen suggestion added to the search settings. Emptying the title (or the
  // whole query when merged) removes those values, unless they were changed since.
  let inserted: { expectedLength?: number; lengthTolerance?: number; minTrackCount?: number; maxTrackCount?: number } | null = null;
  $effect(() => {
    // Read the text first: an effect only reruns for what it read.
    const empty = value.mode === 'split' ? !value.title.trim() : !value.query.trim();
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
      const folder = { ...settings.necessaryFolderCond };
      if (added.minTrackCount != null && folder.minTrackCount === added.minTrackCount) delete folder.minTrackCount;
      if (added.maxTrackCount != null && folder.maxTrackCount === added.maxTrackCount) delete folder.maxTrackCount;
      settings.necessaryFolderCond = Object.keys(folder).length ? folder : undefined;
      const kept = Object.fromEntries(Object.entries(settings).filter(([, entry]) => entry !== undefined));
      next.searchSettings = Object.keys(kept).length ? kept : undefined;
      onchange(next);
    });
  });

  /** What tells releases apart at a glance: the year, a track's album, what kind of album it is, and a track's length or an album's track count. */
  function completionDetails(item: Schema<'SearchCompletionDto'>): string {
    const tracks = item.minTrackCount && item.maxTrackCount
      ? `${item.minTrackCount === item.maxTrackCount ? item.minTrackCount : `${item.minTrackCount}–${item.maxTrackCount}`} track${item.maxTrackCount === 1 ? '' : 's'}`
      : null;
    // A plain album needs no label, and MusicBrainz's "Other" says nothing.
    const kind = item.type === 'Album' || item.type === 'Other' ? null : item.type;
    return [item.year, item.album, kind, ...(item.secondaryTypes ?? []), item.bootleg ? 'Bootleg' : null,
      item.lengthSeconds ? formatLength(item.lengthSeconds) : tracks].filter(Boolean).join(' · ');
  }

  function completionKey(item: Schema<'SearchCompletionDto'>): string {
    return [item.artist, item.title, item.disambiguation ?? ''].join('\n').toLowerCase();
  }

  // Compilations credit no artist worth searching for.
  const variousArtistsRegex = /^(various( artists)?|v\.? ?a\.?|v\/a|varios( artistas)?|vari( artisti)?|verschiedene( interpreten| künstler)?|artistes divers|diversos( artistas)?|multiple artists)$/i;
  const isVariousArtists = (artist: string) => variousArtistsRegex.test(artist.trim().replace(/\s+/g, ' '));

  // The ways a title suggestion can be inserted besides the usual one. They replace the list
  // until one is chosen or Left goes back.
  type InsertOption = 'artist' | 'title' | 'unbounded' | 'album' | 'download';
  // The shortcut does the same on the suggestion itself, without opening these.
  type InsertChoice = { option: InsertOption; text: string; detail: string; icon: AppIconName; shortcut?: string };
  let insertOptionsFor = $state<number | null>(null);
  let insertOptionIndex = $state(0);
  function insertOptions(item: Schema<'SearchCompletionDto'>): InsertChoice[] {
    if (!item.title) return [];
    const album = completionKind === 'album';
    const various = isVariousArtists(item.artist);
    const both = (title: string) => various ? title : `${item.artist} – ${title}`;
    const bounded = album ? Boolean(item.minTrackCount && item.maxTrackCount) : Boolean(item.lengthSeconds);
    return [
      ...(various ? [] : [{ option: 'artist' as const, text: item.artist, detail: 'Insert artist only', icon: 'user' as const, shortcut: 'Tab' }]),
      { option: 'title', text: item.title, detail: album ? 'Insert album title only' : 'Insert track title only', icon: album ? 'album' : 'track', shortcut: 'Shift+Tab' },
      ...(bounded ? [{ option: 'unbounded' as const, text: both(item.title),
        detail: album ? 'Insert without track counts' : 'Insert without length', icon: album ? 'album' as const : 'track' as const }] : []),
      ...(!album && item.album ? [{ option: 'album' as const, text: both(item.album), detail: 'Insert its album, as an album search', icon: 'album' as const }] : []),
      { option: 'download', text: both(item.title), detail: 'Insert and download automatically', icon: 'fast-forward', shortcut: 'Ctrl+Enter' },
    ];
  }
  function openInsertOptions(index: number): void {
    if (!insertOptions(completions[index]!).length) return;
    completionIndex = index;
    insertOptionsFor = index;
    insertOptionIndex = 0;
    void tick().then(() => completionList?.scrollTo({ top: 0 }));
  }
  function closeInsertOptions(): void {
    insertOptionsFor = null;
    void tick().then(() => completionList?.querySelector('.search-completion.active')?.scrollIntoView({ block: 'nearest' }));
  }

  /** An album or track's artist alone: the fields split, with the title to type next,
   *  so suggestions continue among that artist's releases. */
  function chooseCompletionArtist(item: Schema<'SearchCompletionDto'>): void {
    const artist = item.artist;
    const title = value.mode === 'split' ? value.title : '';
    completionIndex = -1;
    onchange({ ...value, mode: 'split', query: '', artist, title });
    void tick().then(() => {
      const input = searchRoot?.querySelector<HTMLInputElement>('#global-search-title');
      input?.focus();
      input?.setSelectionRange(title.length, title.length);
    });
  }

  /** A suggestion fills in artist and title, with its track count or length; Enter then searches.
   *  Downloading, as Ctrl+Enter does, waits for the inserted values to settle. */
  function chooseCompletion(item: Schema<'SearchCompletionDto'>, option?: InsertOption, download = false): void {
    if (option === 'download') {
      chooseCompletion(item, undefined, true);
      return;
    }
    const inserting = insertCompletion(item, option);
    if (download) void inserting.then(() => tick()).then(() => submit(true));
  }

  function insertCompletion(item: Schema<'SearchCompletionDto'>, option?: InsertOption): Promise<void> {
    insertOptionsFor = null;
    if (option === 'artist') {
      chooseCompletionArtist(item);
      return Promise.resolve();
    }
    completions = [];
    if (!item.title) {
      chosenText = `${completionKind}\n${item.artist.trim()}`;
      if (value.mode !== 'split') {
        // An artist for a grouped search: the lone query names the artist.
        onchange({ ...value, query: item.artist });
        return Promise.resolve();
      }
      // The artist field is filled in; the title is next.
      onchange({ ...value, artist: item.artist });
      void tick().then(() => searchRoot?.querySelector<HTMLInputElement>('#global-search-title')?.focus());
      return Promise.resolve();
    }
    const artist = option === 'title' || isVariousArtists(item.artist) ? '' : item.artist;
    // A track's album switches to album search, grouped if the track search was.
    const title = option === 'album' && item.album ? item.album : item.title;
    const resultMode = option === 'album' ? searchModeFor('album', isGroupSearchMode(value.resultMode)) : value.resultMode;
    const bounded = option !== 'unbounded' && option !== 'album';
    chosenText = `${family(resultMode)}\n${[artist.trim(), title.trim()].filter(Boolean).join(' ')}`;
    const next: SearchDraft = { ...editableSearchDraft(value), resultMode, mode: 'split', query: '', artist, title };
    inserted = {};
    if (bounded && family(resultMode) === 'track' && item.lengthSeconds) {
      // Rips and releases differ by a second or two from the catalogue's length, and common
      // recordings such as a remaster's by a few more, up to a limit.
      // TODO: insert the span as a minimum and maximum length once search conditions have them,
      // gated like the album track counts below by options like extract-min-tracks.
      const spread = Math.max(item.lengthSeconds - (item.minLengthSeconds ?? item.lengthSeconds),
        (item.maxLengthSeconds ?? item.lengthSeconds) - item.lengthSeconds);
      const lengthTolerance = Math.min(3 + spread, 15);
      const settings = next.searchSettings ?? {};
      next.expectedLength = item.lengthSeconds;
      next.searchSettings = { ...settings, necessaryCond: { ...settings.necessaryCond, lengthTolerance } };
      inserted = { expectedLength: item.lengthSeconds, lengthTolerance };
    }
    onchange(next);
    void tick().then(() => searchRoot?.querySelector<HTMLInputElement>('#global-search-title')?.focus());
    return bounded && family(resultMode) === 'album' && item.minTrackCount && item.maxTrackCount
      ? insertTrackCounts(next, item.minTrackCount, item.maxTrackCount) : Promise.resolve();
  }

  let trackCountRequest: AbortController | null = null;

  /** Common editions' track counts, such as a deluxe one's with bonus tracks, as extract-min-tracks
   *  and extract-max-tracks allow for this search, auto-profiles included. */
  function insertTrackCounts(chosen: SearchDraft, minTrackCount: number, maxTrackCount: number): Promise<void> {
    trackCountRequest?.abort();
    const request = trackCountRequest = new AbortController();
    return daemonApi.resolveEffectiveSettings({ job: searchJobDraft(chosen), options: { profileNames: chosen.profileNames } }, request.signal)
      .then(response => {
        // The search changed meanwhile: the counts belong to another album.
        if (request.signal.aborted || value.artist !== chosen.artist || value.title !== chosen.title || value.resultMode !== chosen.resultMode) return;
        const extraction = response.settings.values.extraction;
        const added = {
          minTrackCount: extraction?.setAlbumMinTrackCount === false ? undefined : minTrackCount,
          maxTrackCount: extraction?.setAlbumMaxTrackCount === false ? undefined : maxTrackCount,
        };
        if (added.minTrackCount == null && added.maxTrackCount == null) return;
        const settings = value.searchSettings ?? {};
        onchange({ ...value, searchSettings: { ...settings, necessaryFolderCond: { ...settings.necessaryFolderCond, ...Object.fromEntries(
          Object.entries(added).filter(([, count]) => count != null)) } } });
        inserted = { ...inserted, ...added };
      })
      .catch(() => {});
  }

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

  function setSimple(query: string): void {
    splitDelimiter = null;
    onchange({ ...editableSearchDraft(value), mode: 'simple', query, artist: '', title: '' });
  }

  function setSplit(artist: string, title: string): void {
    onchange({ ...editableSearchDraft(value), mode: 'split', query: '', artist, title });
  }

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

  function handleInput(event: Event): void {
    const query = (event.currentTarget as HTMLInputElement).value;
    if (linkTyped(query, value.query, setSimple)) return;
    if (value.resultMode === 'generic' || (event instanceof InputEvent && event.isComposing)) return setSimple(query);
    const delimiter = searchDelimiter(query);
    if (!delimiter || suppressAutoSplit) {
      if (!delimiter) suppressAutoSplit = false;
      return setSimple(query);
    }
    splitQuery(query, delimiter);
  }

  /** Typing a delimiter continues in the title; the button and Alt+S start at the first field. */
  function splitQuery(query: string, delimiter = searchDelimiter(query), focusFirst = false): void {
    const loneTitle = !delimiter && !isGroupSearchMode(value.resultMode);
    const typed = searchRoot?.querySelector<HTMLInputElement>('#global-search-simple');
    const from = delimiter && typed ? {
      divider: (textX(typed, query.slice(0, delimiter.index)) + textX(typed, query.slice(0, delimiter.index + delimiter.length))) / 2,
      title: textX(typed, query.slice(0, delimiter.index + delimiter.length)),
    } : null;
    if (delimiter) {
      setSplit(query.slice(0, delimiter.index), query.slice(delimiter.index + delimiter.length));
      splitDelimiter = query.slice(delimiter.index, delimiter.index + delimiter.length);
    } else if (loneTitle) setSplit('', query);
    else setSplit(query, '');

    const field = focusFirst || loneTitle && query.trim() ? 'artist' : 'title';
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
    const combined = mergedSearchQuery(value.artist, value.title, splitDelimiter);
    suppressAutoSplit = true;
    setSimple(combined);
    void tick().then(() => {
      const input = searchRoot?.querySelector<HTMLInputElement>('#global-search-simple');
      input?.focus();
      input?.setSelectionRange(combined.length, combined.length);
    });
  }

  function submitDraft(download: boolean): void {
    if (download) ondownloadrequest(value);
    else onsubmit(value);
    dismissSearch();
  }

  function keydown(event: KeyboardEvent): void {
    if (event.isComposing) return;
    // Alt+S splits or merges the fields. The key, not the character: Alt+S types ß on a Mac.
    if (pressed(event, 'splitFields') && value.resultMode !== 'generic') {
      event.preventDefault();
      if (value.mode === 'split') merge();
      else splitQuery(value.query, undefined, true);
      return;
    }
    if (showCompletions && insertOptionsFor != null && !event.altKey && !event.metaKey && !event.shiftKey
      && (!event.ctrlKey || event.key === 'Enter')) {
      // A suggestion's insert options are open: the keys work in them.
      const options = insertOptions(completions[insertOptionsFor]!);
      if (event.key === 'ArrowDown' || event.key === 'ArrowUp') {
        event.preventDefault();
        insertOptionIndex = Math.max(0, Math.min(options.length - 1, insertOptionIndex + (event.key === 'ArrowDown' ? 1 : -1)));
        return;
      }
      if (event.key === 'Enter') {
        event.preventDefault();
        chooseCompletion(completions[insertOptionsFor]!, options[insertOptionIndex]!.option, event.ctrlKey);
        return;
      }
      if (event.key === 'ArrowLeft' && !event.altKey || event.key === 'Escape') {
        event.preventDefault();
        event.stopPropagation();
        closeInsertOptions();
        return;
      }
    }
    // Tab inserts a title suggestion's artist alone, Shift+Tab its title alone.
    if (showCompletions && event.key === 'Tab' && !event.altKey && !event.ctrlKey && !event.metaKey
      && completionIndex < completions.length && completions[completionIndex]?.title) {
      event.preventDefault();
      // A compilation has no artist to insert.
      const item = completions[completionIndex]!, option = event.shiftKey ? 'title' : 'artist';
      if (insertOptions(item).some(choice => choice.option === option)) chooseCompletion(item, option);
      return;
    }
    // Ctrl+Enter on a suggestion inserts it and downloads, as it does for typed text.
    if (showCompletions && event.key === 'Enter' && event.ctrlKey && !event.altKey && !event.metaKey && !event.shiftKey
      && completionIndex >= 0 && completionIndex < completions.length) {
      event.preventDefault();
      chooseCompletion(completions[completionIndex]!, undefined, true);
      return;
    }
    if (showCompletions && completions.length > 0 && !event.altKey && !event.ctrlKey && !event.metaKey && !event.shiftKey) {
      if (event.key === 'ArrowRight' && completionIndex >= 0 && completionIndex < completions.length
        && insertOptions(completions[completionIndex]!).length) {
        event.preventDefault();
        openInsertOptions(completionIndex);
        return;
      }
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

  /** Ctrl+A in a fully selected split field selects the other one too, as if they were one field. */
  let bothFieldsSelected = $state(false);

  /** The width of a field's text, so the other field can paint it as selected. */
  function textWidth(input: HTMLInputElement): number {
    const context = document.createElement('canvas').getContext('2d');
    if (!context) return input.clientWidth;
    const style = getComputedStyle(input);
    context.font = `${style.fontStyle} ${style.fontWeight} ${style.fontSize} ${style.fontFamily}`;
    return Math.ceil(context.measureText(input.value).width);
  }

  function splitKeydown(event: KeyboardEvent, field: 'artist' | 'title'): void {
    if (event.isComposing) return;
    const input = event.currentTarget as HTMLInputElement;
    const other = searchRoot?.querySelector<HTMLInputElement>(field === 'artist' ? '#global-search-title' : '#global-search-artist');
    // An empty field counts as fully selected, so Ctrl+A goes straight to the other one.
    if (pressed(event, 'selectBothFields') && (input.value || other?.value) && input.selectionStart === 0 && input.selectionEnd === input.value.length) {
      event.preventDefault();
      bothFieldsSelected = true;
      other?.style.setProperty('--selected-text-width', `${textWidth(other)}px`);
      return;
    }
    if (bothFieldsSelected && !['Control', 'Meta', 'Shift', 'Alt'].includes(event.key)) {
      bothFieldsSelected = false;
      if (event.key === 'Backspace' || event.key === 'Delete') {
        event.preventDefault();
        clear();
        return;
      }
      // Typing replaces both, as it replaces a selection.
      if (event.key.length === 1 && !event.ctrlKey && !event.metaKey && !event.altKey) {
        event.preventDefault();
        setSimple(event.key);
        void tick().then(() => {
          const simple = searchRoot?.querySelector<HTMLInputElement>('#global-search-simple');
          simple?.focus();
          simple?.setSelectionRange(simple.value.length, simple.value.length);
        });
        return;
      }
    }
    if (event.key === 'Backspace' && !value[field]) {
      event.preventDefault();
      merge();
      return;
    }
    keydown(event);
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
  const id = (event.target as HTMLElement).id;
  if (id === 'global-search-artist' || id === 'global-search-title') splitField = id === 'global-search-artist' ? 'artist' : 'title';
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
      <div class="field-group search-bar has-mode-picker" class:simple={value.mode === 'simple'} class:split={value.mode === 'split'}
        class:both-fields-selected={bothFieldsSelected && value.mode === 'split'} onfocusout={() => bothFieldsSelected = false}>
        {#if value.mode === 'simple'}
          <input id="global-search-simple" value={value.query} disabled={busy} placeholder={placeholder()} autocomplete="off" spellcheck="false" aria-label={placeholder().replace('…', '')} oninput={handleInput} onkeydown={keydown} />
          {#if value.query}
            <button type="button" class="search-clear-button" aria-label="Clear search" title="Clear search" onclick={clear}><Icon name="x" /></button>
          {:else}
            <span class="search-shortcut" aria-hidden="true">/</span>
          {/if}
          {#if value.resultMode !== 'generic'}<button type="button" class="search-mode-button" aria-label="split" title="Split search fields (Alt+S)" onclick={() => splitQuery(value.query, undefined, true)}><Icon name="search-split" /></button>{/if}
        {:else}
          <label class="search-field"><span>artist</span><input id="global-search-artist" value={value.artist} placeholder="artist…" autocomplete="off" spellcheck="false" oninput={(event) => { const text = (event.currentTarget as HTMLInputElement).value; if (!linkTyped(text, value.artist, artist => setSplit(artist, value.title))) setSplit(text, value.title); }} onkeydown={(event) => splitKeydown(event, 'artist')} onpointerdown={() => bothFieldsSelected = false} /></label>
          <span class="search-divider" aria-hidden="true"></span>
          <label class="search-field"><span>{family(value.resultMode) === 'album' ? 'album' : 'track'}</span><input id="global-search-title" value={value.title} placeholder={family(value.resultMode) === 'album' ? 'album…' : 'track…'} autocomplete="off" spellcheck="false" oninput={(event) => { const text = (event.currentTarget as HTMLInputElement).value; if (!linkTyped(text, value.title, title => setSplit(value.artist, title))) setSplit(value.artist, text); }} onkeydown={(event) => splitKeydown(event, 'title')} onpointerdown={() => bothFieldsSelected = false} /></label>
          <!-- Always laid out, so the fields keep their width when it appears. -->
          <button type="button" class="search-clear-button" aria-label="Clear search" title="Clear search" disabled={!value.artist && !value.title} onclick={clear}><Icon name="x" /></button>
          <button type="button" class="search-mode-button" aria-label="merge"
            disabled={!canMerge}
            title={canMerge ? 'Merge search fields (Alt+S)' : 'Enter an artist to merge these fields'} onclick={merge}><Icon name="search-merge" /></button>
        {/if}
      </div>

    </div>
    <button type="button" data-testid="search-config-toggle" class="button search-settings-button" aria-label="New search settings" aria-expanded={settingsOpen} onclick={() => { settingsMounted = true; settingsOpen = !settingsOpen; }}><Icon name="sliders" />{#if settingsCustomized}<i class="settings-disclosure-customized" aria-hidden="true"></i>{/if}</button>
    {/if}
  </div>
  {#if variant === 'content' && showCompletions}
    <ul bind:this={completionList} class="popover-panel form search-completions" class:refreshing={completionsLoading} role="listbox"
      aria-label="Suggestions" aria-busy={completionsLoading} data-testid="search-completions">
      {#if insertOptionsFor != null && completions[insertOptionsFor]}
        {@const item = completions[insertOptionsFor]!}
        <li class="search-completion-back">
          <button type="button" tabindex="-1" class="menu-item" data-action="search-completion-options-back" title="Back (←)"
            onpointerdown={(event) => event.preventDefault()} onclick={closeInsertOptions}><Icon name="arrow-left" /><span>{item.title}</span></button>
        </li>
        {#each insertOptions(item) as choice, optionIndex (choice.option)}
          <li role="option" aria-selected={optionIndex === insertOptionIndex}>
            <button type="button" tabindex="-1" class="menu-item search-completion" class:active={optionIndex === insertOptionIndex}
              data-action={`search-completion-insert-${choice.option}`} onpointerdown={(event) => event.preventDefault()}
              onclick={() => chooseCompletion(item, choice.option)}>
              <span class="search-completion-picture" class:artist={choice.option === 'artist'} class:download={choice.option === 'download'}><Icon name={choice.icon} /></span>
              <span><strong>{choice.text}</strong><small>{choice.detail}</small></span>
              {#if choice.shortcut}<span class="search-completion-shortcut"><kbd>{choice.shortcut}</kbd> on result</span>{/if}
            </button>
          </li>
        {/each}
      {:else}
      {#each completions as item, index (index)}
        <li role="option" aria-selected={index === completionIndex}>
          <button type="button" tabindex="-1" class="menu-item search-completion" class:active={index === completionIndex}
            onpointerdown={(event) => event.preventDefault()} onclick={() => chooseCompletion(item)}>
            {#if completionCovers}
              <span class="search-completion-picture" class:artist={!item.title}>
                <Icon name={!item.title ? 'user' : completionKind === 'album' ? 'album' : 'track'} />
                {#if item.coverUrl && !failedCovers.has(item.coverUrl)}
                  {#key item.coverUrl}
                    <img src={appPath(item.coverUrl)} alt="" class:loaded={loadedCovers.has(item.coverUrl)}
                      onload={() => loadedCovers = new Set(loadedCovers).add(item.coverUrl!)}
                      onerror={() => failedCovers = new Set(failedCovers).add(item.coverUrl!)} />
                  {/key}
                {/if}
              </span>
            {/if}
            {#if item.title}<span><strong>{item.title}</strong><small><span>{item.artist}</span>{#if completionDetails(item)}<span>{completionDetails(item)}</span>{/if}</small></span>
            {:else}<span><strong>{item.artist}</strong>{#if item.disambiguation}<small>{item.disambiguation}</small>{/if}</span>{/if}
          </button>
          {#if item.title}
            <button type="button" tabindex="-1" class="search-completion-options-button" aria-label="Insert options" title="Insert options (→)"
              data-action="search-completion-options" onpointerdown={(event) => event.preventDefault()}
              onclick={() => openInsertOptions(index)}><Icon name="chevron-right" /></button>
          {/if}
        </li>
      {/each}
      {#if completionsLoadingMore}
        {#each { length: 2 }, index (index)}
          <li class="search-completion search-completion-placeholder" aria-hidden="true">
            {#if completionCovers}<span class="search-completion-picture"></span>{/if}<span><i></i><i></i></span>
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
      {/if}
    </ul>
  {/if}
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
