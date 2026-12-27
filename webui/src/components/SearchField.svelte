<script lang="ts">
  import { tick, untrack } from 'svelte';
  import { daemonApi } from '../api/client';
  import type { Schema } from '../api/types';
  import { appPath } from '../app/paths';
  import { formatLength } from '../domains/presentation/items';
  import type { SearchDraft } from '../domains/search/model';
  import { draftInMode, editableSearchDraft, searchJobDraft, isGroupSearchMode, mergedSearchQuery, searchDelimiter, searchModeFor, searchModeFamily as family } from '../domains/search/model';
  import Icon from './Icon.svelte';
  import { pressed } from '../lib/shortcuts';
  import type { AppIconName } from '../app/icons';

  /**
   * The search text of a draft: one field, or artist and title split, with
   * suggestions from the daemon's index. The top bar and the automatic download
   * dialog both use it; what surrounds the field and what Enter does is theirs.
   */
  interface Props {
    value: SearchDraft;
    /** Prefixes the inputs' ids: `<id>-simple`, `<id>-artist` and `<id>-title`. */
    id: string;
    placeholder: string;
    /** The daemon's search suggestions: null while they are off. */
    searchCompletions?: Schema<'SearchCompletionsStateDto'> | null;
    /** The search is being worked in: suggestions only show then. */
    engaged: boolean;
    /** Something else is open over the field, such as its settings. */
    suppressed?: boolean;
    busy?: boolean;
    /** Sits beside a mode picker. */
    picker?: boolean;
    /** At the height and text size of an ordinary field, for use among them. */
    compact?: boolean;
    /** The suggestions lie over whatever holds the field, placed by where the field is on screen: a dialog would cut them off. */
    floating?: boolean;
    /** Shows the key that focuses the field while it is empty. */
    shortcut?: boolean;
    /** Suggestions are showing. */
    showing?: boolean;
    onchange: (value: SearchDraft) => void;
    /** A suggestion was inserted to be downloaded at once. */
    ondownload: () => void;
    /** Keys the field has no use for: Enter, and the arrows while no suggestions show. */
    onkeydown?: (event: KeyboardEvent) => void;
    /** Choosing a suggestion acts on it at once, as its download option does. */
    commitOnChoose?: boolean;
    /** The x is always there and puts the field away, instead of clearing it. */
    oncancel?: () => void;
    /** The field names an artist and nothing else: it suggests artists and does not split. */
    artistOnly?: boolean;
    /** The first suggestion is highlighted as soon as the list shows, so Enter takes it. */
    highlightFirst?: boolean;
    /** An artist was chosen from the suggestions. */
    onartist?: (artist: Schema<'SearchCompletionDto'>) => void;
    /** Typed text the owner takes over, such as a link; true when it did. */
    onintercept?: (text: string, previous: string, setField: (text: string) => void) => boolean;
  }

  let { value, id, placeholder, searchCompletions = null, engaged, suppressed = false, busy = false, picker = false, compact = false, floating = false, shortcut = false,
    showing = $bindable(false), onchange, ondownload, onkeydown, onintercept, commitOnChoose = false, oncancel, artistOnly = false, highlightFirst = false, onartist }: Props = $props();
  let bar = $state<HTMLDivElement>();
  function float(list: HTMLElement, on: boolean) {
    if (!on) return;
    const place = () => {
      if (!bar) return;
      const field = bar.getBoundingClientRect();
      const top = field.bottom + 6;
      Object.assign(list.style, { position: 'fixed', left: `${field.left}px`, right: 'auto', top: `${top}px`, width: `${field.width}px`,
        maxHeight: `${Math.max(120, Math.min(520, document.documentElement.clientHeight - top - 8))}px` });
    };
    place();
    window.addEventListener('resize', place);
    // Whatever scrolls the field moves the list with it.
    document.addEventListener('scroll', place, true);
    return { destroy() { window.removeEventListener('resize', place); document.removeEventListener('scroll', place, true); } };
  }
  const inputOf = (field: 'simple' | 'artist' | 'title') => bar?.querySelector<HTMLInputElement>(`#${id}-${field}`);
  let suppressAutoSplit = $state(false);
  // The delimiter typed to split the fields, which merging puts back.
  let splitDelimiter: string | null = null;
  // Artist, album and track suggestions, once the daemon has its index.
  let completionsEnabled = $derived(searchCompletions?.ready ?? false);
  // With covers on, every suggestion has a picture: its cover, or an icon for what it is.
  let completionCovers = $derived(searchCompletions?.covers ?? false);
  let failedCovers = $state(new Set<string>());
  // A cover seen once shows at once afterwards; a new one fades in over its icon.
  let loadedCovers = $state(new Set<string>());
  let completions = $state<Schema<'SearchCompletionDto'>[]>([]);
  // Where the highlight rests when the keyboard has not moved it: on no row, or on the first.
  let restIndex = $derived(highlightFirst ? 0 : -1);
  let completionIndex = $state(-1);
  let completionsClosed = $state(false);
  let completionsLoading = $state(false);
  // Where the next page starts; the list ends with "Show more" while there is one.
  let completionsNext = $state<number | null>(null);
  let completionsLoadingMore = $state(false);
  let moreRequest: AbortController | null = null;
  let completionList = $state<HTMLUListElement>();
  // The pointer moved the highlight: its row is in view already, and scrolling to it makes the list creep.
  let pointed = false;
  // The highlighted row stays in view as the keyboard moves past the list's edge.
  $effect(() => {
    const index = completionIndex;
    if (pointed) {
      pointed = false;
      return;
    }
    if (index >= 0) completionList?.querySelectorAll('[role="option"]')[index]?.scrollIntoView({ block: 'nearest' });
  });
  // The "Show more" row follows the suggestions in keyboard order.
  let completionRows = $derived(completions.length + (completionsNext != null && !completionsLoadingMore ? 1 : 0));
  // The text a chosen suggestion inserted: suggesting it again would only repeat it.
  // Kept with the kind of suggestion: an artist chosen in the artist field still leads to
  // album or track suggestions for it in the empty title field.
  // Typing forgets it: text edited back to what was chosen is typed text, and is suggested for.
  let chosenText = '';
  // The split field last focused: the artist field suggests artists.
  let splitField = $state<'artist' | 'title'>('title');
  let artistField = $derived(value.mode === 'split' && splitField === 'artist');
  const titleKind = (mode: SearchDraft['resultMode']): Schema<'SearchCompletionKind'> => family(mode) === 'album' ? 'Album' : 'Track';
  // Grouped searches start from an artist; split fields name the album or track again.
  let completionKind = $derived<Schema<'SearchCompletionKind'> | null>(value.resultMode === 'generic' ? null
    : artistOnly || artistField || isGroupSearchMode(value.resultMode) && value.mode !== 'split' ? 'Artist'
    : titleKind(value.resultMode));
  let completionText = $derived(artistField ? value.artist.trim() : value.mode === 'split'
    ? [value.artist.trim(), value.title.trim()].filter(Boolean).join(' ') : value.query.trim());
  // Split fields are asked separately, so the artist's words rank the artist and the title's the title.
  let completionQuery = $derived(artistField ? { q: value.artist.trim(), artist: null }
    : value.mode === 'split' ? { q: value.title.trim(), artist: value.artist.trim() } : { q: value.query.trim(), artist: null });
  // Changing the mode never opens the list: unless it showed at the first change, it stays closed
  // until there is more input or the field is left.
  let listShown = false;
  let modeChanged = false;
  let listedFor: { mode: SearchDraft['resultMode']; active: boolean } | null = null;
  $effect(() => {
    const kind = completionKind, text = completionText, query = completionQuery, active = engaged, mode = value.resultMode;
    completionIndex = restIndex;
    insertOptionsFor = null;
    if (listedFor && mode !== listedFor.mode) {
      if (!modeChanged && !listShown) completionsClosed = true;
      modeChanged = true;
    } else if (!modeChanged || listedFor?.active && !active) completionsClosed = modeChanged = false;
    listedFor = { mode, active };
    moreRequest?.abort();
    completionsLoadingMore = false;
    if (!completionsEnabled || !kind || !active || text.length < 2 || `${kind}\n${text}` === chosenText || untrack(() => completionsClosed)) {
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
  let showCompletions = $derived(completions.length > 0 && !completionsClosed && engaged && !suppressed);
  $effect(() => {
    showing = showCompletions;
    // The mode menu covers the list without closing it.
    if (!suppressed) listShown = showCompletions;
  });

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

  // What the last chosen suggestion added to the search settings. Emptying the title (or the whole
  // query when merged) or choosing another removes those values, unless they were changed since.
  let inserted: { expectedLength?: number; lengthTolerance?: number; minTrackCount?: number; maxTrackCount?: number } | null = null;
  // Drops the length tolerance the suggestion set, if it still has that value.
  function withoutInsertedTolerance<T extends { lengthTolerance?: number | null }>(conditions: T | null | undefined, added?: number): T | null | undefined {
    if (added == null || !conditions || conditions.lengthTolerance !== added) return conditions;
    const { lengthTolerance: _, ...rest } = conditions;
    return Object.keys(rest).length ? rest as T : undefined;
  }
  function withoutInserted(draft: SearchDraft): SearchDraft {
    if (!inserted) return draft;
    const added = inserted;
    inserted = null;
    const next: SearchDraft = { ...draft };
    if (added.expectedLength != null && next.expectedLength === added.expectedLength) next.expectedLength = undefined;
    const settings = { ...next.searchSettings };
    settings.necessaryCond = withoutInsertedTolerance(settings.necessaryCond, added.lengthTolerance);
    settings.preferredCond = withoutInsertedTolerance(settings.preferredCond, added.lengthTolerance);
    const folder = { ...settings.necessaryFolderCond };
    if (added.minTrackCount != null && folder.minTrackCount === added.minTrackCount) delete folder.minTrackCount;
    if (added.maxTrackCount != null && folder.maxTrackCount === added.maxTrackCount) delete folder.maxTrackCount;
    settings.necessaryFolderCond = Object.keys(folder).length ? folder : undefined;
    const kept = Object.fromEntries(Object.entries(settings).filter(([, entry]) => entry !== undefined));
    next.searchSettings = Object.keys(kept).length ? kept : undefined;
    return next;
  }
  $effect(() => {
    // Read the text first: an effect only reruns for what it read.
    const empty = value.mode === 'split' ? !value.title.trim() : !value.query.trim();
    if (empty && inserted) untrack(() => onchange(withoutInserted(value)));
  });

  /** What tells releases apart at a glance: the year, a track's album, what kind of album it is, and a track's length or an album's track count. */
  function completionDetails(item: Schema<'SearchCompletionDto'>): string {
    const tracks = completionKind === 'Album' && item.minTrackCount && item.maxTrackCount
      ? `${item.minTrackCount === item.maxTrackCount ? item.minTrackCount : `${item.minTrackCount}–${item.maxTrackCount}`} track${item.maxTrackCount === 1 ? '' : 's'}`
      : null;
    // A plain album needs no label, and MusicBrainz's "Other" says nothing.
    const kind = item.type === 'Album' || item.type === 'Other' ? null : item.type;
    return [item.year, item.album, kind, ...(item.secondaryTypes ?? []), item.bootleg ? 'Bootleg' : null,
      item.length ? formatLength(item.length) : tracks].filter(Boolean).join(' · ');
  }

  function completionKey(item: Schema<'SearchCompletionDto'>): string {
    return [item.artist, item.title, item.disambiguation ?? ''].join('\n').toLowerCase();
  }

  // Compilations credit no artist worth searching for.
  const variousArtistsRegex = /^(various( artists)?|v\.? ?a\.?|v\/a|varios( artistas)?|vari( artisti)?|verschiedene( interpreten| künstler)?|artistes divers|diversos( artistas)?|multiple artists)$/i;
  const isVariousArtists = (artist: string) => variousArtistsRegex.test(artist.trim().replace(/\s+/g, ' '));

  // The ways a title suggestion can be inserted besides the usual one. They replace the list
  // until one is chosen or Left goes back.
  type InsertOption = 'artist' | 'title' | 'unbounded' | 'album' | 'download' | 'musicbrainz';
  // The shortcut does the same on the suggestion itself, without opening these.
  type InsertChoice = { option: InsertOption; text: string; detail: string; icon: AppIconName; shortcut?: string };
  let insertOptionsFor = $state<number | null>(null);
  let insertOptionIndex = $state(0);
  const albumArtist = (item: Schema<'SearchCompletionDto'>) => item.albumArtist ?? item.artist;
  function insertOptions(item: Schema<'SearchCompletionDto'>): InsertChoice[] {
    // An artist has nothing else to insert, only its page to look at.
    if (!item.title) return item.id ? [{ option: 'musicbrainz', text: item.artist, detail: 'View this artist on MusicBrainz', icon: 'link' }] : [];
    const album = completionKind === 'Album';
    const various = isVariousArtists(item.artist);
    const both = (title: string, artist = item.artist) => isVariousArtists(artist) ? title : `${artist} – ${title}`;
    const bounded = album ? Boolean(item.minTrackCount && item.maxTrackCount) : Boolean(item.length);
    return [
      ...(various ? [] : [{ option: 'artist' as const, text: item.artist, detail: 'Insert artist only', icon: 'user' as const, shortcut: 'Tab' }]),
      { option: 'title', text: item.title, detail: album ? 'Insert album title only' : 'Insert track title only', icon: album ? 'album' : 'track', shortcut: 'Shift+Tab' },
      ...(bounded ? [{ option: 'unbounded' as const, text: both(item.title),
        detail: album ? 'Insert without track counts' : 'Insert without length', icon: album ? 'album' as const : 'track' as const, shortcut: 'Shift+Enter' }] : []),
      ...(!album && item.album ? [{ option: 'album' as const, text: both(item.album, albumArtist(item)), detail: 'Insert its album, as an album search', icon: 'album' as const }] : []),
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
    completionIndex = restIndex;
    onchange({ ...value, mode: 'split', query: '', artist, title });
    void tick().then(() => {
      const input = inputOf('title');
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
    if (option === 'musicbrainz') {
      window.open(`https://musicbrainz.org/artist/${item.id}`, '_blank', 'noopener,noreferrer');
      return;
    }
    const inserting = insertCompletion(item, option);
    if (download || commitOnChoose && !option && item.title) void inserting.then(() => tick()).then(ondownload);
  }

  function insertCompletion(item: Schema<'SearchCompletionDto'>, option?: InsertOption): Promise<void> {
    insertOptionsFor = null;
    modeChanged = false;
    if (option === 'artist') {
      chooseCompletionArtist(item);
      return Promise.resolve();
    }
    completions = [];
    listShown = false;
    if (!item.title) {
      chosenText = `${completionKind}\n${item.artist.trim()}`;
      if (value.mode !== 'split') {
        // An artist for a grouped search: the lone query names the artist.
        onchange({ ...value, query: item.artist });
        onartist?.(item);
        return Promise.resolve();
      }
      // The artist field is filled in; the title is next.
      onchange({ ...value, artist: item.artist });
      void tick().then(() => inputOf('title')?.focus());
      return Promise.resolve();
    }
    const credited = option === 'album' ? albumArtist(item) : item.artist;
    const artist = option === 'title' || isVariousArtists(credited) ? '' : credited;
    // A track's album switches to album search, grouped if the track search was.
    const title = option === 'album' && item.album ? item.album : item.title;
    const resultMode = option === 'album' ? searchModeFor('album', isGroupSearchMode(value.resultMode)) : value.resultMode;
    const bounded = option !== 'unbounded';
    chosenText = `${titleKind(resultMode)}\n${[artist.trim(), title.trim()].filter(Boolean).join(' ')}`;
    const next: SearchDraft = { ...draftInMode(editableSearchDraft(withoutInserted(value)), resultMode), mode: 'split', query: '', artist, title };
    inserted = {};
    if (bounded && family(resultMode) === 'track' && item.length) {
      // Rips and releases differ by a second or two from the catalogue's length, and common
      // recordings such as a remaster's by a few more, up to a limit. A length the filter
      // accepts also counts as preferred.
      // TODO: insert the span as a minimum and maximum length once search conditions have them,
      // gated like the album track counts below by options like extract-min-tracks.
      const spread = Math.max(item.length - (item.minLength ?? item.length),
        (item.maxLength ?? item.length) - item.length);
      const lengthTolerance = Math.min(3 + spread, 15);
      const settings = next.searchSettings ?? {};
      next.expectedLength = item.length;
      next.searchSettings = { ...settings, necessaryCond: { ...settings.necessaryCond, lengthTolerance },
        preferredCond: { ...settings.preferredCond, lengthTolerance } };
      inserted = { expectedLength: item.length, lengthTolerance };
    }
    onchange(next);
    void tick().then(() => inputOf('title')?.focus());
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


  function setSimple(query: string): void {
    splitDelimiter = null;
    onchange({ ...editableSearchDraft(value), mode: 'simple', query, artist: '', title: '' });
  }

  function setSplit(artist: string, title: string): void {
    onchange({ ...editableSearchDraft(value), mode: 'split', query: '', artist, title });
  }

  function handleInput(event: Event): void {
    const query = (event.currentTarget as HTMLInputElement).value;
    if (onintercept?.(query, value.query, setSimple)) return;
    if (artistOnly || value.resultMode === 'generic' || (event instanceof InputEvent && event.isComposing)) return setSimple(query);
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
    const typed = inputOf('simple');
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
      const input = inputOf(field);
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
    const divider = bar?.querySelector<HTMLElement>('.search-divider');
    const title = inputOf('title');
    const field = title?.closest<HTMLElement>('.search-field');
    if (!divider || !title || !field) return;
    const rect = divider.getBoundingClientRect();
    const timing = { duration: 160, easing: 'cubic-bezier(.2, .7, .3, 1)' };
    divider.animate([{ transform: `translateX(${from.divider - rect.left - rect.width / 2}px)` }, { transform: 'none' }], timing);
    field.animate([{ transform: `translateX(${from.title - textX(title, '')}px)` }, { transform: 'none' }], timing);
  }


  // Pressing the x would focus the bar and suggest for the text it is about to clear.
  const keepFocus = (event: MouseEvent) => event.preventDefault();

  function clear(): void {
    suppressAutoSplit = false;
    bothFieldsSelected = false;
    setSimple('');
    void tick().then(() => inputOf('simple')?.focus());
  }

  let canMerge = $derived(!(isGroupSearchMode(value.resultMode)
    && !value.artist.trim() && value.title.trim()));

  function merge(): void {
    if (!canMerge) return;
    const combined = mergedSearchQuery(value.artist, value.title, splitDelimiter);
    suppressAutoSplit = true;
    setSimple(combined);
    void tick().then(() => {
      const input = inputOf('simple');
      input?.focus();
      input?.setSelectionRange(combined.length, combined.length);
    });
  }


  function keydown(event: KeyboardEvent): void {
    if (event.isComposing) return;
    // Alt+S splits or merges the fields. The key, not the character: Alt+S types ß on a Mac.
    if (pressed(event, 'splitFields') && value.resultMode !== 'generic' && !artistOnly) {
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
    // The rows still showing answer the previous text, and the resting highlight is on the first
    // of them: Enter waits for the rows of what was typed.
    if (showCompletions && highlightFirst && completionsLoading && event.key === 'Enter' && !event.altKey && !event.metaKey) {
      event.preventDefault();
      return;
    }
    // Ctrl+Enter on a suggestion inserts it and downloads, as it does for typed text. Shift leaves out its track counts or length.
    if (showCompletions && event.key === 'Enter' && (event.ctrlKey || event.shiftKey) && !event.altKey && !event.metaKey
      && completionIndex >= 0 && completionIndex < completions.length) {
      event.preventDefault();
      chooseCompletion(completions[completionIndex]!, event.shiftKey ? 'unbounded' : undefined, event.ctrlKey);
      return;
    }
    if (showCompletions && completions.length > 0 && !event.altKey && !event.ctrlKey && !event.metaKey && !event.shiftKey) {
      // Right opens a row's options only where it has nothing left to do in the text.
      const input = event.currentTarget as HTMLInputElement;
      if (event.key === 'ArrowRight' && completionIndex >= 0 && completionIndex < completions.length
        && input.selectionStart === input.value.length && input.selectionEnd === input.value.length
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
        completionIndex = Math.max(restIndex, Math.min(completionRows - 1, next));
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
    onkeydown?.(event);
  }

  /** Ctrl+A in a fully selected split field selects the other one too, as if they were one field. */
  let bothFieldsSelected = $state(false);

  const allSelected = (input: HTMLInputElement) => input.selectionStart === 0 && input.selectionEnd === input.value.length;

  /** Both fields are selected for as long as the focused one is. */
  function selectionChanged(): void {
    const input = document.activeElement;
    if (bothFieldsSelected && !(input instanceof HTMLInputElement && bar?.contains(input) && allSelected(input))) bothFieldsSelected = false;
  }

  /** The width of a field's text, so the other field can paint it as selected. */
  function textWidth(input: HTMLInputElement): number {
    const context = document.createElement('canvas').getContext('2d');
    if (!context) return input.clientWidth;
    const style = getComputedStyle(input);
    context.font = `${style.fontStyle} ${style.fontWeight} ${style.fontSize} ${style.fontFamily}`;
    return Math.ceil(context.measureText(input.value).width);
  }

  /** Focuses the field, unless focus is already in it; `select` selects all its text, in both split fields. */
  export function focus(select = false): void {
    if (document.activeElement instanceof HTMLInputElement && bar?.contains(document.activeElement)) return;
    const input = inputOf(value.mode === 'split' ? 'title' : 'simple');
    input?.focus();
    if (!select || !input) return;
    input.select();
    const other = value.mode === 'split' ? inputOf('artist') : null;
    if (!other?.value) return;
    bothFieldsSelected = true;
    other.style.setProperty('--selected-text-width', `${textWidth(other)}px`);
  }

  /** Copying or cutting both selected fields takes the whole query, as merging would write it. */
  function copyBothFields(event: ClipboardEvent): void {
    if (!bothFieldsSelected || !event.clipboardData) return;
    event.preventDefault();
    event.clipboardData.setData('text/plain', mergedSearchQuery(value.artist, value.title, splitDelimiter));
    if (event.type === 'cut') clear();
  }

  /** Typing, pasting or deleting, from the keyboard or a menu, edits both selected fields as one. */
  function editBothFields(event: InputEvent): void {
    if (!bothFieldsSelected) return;
    if (event.inputType.startsWith('delete')) {
      event.preventDefault();
      clear();
    } else if ((event.inputType === 'insertText' || event.inputType === 'insertFromPaste') && event.data) {
      const text = event.data;
      event.preventDefault();
      clear();
      // As the browser's own insertion, it reaches the empty bar's input handler and may split it again.
      void tick().then(() => document.execCommand('insertText', false, text));
    } else if (event.inputType === 'insertCompositionText') {
      // A composition cannot move to another input: it goes on in this one.
      bothFieldsSelected = false;
      if (event.target === inputOf('artist')) setSplit(value.artist, '');
      else setSplit('', value.title);
    }
  }

  /** The caret keys leave both selected fields as they would one, from the artist's start to the title's end. */
  function moveFromBothFields(event: KeyboardEvent): boolean {
    const left = event.key === 'ArrowLeft', right = event.key === 'ArrowRight';
    if (event.altKey || !left && !right && event.key !== 'Home' && event.key !== 'End') return false;
    // Only this cannot be shown: a selection of one field and a part of the other.
    if (event.shiftKey && left) return false;
    const wordLeft = left && event.ctrlKey;
    // Ctrl+Left goes on from the end, by the browser's own idea of a word.
    if (!wordLeft) event.preventDefault();
    // The selection already reaches the end.
    if (event.shiftKey && event.key !== 'Home') return true;
    const toStart = event.key === 'Home' || left && !wordLeft;
    const target = inputOf(toStart ? 'artist' : 'title');
    const at = toStart ? 0 : target?.value.length ?? 0;
    bothFieldsSelected = false;
    target?.focus();
    target?.setSelectionRange(at, at);
    return true;
  }

  function splitKeydown(event: KeyboardEvent, field: 'artist' | 'title'): void {
    if (event.isComposing) return;
    const input = event.currentTarget as HTMLInputElement;
    const other = inputOf(field === 'artist' ? 'title' : 'artist');
    // An empty field counts as fully selected, so Ctrl+A goes straight to the other one.
    if (pressed(event, 'selectBothFields') && (input.value || other?.value) && allSelected(input)) {
      event.preventDefault();
      bothFieldsSelected = true;
      other?.style.setProperty('--selected-text-width', `${textWidth(other)}px`);
      return;
    }
    if (bothFieldsSelected) {
      if (moveFromBothFields(event)) return;
      // An empty field has nothing to delete itself. Shift+Delete cuts.
      if (event.key === 'Backspace' || event.key === 'Delete' && !event.shiftKey) {
        event.preventDefault();
        clear();
        return;
      }
    }
    if (event.key === 'Backspace' && !value[field]) {
      event.preventDefault();
      merge();
      return;
    }
    const both = bothFieldsSelected;
    keydown(event);
    if (both && value.mode === 'simple') {
      // The key merged the fields or changed to a mode with one: their text stays selected in it.
      bothFieldsSelected = false;
      void tick().then(() => inputOf('simple')?.select());
    }
  }

</script>

<svelte:document onselectionchange={selectionChanged} />

      <!-- svelte-ignore a11y_no_static_element_interactions -->
      <div bind:this={bar} class="field-group search-bar" class:has-mode-picker={picker} class:compact class:simple={value.mode === 'simple'} class:split={value.mode === 'split'}
        class:both-fields-selected={bothFieldsSelected && value.mode === 'split'}
        oncopy={copyBothFields} oncut={copyBothFields} onbeforeinput={editBothFields}
        onpointerdown={(event) => { if (event.button !== 2) bothFieldsSelected = false; }}
        onfocusout={(event) => { /* Not when the window loses focus. */ if (document.activeElement !== event.target) bothFieldsSelected = false; }}
        oninput={() => { chosenText = ''; modeChanged = false; bothFieldsSelected = false; }}
        onfocusin={(event) => { const focused = (event.target as HTMLElement).id; if (focused === `${id}-artist` || focused === `${id}-title`) splitField = focused === `${id}-artist` ? 'artist' : 'title'; }}>
        {#if value.mode === 'simple'}
          <input id={`${id}-simple`} value={value.query} disabled={busy} {placeholder} autocomplete="off" spellcheck="false" aria-label={placeholder.replace('…', '')} oninput={handleInput} onkeydown={keydown} />
          {#if value.query || oncancel}
            <button type="button" class="search-clear-button" aria-label={oncancel ? 'Cancel' : 'Clear search'} title={oncancel ? 'Cancel' : 'Clear search'} onmousedown={keepFocus} onclick={oncancel ?? clear}><Icon name="x" /></button>
          {:else if shortcut}
            <span class="search-shortcut" aria-hidden="true">/</span>
          {/if}
          {#if value.resultMode !== 'generic' && !artistOnly}<button type="button" class="search-mode-button" aria-label="split" title="Split search fields (Alt+S)" onclick={() => splitQuery(value.query, undefined, true)}><Icon name="search-split" /></button>{/if}
        {:else}
          <label class="search-field"><span>artist</span><input id={`${id}-artist`} value={value.artist} placeholder="artist…" autocomplete="off" spellcheck="false" oninput={(event) => { const text = (event.currentTarget as HTMLInputElement).value; if (!onintercept?.(text, value.artist, artist => setSplit(artist, value.title))) setSplit(text, value.title); }} onkeydown={(event) => splitKeydown(event, 'artist')} /></label>
          <span class="search-divider" aria-hidden="true"></span>
          <label class="search-field"><span>{family(value.resultMode) === 'album' ? 'album' : 'track'}</span><input id={`${id}-title`} value={value.title} placeholder={family(value.resultMode) === 'album' ? 'album…' : 'track…'} autocomplete="off" spellcheck="false" oninput={(event) => { const text = (event.currentTarget as HTMLInputElement).value; if (!onintercept?.(text, value.title, title => setSplit(value.artist, title))) setSplit(value.artist, text); }} onkeydown={(event) => splitKeydown(event, 'title')} /></label>
          <!-- Always laid out, so the fields keep their width when it appears. -->
          <button type="button" class="search-clear-button" aria-label={oncancel ? 'Cancel' : 'Clear search'} title={oncancel ? 'Cancel' : 'Clear search'} disabled={!oncancel && !value.artist && !value.title} onmousedown={keepFocus} onclick={oncancel ?? clear}><Icon name="x" /></button>
          <button type="button" class="search-mode-button" aria-label="merge"
            disabled={!canMerge}
            title={canMerge ? 'Merge search fields (Alt+S)' : 'Enter an artist to merge these fields'} onclick={merge}><Icon name="search-merge" /></button>
        {/if}
      </div>
<!-- Positioned by the nearest positioned ancestor, which sets how wide the list is. -->
  {#if showCompletions}
    <ul bind:this={completionList} use:float={floating} class="popover-panel form search-completions" class:refreshing={completionsLoading} role="listbox"
      aria-label="Suggestions" aria-busy={completionsLoading} data-testid="search-completions">
      {#if insertOptionsFor != null && completions[insertOptionsFor]}
        {@const item = completions[insertOptionsFor]!}
        <li class="search-completion-back">
          <button type="button" tabindex="-1" class="menu-item" data-action="search-completion-options-back" title="Back (←)"
            onpointerdown={(event) => event.preventDefault()} onclick={closeInsertOptions}><Icon name="arrow-left" /><span>{item.title || item.artist}</span></button>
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
        <!-- Where Enter always takes a row, it takes the one the pointer is on. Elsewhere Enter
             without the arrows searches the typed text, wherever the pointer rests. -->
        <li role="option" aria-selected={index === completionIndex}
          onpointermove={() => { if (highlightFirst && completionIndex !== index) { pointed = true; completionIndex = index; } }}>
          <button type="button" tabindex="-1" class="menu-item search-completion" class:active={index === completionIndex}
            onpointerdown={(event) => event.preventDefault()} onclick={() => chooseCompletion(item)}>
            {#if completionCovers}
              <span class="search-completion-picture" class:artist={!item.title}>
                <Icon name={!item.title ? 'user' : completionKind === 'Album' ? 'album' : 'track'} />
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
          {#if insertOptions(item).length}
            <button type="button" tabindex="-1" class="search-completion-options-button" aria-label="Options" title="Options (→)"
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
