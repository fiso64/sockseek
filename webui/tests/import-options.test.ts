import { expect, it } from 'vitest';
import { buildArtistReleasesPatch, buildImportPatch, changedImportOptions, givesOtherItems, givesOtherReleases, isLastFormat, withReleaseType, type ArtistReleases } from '../src/domains/jobs/import-options';

const none = { maxTracks: '', offset: '0', reverse: false, upgradeToAlbum: false };

it('preserves integer overrides and leaves blank fields inherited', () => {
  expect(buildImportPatch({ maxTracks: '', offset: '', reverse: false, upgradeToAlbum: false }, none)).toEqual({});
  expect(buildImportPatch({ maxTracks: '2147483647', offset: '0', reverse: false, upgradeToAlbum: true }, none)).toEqual({ maxTracks: 2147483647, upgradeToAlbum: true });
});

it('keeps the default import summary for an explicit zero offset', () => {
  expect(changedImportOptions({ maxTracks: '', offset: '', reverse: false, upgradeToAlbum: false }, none)).toEqual([]);
  expect(changedImportOptions(none, none)).toEqual([]);
  expect(changedImportOptions({ maxTracks: '', offset: '1', reverse: false, upgradeToAlbum: false }, none)).toHaveLength(1);
  expect(changedImportOptions({ maxTracks: '1', offset: '0', reverse: false, upgradeToAlbum: false }, none)).toHaveLength(1);
  expect(changedImportOptions({ maxTracks: '', offset: '0', reverse: false, upgradeToAlbum: true }, none)).toHaveLength(1);
});

it('counts a reversed order as other items only where part of the source is taken', () => {
  expect(changedImportOptions({ ...none, reverse: true }, none)).toHaveLength(1);
  expect(givesOtherItems({ ...none, reverse: true }, none)).toBe(false);
  expect(givesOtherItems({ ...none, maxTracks: '5', reverse: true }, { ...none, maxTracks: '5' })).toBe(true);
});

it.each(['-1', '1.5', 'NaN', '2147483648'])('reports invalid input %s instead of silently changing it', (maxTracks) => {
  expect(() => buildImportPatch({ maxTracks, offset: '', reverse: false, upgradeToAlbum: false }, none)).toThrow();
});

it('inherits profile import settings and lets the user clear or override them', () => {
  const baseline = { maxTracks: '20', offset: '5', reverse: true, upgradeToAlbum: true };
  expect(buildImportPatch(baseline, baseline)).toEqual({});
  expect(buildImportPatch(none, baseline)).toEqual({ maxTracks: 2147483647, offset: 0, reverse: false, upgradeToAlbum: false });
  expect(buildImportPatch({ ...baseline, offset: '10' }, baseline)).toEqual({ offset: 10 });
});

it('changes what to get of an artist only when it differs from what the settings hold', () => {
  const albums: ArtistReleases = { songs: false, types: ['Albums', 'Eps'], appearances: false }, songs = { ...albums, songs: true };
  expect(buildArtistReleasesPatch(songs, songs)).toEqual({});
  expect(buildArtistReleasesPatch(songs, albums)).toEqual({ requestedMode: 'Song' });
  expect(buildArtistReleasesPatch(albums, songs)).toEqual({ clearRequestedMode: true });
  expect(buildArtistReleasesPatch({ ...albums, appearances: true }, albums)).toEqual({ appearances: true });
  const withRemixes = withReleaseType(albums, 'Remixes', true);
  expect(buildArtistReleasesPatch(withRemixes, albums)).toEqual({ releaseTypes: { replace: ['Albums', 'Eps', 'Remixes'] } });
  expect(givesOtherReleases(withRemixes, albums)).toBe(true);
  expect(givesOtherReleases({ ...withRemixes, songs: true }, songs)).toBe(false);
  expect(isLastFormat(withRemixes, 'Albums')).toBe(false);
  expect(isLastFormat({ ...albums, types: ['Albums', 'Remixes'] }, 'Albums')).toBe(true);
  expect(isLastFormat({ ...albums, types: ['Albums', 'Other'] }, 'Albums')).toBe(false);
  expect(isLastFormat({ ...albums, types: ['Remixes', 'Other'] }, 'Other')).toBe(true);
});
