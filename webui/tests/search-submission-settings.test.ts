import { jobSummary } from './job-fixture';
import { expect, it, vi } from 'vitest';
import { DaemonApiClient } from '../src/api/client';
import { DaemonHttpClient } from '../src/api/http';
import { albumQuery, alternativeViewModes, defaultSortOrder, draftInMode, mergedSearchQuery, editableSearchDraft, emptySearchDraft, parseSearchResultMode, searchJobDraft, songQuery, type SearchDraft, type SearchResultMode } from '../src/domains/search/model';
import { showsSearchResults } from '../src/domains/jobs/presentation';

it.each([
  ['Song', 'track', 'Files'], ['Album', 'album', 'AlbumDirectories'],
  ['SongGroups', 'song-groups', 'TrackGroups'], ['AlbumGroups', 'album-groups', 'AlbumGroups'],
] as const)('opens CLI print-only %s jobs as results with their structured query', async (kind, mode, projection) => {
  const http = new DaemonHttpClient();
  const summary = jobSummary({ jobId: 'job', display: { kind, runMode: 'SearchOnly' } });
  const query = { artist: 'Artist', title: 'Track', album: 'Album', length: 180 };
  vi.spyOn(http, 'get').mockResolvedValue({ summary, payload: { kind, query } });
  const post = vi.spyOn(http, 'post').mockResolvedValue({ kind: projection });
  expect(showsSearchResults(summary)).toBe(true);
  expect(showsSearchResults(jobSummary({ display: { runMode: 'Download' } }, summary))).toBe(false);
  expect(showsSearchResults(jobSummary({ display: { runMode: 'PlanOnly' } }, summary))).toBe(false);
  const opened = await new DaemonApiClient(http).openSearchJob(summary);
  expect(post).toHaveBeenCalledWith('/jobs/job/search-views', { kind: projection }, undefined);
  expect(opened.draft).toMatchObject({ resultMode: mode, artist: 'Artist', title: mode.includes('album') ? 'Album' : 'Track' });
  expect(showsSearchResults(jobSummary({ display: { kind: 'Search' } }))).toBe(true);
  expect(showsSearchResults(jobSummary({ display: { kind: 'Extract', runMode: 'SearchOnly' } }))).toBe(false);
});

it('merges split fields back with the delimiter that split them', () => {
  expect(mergedSearchQuery('Artist', '', ' - ')).toBe('Artist - ');
  expect(mergedSearchQuery('Artist', 'Track', ' — ')).toBe('Artist — Track');
  expect(mergedSearchQuery('Artist', 'Track', null)).toBe('Artist - Track');
  expect(mergedSearchQuery('Artist', '', null)).toBe('Artist');
  expect(mergedSearchQuery('', 'Track', ' - ')).toBe('Track');
});

it('reads only known result modes', () => {
  expect(parseSearchResultMode('song-groups')).toBe('song-groups');
  expect(parseSearchResultMode('album-groups')).toBe('album-groups');
  expect(parseSearchResultMode('unknown')).toBeNull();
});

it('offers a search the modes its results suit, and always the way back', () => {
  expect(alternativeViewModes('track', 'track')).toEqual(['album', 'song-groups', 'generic']);
  expect(alternativeViewModes('album', 'track')).toEqual(['track', 'song-groups', 'generic']);
  expect(alternativeViewModes('album', 'album')).toEqual(['album-groups', 'generic']);
  expect(alternativeViewModes('album', 'generic')).toContain('generic');
});

it('restores album context and search hints independently on reopening', async () => {
  const http = new DaemonHttpClient();
  vi.spyOn(http, 'post').mockResolvedValue({ kind: 'AlbumDirectories' });
  const query = { artist: 'Artist', album: 'Album', searchHint: 'edition 2026', uri: 'source:album', artistMaybeWrong: true };
  vi.spyOn(http, 'get').mockResolvedValue({ summary: jobSummary({ jobId: 'job' }), payload: { kind: 'Search', albumQuery: query } });
  const opened = await new DaemonApiClient(http).openSearchJob(jobSummary({ jobId: 'job' }));
  expect(opened.draft.mode).toBe('split');
  expect(albumQuery(opened.draft)).toEqual(query);
  const edited = { ...editableSearchDraft(opened.draft), artist: 'New artist', title: '' };
  expect(albumQuery(edited)).toEqual({ artist: 'New artist', album: null, searchHint: null, uri: null, artistMaybeWrong: false });
  expect(albumQuery(opened.draft)).toEqual(query);
});


