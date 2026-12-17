import { describe, expect, it } from 'vitest';
import { applyProfileInput, profileInputDefaults, buildJobPreviewRequest, buildJobSettingsRequest, createNewJobDraft, newJobStartFromSearch } from '../src/domains/jobs/submission';
import type { SearchDraft } from '../src/domains/search/model';

describe('New Job submission', () => {
  it('applies the latest selected input and type independently to the submitted job', () => {
    const profile = { isAutoProfile: false, hasDownloadSettings: true, hasEngineSettings: false, hasInputSettings: true };
    const catalog = [
      { ...profile, name: 'collection', input: '/old.txt', inputType: 'List' },
      { ...profile, name: 'source', input: '/new.csv', detectedInputType: 'CSV' },
      { ...profile, name: 'format', inputType: 'CSV' },
    ];
    const job = (names: string[]) => {
      const { input, resolvedType } = profileInputDefaults(names, catalog);
      return buildJobPreviewRequest(applyProfileInput(createNewJobDraft(), input?.input ?? undefined, resolvedType)!).job;
    };
    expect(job(['collection', 'format', 'source'])).toEqual({ kind: 'Extract', input: '/new.csv', inputType: 'csv' });
    expect(job(['source', 'format', 'collection'])).toEqual({ kind: 'Extract', input: '/old.txt', inputType: 'list' });
    expect(job(['source'])).toEqual({ kind: 'Extract', input: '/new.csv', inputType: 'csv' });
  });

  it('preserves song metadata and passes settings to the daemon unchanged', () => {
    const draft = { ...createNewJobDraft(), artist: 'Artist', title: 'Track', album: 'Album' };
    const request = buildJobPreviewRequest(draft);
    expect(request.job).toEqual({ kind: 'Song', songQuery: { artist: 'Artist', title: 'Track', album: 'Album', uri: null, length: null, artistMaybeWrong: false } });
    expect(request.options).toBeUndefined();
  });

  it('uses daemon Spotify collection inputs', () => {
    const draft = { ...createNewJobDraft(), choice: 'spotify' as const, spotifyInput: 'albums' as const };
    expect(buildJobPreviewRequest(draft).job).toEqual({ kind: 'Extract', input: 'spotify-albums', inputType: 'spotify' });
    expect(buildJobPreviewRequest({ ...createNewJobDraft(), choice: 'soundcloud', source: 'https://soundcloud.com/artist/sets/list' }).job)
      .toEqual({ kind: 'Extract', input: 'https://soundcloud.com/artist/sets/list', inputType: 'soundcloud' });
  });

  it('requires a real uploaded artifact instead of treating the browser filename as a server path', () => {
    const draft = { ...createNewJobDraft(), choice: 'csv' as const, source: 'private.csv' };
    expect(() => buildJobPreviewRequest(draft)).toThrow();
    expect(buildJobPreviewRequest({ ...draft, artifactId: 'uploaded-artifact' }).job).toEqual({ kind: 'Extract', input: '', inputType: 'csv', artifactId: 'uploaded-artifact' });
    expect(buildJobSettingsRequest(draft).job).toEqual({ kind: 'Extract', input: '', inputType: 'csv', artifactId: undefined });
  });
  it.each(['csv', 'list'] as const)('uses an explicit daemon path for %s without uploading', (choice) => {
    const draft = { ...createNewJobDraft(), choice, fileInput: 'path' as const,
      source: '/srv/music inputs/wishlist.txt', artifactId: 'unused-upload' };
    const job = { kind: 'Extract', input: draft.source, inputType: choice };
    expect(buildJobPreviewRequest(draft).job).toEqual(job);
    expect(buildJobSettingsRequest(draft).job).toEqual(job);
    expect(() => buildJobPreviewRequest({ ...draft, source: '  ' })).toThrow();
  });

  it('opens a grouped search for an artist alone as the artist only when artists can be chosen', () => {
    const search = (resultMode: SearchDraft['resultMode'], query: string): SearchDraft => ({ mode: 'simple', resultMode, query, artist: '', title: '' });
    const albums = newJobStartFromSearch(search('album-groups', 'Nirvana'), true);
    expect(albums.draft).toMatchObject({ choice: 'artist', artist: 'Nirvana' });
    expect(albums.settings?.extraction).toBeUndefined();
    const songs = newJobStartFromSearch(search('song-groups', 'Nirvana'), true);
    expect(songs.draft).toMatchObject({ choice: 'artist', artist: 'Nirvana' });
    expect(songs.settings?.extraction).toEqual({ requestedMode: 'Song' });

    expect(newJobStartFromSearch(search('album-groups', 'Nirvana')).draft).toMatchObject({ choice: 'album', album: 'Nirvana' });
    expect(newJobStartFromSearch(search('song-groups', 'Nirvana'), false).draft).toMatchObject({ choice: 'song', title: 'Nirvana' });
    expect(newJobStartFromSearch(search('song-groups', 'Nirvana - Lithium'), true).draft.choice).toBe('song');
    expect(newJobStartFromSearch(search('album-groups', 'Nirvana - Nevermind'), true).draft.choice).toBe('album');
  });

});
