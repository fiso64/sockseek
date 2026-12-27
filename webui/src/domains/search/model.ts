import type { JobDraft, Schema, SearchViewRequest } from '../../api/types';
import { modeHasField, settingsInMode } from './config-schema';

export type SearchInputMode = 'simple' | 'split';
export type SearchModeFamily = 'generic' | 'track' | 'album';

const searchModes = {
  'generic': {
    label: 'File Search', family: 'generic', kind: 'GenericDirectories',
    description: 'Standard Soulseek file search.',
  },
  'track': {
    label: 'Track Search', family: 'track', kind: 'Files',
    description: 'Shows results as tracks. Uses music-oriented default filters and ranking.',
  },
  'album': {
    label: 'Album Search', family: 'album', kind: 'AlbumDirectories',
    description: 'Shows results as albums. Uses music-oriented default filters and ranking.',
  },
  'song-groups': { label: 'Song Groups', family: 'track', kind: 'TrackGroups' },
  'album-groups': { label: 'Album Groups', family: 'album', kind: 'AlbumGroups' },
} as const satisfies Record<string, {
  label: string; family: SearchModeFamily; kind: Schema<'SearchViewProjectionKind'>; description?: string;
}>;

export type SearchResultMode = keyof typeof searchModes;

export const searchModeOptions = (Object.keys(searchModes) as SearchResultMode[]).map(value => ({
  ...searchModes[value], value,
}));

/** What the picker offers: a family is also the name of its ungrouped mode. */
export const searchFamilyOptions = (['generic', 'track', 'album'] as const).map(value => ({
  ...searchModes[value], value,
}));

export const groupCopiesLabel = 'Group copies';

export function searchModeFor(family: SearchModeFamily, group: boolean): SearchResultMode {
  if (!group || family === 'generic') return family;
  return family === 'track' ? 'song-groups' : 'album-groups';
}

export function modeForProjection(kind: Schema<'SearchViewProjectionKind'>): SearchResultMode {
  const option = searchModeOptions.find(option => option.kind === kind);
  if (!option) throw new Error(`Unknown search projection ${kind}`);
  return option.value;
}

export function parseSearchResultMode(value: string | null): SearchResultMode | null {
  return searchModeOptions.find(option => option.value === value)?.value ?? null;
}

export function directoryTotals(directory: Pick<Schema<'SearchViewDirectoryDto'>,
  'retrievedFileCount' | 'retrievedBytes' | 'publicMatchingFileCount' | 'lockedMatchingFileCount' | 'publicMatchingBytes' | 'lockedMatchingBytes'>): { fileCount: number; bytes: number } {
  return {
    fileCount: directory.retrievedFileCount == null
      ? Number(directory.publicMatchingFileCount) + Number(directory.lockedMatchingFileCount)
      : Number(directory.retrievedFileCount),
    bytes: directory.retrievedBytes == null
      ? Number(directory.publicMatchingBytes) + Number(directory.lockedMatchingBytes)
      : Number(directory.retrievedBytes),
  };
}

export function searchModeFamily(mode: SearchResultMode): SearchModeFamily {
  return searchModes[mode].family;
}

export function isGroupSearchMode(mode: SearchResultMode): boolean {
  return mode === 'song-groups' || mode === 'album-groups';
}

export function searchJobDraft(draft: SearchDraft): JobDraft {
  if (draft.resultMode === 'generic') return { kind: 'Search', queryText: networkQuery(draft) };
  if (searchModeFamily(draft.resultMode) === 'track') return { kind: 'TrackSearch', songQuery: songQuery(draft), groupResults: isGroupSearchMode(draft.resultMode) };
  return { kind: 'AlbumSearch', albumQuery: albumQuery(draft), groupResults: isGroupSearchMode(draft.resultMode) };
}