it.each<SearchResultMode>(['album'])(
  'submits unsplit %s input as an album and restores it when reopened', async (resultMode) => {
    const http = new DaemonHttpClient();
    const post = vi.spyOn(http, 'post').mockResolvedValueOnce(jobSummary({ jobId: 'job' }))
      .mockResolvedValueOnce({ viewId: 'view' })
      .mockResolvedValueOnce({ kind: resultMode === 'album' ? 'AlbumDirectories' : 'AlbumGroups' });
    const client = new DaemonApiClient(http);
    await client.submitSearch({ ...emptySearchDraft, mode: 'simple', resultMode, query: '  Mint Jams  ' });
    const expected = { artist: null, album: 'Mint Jams', searchHint: null };
    expect(post.mock.calls[0]?.[1]).toMatchObject({ job: { albumQuery: expected } });
    expect(post.mock.calls[1]?.[1]).toMatchObject({ albumQuery: expected });
    vi.spyOn(http, 'get').mockResolvedValue({
      summary: jobSummary({ jobId: 'job', display: { searchDefaultProjection: 'Album', searchGroupResults: resultMode === 'album-groups' } }),
      payload: { kind: 'Search', albumQuery: expected },
    });
    const opened = await client.openSearchJob(jobSummary({ jobId: 'job' }));
    expect(opened.draft).toMatchObject({ mode: 'simple', query: 'Mint Jams', resultMode });
    expect(albumQuery(opened.draft)).toMatchObject(expected);
  },
);

it.each<SearchResultMode>(['song-groups', 'album-groups'])(
  'submits unsplit %s as an artist and restores it on reopen', async resultMode => {
    const http = new DaemonHttpClient();
    const kind = resultMode === 'song-groups' ? 'TrackGroups' : 'AlbumGroups';
    const field = resultMode === 'song-groups' ? 'songQuery' : 'albumQuery';
    const post = vi.spyOn(http, 'post').mockResolvedValueOnce(jobSummary({ jobId: 'job' }))
      .mockResolvedValueOnce({ viewId: 'view' }).mockResolvedValueOnce({ kind });
    const client = new DaemonApiClient(http);
    const draft = { ...emptySearchDraft, resultMode, query: '  Casiopea  ' };
    expect(searchJobDraft(draft)).toMatchObject({ groupResults: true });
    await client.submitSearch(draft);
    const query = resultMode === 'song-groups' ? { artist: 'Casiopea', title: null } : { artist: 'Casiopea', album: null, searchHint: null };
    expect(post.mock.calls[0]?.[1]).toMatchObject({ job: { [field]: query } });
    expect(post.mock.calls[1]?.[1]).toMatchObject({ [field]: query });
    vi.spyOn(http, 'get').mockResolvedValue({
      summary: jobSummary({ jobId: 'job', display: {
        searchDefaultProjection: resultMode === 'song-groups' ? 'Track' : 'Album', searchGroupResults: true } }),
      payload: { kind: 'Search', [field]: query },
    });
    const opened = await client.openSearchJob(jobSummary({ jobId: 'job' }));
    expect(opened.draft).toMatchObject({ mode: 'simple', query: 'Casiopea', resultMode });
    const merged = { ...opened.draft, query: 'Casiopea - Take Me' };
    expect(resultMode === 'song-groups' ? songQuery(merged) : albumQuery(merged))
      .toMatchObject(resultMode === 'song-groups' ? { artist: 'Casiopea', title: 'Take Me' } : { artist: 'Casiopea', album: 'Take Me' });
  },
);

it('keeps expected length in the song query for both input layouts', () => {
  const draft = { ...emptySearchDraft, query: 'Track', expectedLength: 180 };
  expect(songQuery(draft).length).toBe(180);
  expect(songQuery({ ...draft, mode: 'split', title: 'Track', artist: 'Artist' }).length).toBe(180);
  expect(songQuery(emptySearchDraft).length).toBeNull();
});

it('restores structured track fields from retained detail instead of parsing display text', async () => {
  const http = new DaemonHttpClient();
  vi.spyOn(http, 'post').mockResolvedValue({ kind: 'Files' });
  vi.spyOn(http, 'get').mockResolvedValue({ summary: jobSummary({ jobId: 'job' }), payload: {
    kind: 'Search', songQuery: { artist: 'Artist — Name', title: 'Track', length: 180,
      album: 'Album context', uri: 'source:track', artistMaybeWrong: true },
  } });
  const opened = await new DaemonApiClient(http).openSearchJob(jobSummary({ jobId: 'job', display: { queryText: 'Not structured metadata' } }));
  expect(opened.draft).toMatchObject({ mode: 'split', artist: 'Artist — Name', title: 'Track', expectedLength: 180 });
  expect(songQuery(opened.draft)).toMatchObject({ artist: 'Artist — Name', title: 'Track', length: 180,
    album: 'Album context', uri: 'source:track', artistMaybeWrong: true });
  expect(songQuery({ ...editableSearchDraft(opened.draft), title: 'New track' })).toMatchObject({
    title: 'New track', length: 180, album: null, uri: null, artistMaybeWrong: false,
  });
});

