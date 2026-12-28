import type { Schema } from '../../api/types';
import { onOff } from '../../app/format';
import { changedOptions } from './download-options';

export interface ImportOptions { maxTracks: string; offset: string; reverse: boolean; upgradeToAlbum: boolean }

export type ReleaseType = Exclude<Schema<'ArtistReleaseType'>, 'All'>;
/** Every release has one of the formats; what is no plain studio release is of a kind as well. Other is both. */
export const releaseFormats = [['Albums', 'Albums'], ['Eps', 'EPs'], ['Singles', 'Singles']] as const satisfies [ReleaseType, string][];
export const releaseKinds = [['Remixes', 'Remixes'], ['Live', 'Live'], ['Compilations', 'Compilations'], ['Demos', 'Demos'], ['Other', 'Other']] as const satisfies [ReleaseType, string][];
const releaseTypes: ReleaseType[] = [...releaseFormats, ...releaseKinds].map(([type]) => type);

/** What to get of an artist: their releases of some types, and the releases of others they appear on or only their songs on those.
 * Asked of an artist source only, so it is no import option: those apply to every source. */
export interface ArtistReleases { types: ReleaseType[]; appearances: NonNullable<Schema<'ArtistAppearances'>> }
/** What of others' releases can be had, one at a time. */
export const artistAppearances = [['Releases', 'Appearances (releases)', 'Releases of other artists with a song of theirs found on none of their own'],
  ['Songs', 'Appearances (songs)', 'Songs of theirs found only on releases of other artists, without the rest of the release']] as const satisfies [ArtistReleases['appearances'], string, string][];

const wording: { [K in keyof ImportOptions]: (value: ImportOptions[K]) => string } = {
  maxTracks: limit => limit ? `limit ${limit}` : 'no limit',
  offset: offset => `offset ${offset || 0}`,
  reverse: on => onOff(on, 'reverse order'),
  upgradeToAlbum: on => onOff(on, 'upgrade to albums'),
};

/** What the options change from the baseline, in words. */
export function changedImportOptions(value: ImportOptions, baseline: ImportOptions): string[] {
  const text = <K extends keyof ImportOptions>(field: K, options: ImportOptions) => wording[field](options[field]);
  // An emptied offset is none, as is one of zero: they read the same.
  return (Object.keys(wording) as (keyof ImportOptions)[]).filter(field => text(field, value) !== text(field, baseline)).map(field => text(field, value));
}

/** Whether they make a source give other items. A list turned around holds the same, unless only part of it is taken. */
export const givesOtherItems = (value: ImportOptions, baseline: ImportOptions): boolean =>
  changedImportOptions(value, value.maxTracks || Number(value.offset) ? baseline : { ...baseline, reverse: value.reverse }).length > 0;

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
    offset: String(extraction?.offset ?? 0), reverse: extraction?.reverse ?? false, upgradeToAlbum: extraction?.upgradeToAlbum ?? false };
}

export function artistReleasesFromResolved(settings: Schema<'EffectiveDownloadSettingsDto'>): ArtistReleases {
  const extraction = settings.values.extraction;
  const types = extraction?.releaseTypes?.replace ?? [];
  return { appearances: extraction?.appearances ?? 'None',
    types: releaseTypes.filter(type => types.includes(type) || types.includes('All')) };
}

export const withReleaseType = (value: ArtistReleases, type: ReleaseType, on: boolean): ArtistReleases =>
  ({ ...value, types: releaseTypes.filter(other => other === type ? on : value.types.includes(other)) });

/** The only format left: without one no release would be chosen. */
export const isLastFormat = (value: ArtistReleases, type: ReleaseType): boolean =>
  value.types.filter(chosen => chosen === 'Other' || releaseFormats.some(([format]) => format === chosen)).join() === type;

/** What is chosen, in a few words. */
export function releaseTypesLabel(value: ArtistReleases): string {
  const names = value.types.length === releaseTypes.length ? ['All types']
    : [...releaseFormats, ...releaseKinds].filter(([type]) => value.types.includes(type)).map(([, label]): string => label);
  const appearances = artistAppearances.find(([choice]) => choice === value.appearances);
  if (appearances) names.push(appearances[1]);
  return names.slice(0, 3).join(', ') + (names.length > 3 ? ` +${names.length - 3}` : '');
}

const sameTypes = (value: ArtistReleases, other: ArtistReleases): boolean => value.types.join() === other.types.join();
export const givesOtherReleases = (value: ArtistReleases, baseline: ArtistReleases): boolean =>
  value.appearances !== baseline.appearances || !sameTypes(value, baseline);

export function buildImportPatch(value: ImportOptions, baseline: ImportOptions): Schema<'ExtractionSettingsPatchDto'> {
  return {
    ...(value.maxTracks !== baseline.maxTracks ? { maxTracks: integer(value.maxTracks, 'Item limit', 1) ?? 2147483647 } : {}),
    ...((value.offset || '0') !== (baseline.offset || '0') ? { offset: integer(value.offset, 'Offset', 0) ?? 0 } : {}),
    ...(value.reverse !== baseline.reverse ? { reverse: value.reverse } : {}),
    ...(value.upgradeToAlbum !== baseline.upgradeToAlbum ? { upgradeToAlbum: value.upgradeToAlbum } : {}),
  };
}

export function buildArtistReleasesPatch(value: ArtistReleases, baseline: ArtistReleases): Schema<'ExtractionSettingsPatchDto'> {
  return {
    ...(sameTypes(value, baseline) ? {} : { releaseTypes: { replace: [...value.types] } }),
    ...(value.appearances === baseline.appearances ? {} : { appearances: value.appearances }),
  };
}