export interface SearchDraft {
  mode: SearchInputMode;
  resultMode: SearchResultMode;
  query: string;
  artist: string;
  title: string;
  profileNames?: string[];
  searchSettings?: Schema<'SearchSettingsPatchDto'>;
  expectedLength?: number;
  albumContext?: string;
  sourceUri?: string;
  artistMaybeWrong?: boolean;
  albumSearchHint?: string;
}

export function searchSubmissionOptions({ profileNames, searchSettings }: SearchDraft): Schema<'SubmissionOptionsDto'> | undefined {
  if (!profileNames?.length && !searchSettings) return undefined;
  return { profileNames, downloadSettings: searchSettings ? { search: searchSettings } : undefined };
}

export const emptySearchDraft: SearchDraft = {
  mode: 'simple',
  resultMode: 'album',
  query: '',
  artist: '',
  title: '',
};

/** A search for what a download job looked for, under the conditions it searched with. */
export function searchDraftFromJob({ songQuery: song, albumQuery: album, searchSettings }: Schema<'JobSearchDraftDto'>): SearchDraft {
  const query = album ?? song;
  return {
    mode: 'split', resultMode: album ? 'album' : 'track', query: '',
    artist: query?.artist ?? '', title: (album ? album.album : song?.title) ?? '',
    searchSettings,
    expectedLength: song?.length == null ? undefined : Number(song.length),
    albumContext: song?.album ?? undefined, albumSearchHint: album?.searchHint ?? undefined,
    sourceUri: query?.uri ?? undefined, artistMaybeWrong: query?.artistMaybeWrong || undefined,
  };
}

/**
 * The draft in another result mode, with the conditions both have: one the new mode does not show would apply unseen.
 * Across the generic/music boundary all conditions start afresh and a split query merges.
 */
export function draftInMode(draft: SearchDraft, resultMode: SearchResultMode): SearchDraft {
  const crossingGeneric = resultMode === 'generic' || draft.resultMode === 'generic';
  const base = searchModeFamily(resultMode) === searchModeFamily(draft.resultMode) ? { ...draft } : editableSearchDraft(draft);
  base.searchSettings = crossingGeneric || !draft.searchSettings ? undefined : settingsInMode(draft.searchSettings, resultMode);
  if (crossingGeneric || !modeHasField(resultMode, 'expectedLength')) base.expectedLength = undefined;
  if (resultMode === 'generic' && draft.mode === 'split') {
    return { ...base, mode: 'simple', resultMode, query: [draft.artist.trim(), draft.title.trim()].filter(Boolean).join(' '), artist: '', title: '' };
  }
  return { ...base, resultMode };
}

/** Retained query metadata belongs to the original input, not a newly edited search. */
export function editableSearchDraft(draft: SearchDraft): SearchDraft {
  const { albumSearchHint, albumContext, sourceUri, artistMaybeWrong, ...editable } = draft;
  return editable;
}

export function networkQuery(draft: SearchDraft): string {
  return draft.mode === 'split'
    ? [draft.artist.trim(), draft.title.trim()].filter(Boolean).join(' ')
    : draft.query.trim();
}

// By what the search collected. A track search found single files, but its folders can still be
// loaded or downloaded whole; grouping them would take folders with one known track for the same
// album. An album search has nothing to show as tracks that its folders don't already.
const viewModes: Record<SearchModeFamily, readonly SearchResultMode[]> = {
  generic: ['track', 'album', 'song-groups', 'album-groups', 'generic'],
  track: ['track', 'album', 'song-groups', 'generic'],
  album: ['album', 'album-groups', 'generic'],
};

/** The other modes worth showing a search in, which was started in `searchMode`. */
export function alternativeViewModes(mode: SearchResultMode, searchMode: SearchResultMode): SearchResultMode[] {
  return viewModes[searchModeFamily(searchMode)].filter(value => value !== mode);
}

/**
 * What a view asked for in one mode, for showing its search in another. The order starts over, since each mode has
 * its own; the query goes along only to the grouped or ungrouped form of the same mode, where its fields mean the same.
 */