it('reopens a retained search in the requested result mode, else its own', async () => {
  const http = new DaemonHttpClient();
  const post = vi.spyOn(http, 'post')
    .mockResolvedValueOnce({ kind: 'AlbumGroups' })
    .mockResolvedValueOnce({ kind: 'Files' });
  vi.spyOn(http, 'get').mockResolvedValue({
    summary: jobSummary({ jobId: 'job', display: { kind: 'Search', searchDefaultProjection: 'Track', searchGroupResults: false } }),
    payload: { kind: 'Search', includeFullResults: true,
      songQuery: { title: 'Track', artistMaybeWrong: false } },
  });
  const client = new DaemonApiClient(http);
  // Any mode may show any search (a Track search as album groups here).
  await client.openSearchJob(jobSummary({ jobId: 'job' }), undefined, undefined, 'album-groups');
  await client.openSearchJob(jobSummary({ jobId: 'job' }), undefined, undefined, null);
  expect(post.mock.calls[0]?.[1]).toEqual({ kind: 'AlbumGroups' });
  expect(post.mock.calls[1]?.[1]).toEqual({ kind: 'Files' });
});

it('sorts new views by the configured default only where their mode offers that sort', () => {
  expect(defaultSortOrder('AlbumDirectories', 'upload-speed')).toBe('UploadSpeed');
  expect(defaultSortOrder('GenericDirectories', 'upload-speed')).toBe('UploadSpeed');
  expect(defaultSortOrder('Files', 'queue-depth')).toBe('QueueDepth');
  expect(defaultSortOrder('GenericDirectories', 'queue-depth')).toBeUndefined();
  expect(defaultSortOrder('AlbumGroups', 'upload-speed')).toBeUndefined();
  expect(defaultSortOrder('Files', 'relevance')).toBeUndefined();
});

it('retains the submitted settings when the caller edits its draft during submission', async () => {
  const http = new DaemonHttpClient();
  let accept!: (value: { jobId: string }) => void;
  vi.spyOn(http, 'post').mockImplementationOnce(() => new Promise((resolve) => { accept = resolve; }))
    .mockResolvedValueOnce({ viewId: 'view' });
  const draft = new Proxy({ ...emptySearchDraft, query: 'Original', searchSettings: { searchTimeout: 1234 } }, {});
  const pending = new DaemonApiClient(http).submitSearch(draft);
  draft.query = 'Edited';
  draft.searchSettings.searchTimeout = 4321;
  accept(jobSummary({ jobId: 'job' }));
  const submitted = await pending;
  expect(submitted.draft.query).toBe('Original');
  expect(submitted.draft.searchSettings?.searchTimeout).toBe(1234);
});

it.each<SearchResultMode>(['generic', 'track', 'album', 'song-groups', 'album-groups'])(
  'passes canonical search overrides on %s submissions', async (resultMode) => {
    const http = new DaemonHttpClient();
    const post = vi.spyOn(http, 'post').mockResolvedValueOnce(jobSummary({ jobId: 'job' })).mockResolvedValueOnce({ viewId: 'view' });
    const searchSettings = { searchTimeout: 1234, necessaryCond: { strictTitle: true } };
    await new DaemonApiClient(http).submitSearch({ ...emptySearchDraft, query: 'Track', resultMode, searchSettings });
    expect(post.mock.calls[0]?.[1]).toMatchObject({ options: { downloadSettings: { search: searchSettings } } });
    for (const [, body] of post.mock.calls) expect(body).not.toHaveProperty('includeFullResults');
  },
);

it('takes only the conditions that both modes have along to another mode', () => {
  const both = { searchTimeout: 1234, necessaryCond: { formats: { replace: ['flac'] }, minBitrate: 320, clearMaxBitrate: true, strictArtist: true, acceptMissingProps: false },
    preferredCond: { formats: { replace: ['flac'] }, minBitrate: 320, excludeLocked: true } };
  const album = { ...both, strictAlbumQuality: true, preferCommonTrackCount: true,
    necessaryCond: { ...both.necessaryCond, strictAlbum: true }, preferredCond: { ...both.preferredCond, strictAlbum: true },
    necessaryFolderCond: { minTrackCount: 12, clearMaxTrackCount: true, requiredTrackTitles: { replace: ['Intro'] } } };
  const track = { ...both, necessaryCond: { ...both.necessaryCond, strictTitle: true, lengthTolerance: 3, acceptNoLength: false },
    preferredCond: { ...both.preferredCond, strictTitle: true, lengthTolerance: 3 } };
  const switched = (from: SearchResultMode, searchSettings: SearchDraft['searchSettings'], to: SearchResultMode) =>
    draftInMode({ ...emptySearchDraft, resultMode: from, expectedLength: 200, searchSettings }, to);

  expect(switched('album', album, 'track').searchSettings).toEqual(both);
  expect(switched('track', track, 'album')).toMatchObject({ searchSettings: both, expectedLength: undefined });
  expect(switched('track', track, 'album').searchSettings).toEqual(both);
  // Grouping only adds conditions of its own.
  expect(switched('album-groups', { ...album, minGroupShares: 5, groupLengthTol: 2 }, 'album').searchSettings).toEqual(album);
  expect(switched('track', track, 'song-groups')).toMatchObject({ searchSettings: track, expectedLength: 200 });
  // Nothing left is the same as nothing set.
  expect(switched('album', { necessaryFolderCond: { minTrackCount: 12 } }, 'track').searchSettings).toBeUndefined();
});
