import type { Schema } from '../../api/types';
import { onOff } from '../../app/format';
import { changedOptions } from './download-options';

export interface ImportOptions { maxTracks: string; offset: string; upgradeToAlbum: boolean }

/** What to get of an artist: their albums, those and others' releases they appear on, or their songs.
 * Asked of an artist source only, so it is no import option: those apply to every source. */
export type ArtistReleases = 'albums' | 'appearances' | 'songs';

const wording: { [K in keyof ImportOptions]: (value: ImportOptions[K]) => string } = {
  maxTracks: limit => limit ? `limit ${limit}` : 'no limit',
  offset: offset => `offset ${offset || 0}`,
  upgradeToAlbum: on => onOff(on, 'upgrade to albums'),
};

/** What the options change from the baseline, in words. */
export function changedImportOptions(value: ImportOptions, baseline: ImportOptions): string[] {
  const text = <K extends keyof ImportOptions>(field: K, options: ImportOptions) => wording[field](options[field]);
  // An emptied offset is none, as is one of zero: they read the same.
  return (Object.keys(wording) as (keyof ImportOptions)[]).filter(field => text(field, value) !== text(field, baseline)).map(field => text(field, value));
}

type CsvMapping = Schema<'CsvSettingsPatchDto'>;
export const changedCsvMapping = (value: CsvMapping, baseline: CsvMapping): string[] => Object.keys(changedOptions(value, baseline)).length ? ['column mapping'] : [];

function integer(value: string, name: string, minimum: number): number | undefined {
  if (!value.trim()) return undefined;
  if (!/^\d+$/.test(value.trim())) throw new Error(`${name} must be a whole number.`);
  const parsed = Number(value);
  // ExtractionSettingsPatchDto uses a signed 32-bit integer on the wire.
  if (parsed < minimum || parsed > 2_147_483_647) throw new Error(`${name} must be between ${minimum} and 2147483647.`);
  return parsed;
}

export function importOptionsFromResolved(settings: Schema<'EffectiveDownloadSettingsDto'>): ImportOptions {
  const extraction = settings.values.extraction;
  return { maxTracks: extraction?.maxTracks == null || extraction.maxTracks === 2147483647 ? '' : String(extraction.maxTracks),
    offset: String(extraction?.offset ?? 0), upgradeToAlbum: extraction?.upgradeToAlbum ?? false };
}

export function artistReleasesFromResolved(settings: Schema<'EffectiveDownloadSettingsDto'>): ArtistReleases {
  const extraction = settings.values.extraction;
  return extraction?.requestedMode === 'Song' ? 'songs' : extraction?.appearances ? 'appearances' : 'albums';
}

export function buildImportPatch(value: ImportOptions, baseline: ImportOptions): Schema<'ExtractionSettingsPatchDto'> {
  return {
    ...(value.maxTracks !== baseline.maxTracks ? { maxTracks: integer(value.maxTracks, 'Item limit', 1) ?? 2147483647 } : {}),
    ...((value.offset || '0') !== (baseline.offset || '0') ? { offset: integer(value.offset, 'Offset', 0) ?? 0 } : {}),
    ...(value.upgradeToAlbum !== baseline.upgradeToAlbum ? { upgradeToAlbum: value.upgradeToAlbum } : {}),
  };
}

export function buildArtistReleasesPatch(value: ArtistReleases, baseline: ArtistReleases): Schema<'ExtractionSettingsPatchDto'> {
  if (value === baseline) return {};
  return { appearances: value === 'appearances',
    ...(value === 'songs' ? { requestedMode: 'Song' as const } : baseline === 'songs' ? { clearRequestedMode: true } : {}) };
}