export function refinementInMode(request: SearchViewRequest, from: SearchResultMode, to: SearchResultMode): Omit<SearchViewRequest, 'kind'> {
  const { kind: _kind, sortOrder: _sortOrder, songQuery, albumQuery, ...kept } = request;
  return searchModeFamily(from) === searchModeFamily(to) ? { ...kept, songQuery, albumQuery } : kept;
}

export function searchModeLabel(mode: SearchResultMode): string {
  return searchModes[mode].label;
}

export function searchViewKind(mode: SearchResultMode): Schema<'SearchViewProjectionKind'> {
  return searchModes[mode].kind;
}

/** The daemon's `web-default-sort` setting, as served in the page. */
export const configuredDefaultSort = (): string | undefined => globalThis.document?.documentElement.dataset.searchSort;

/** The daemon's `web-default-sort` for a new view, unless the view's mode lacks that sort. */
export function defaultSortOrder(kind: Schema<'SearchViewProjectionKind'> | null | undefined,
  configured = configuredDefaultSort()): Schema<'SearchViewSortOrder'> | undefined {
  if (configured === 'upload-speed' && (kind === 'Files' || kind === 'GenericDirectories' || kind === 'AlbumDirectories')) return 'UploadSpeed';
  if (configured === 'queue-depth' && (kind === 'Files' || kind === 'AlbumDirectories')) return 'QueueDepth';
  return undefined;
}

export function searchDelimiter(input: string): { index: number; length: number } | null {
  return [' — ', ' – ', ' - '].map(value => ({ index: input.indexOf(value), length: value.length }))
    .filter(item => item.index >= 0).sort((a, b) => a.index - b.index)[0] ?? null;
}

/** The split fields as one query, with the delimiter typed to split them, if any, back in place. */
export function mergedSearchQuery(artist: string, title: string, delimiter: string | null): string {
  return artist && (title || delimiter) ? `${artist}${delimiter ?? ' - '}${title}` : artist || title;
}

// Merging two group fields keeps their meaning when submitted again.
function groupInput(query: string): { artist: string | null; title: string | null } {
  const delimiter = searchDelimiter(query);
  return delimiter
    ? { artist: query.slice(0, delimiter.index).trim() || null, title: query.slice(delimiter.index + delimiter.length).trim() || null }
    : { artist: query.trim() || null, title: null };
}

export function songQuery(draft: SearchDraft): Schema<'SongQueryDto'> {
  if (draft.mode === 'split') {
    return {
      artist: draft.artist.trim() || null,
      title: draft.title.trim() || null,
      album: draft.albumContext ?? null,
      uri: draft.sourceUri ?? null,
      length: draft.expectedLength ?? null,
      artistMaybeWrong: draft.artistMaybeWrong ?? false,
    };
  }
  const group = draft.resultMode === 'song-groups' ? groupInput(draft.query) : null;
  return {
    artist: group?.artist ?? null,
    title: group ? group.title : draft.query.trim() || null,
    album: draft.albumContext ?? null,
    uri: draft.sourceUri ?? null,
    length: draft.expectedLength ?? null,
    artistMaybeWrong: draft.artistMaybeWrong ?? false,
  };
}

export function albumQuery(draft: SearchDraft): Schema<'AlbumQueryDto'> {
  if (draft.mode === 'split') {
    return {
      artist: draft.artist.trim() || null,
      album: draft.title.trim() || null,
      searchHint: draft.albumSearchHint ?? null,
      uri: draft.sourceUri ?? null,
      artistMaybeWrong: draft.artistMaybeWrong ?? false,
    };
  }
  const group = draft.resultMode === 'album-groups' ? groupInput(draft.query) : null;
  return {
    artist: group?.artist ?? null,
    album: group ? group.title : draft.query.trim() || null,
    searchHint: draft.albumSearchHint ?? null,
    uri: draft.sourceUri ?? null,
    artistMaybeWrong: draft.artistMaybeWrong ?? false,
  };
}
