import type { Schema } from '../../api/types';
import { onOff } from '../../app/format';
import { basename } from '../presentation/items';
import { mergeSearchSettings } from '../search/config-mapping';

export interface DownloadOptions {
  skipExisting: boolean;
  loadFullAlbumFolder: boolean;
  outputParentDir: string;
  nameFormat: string;
  writePlaylist: boolean;
}

export interface DownloadOptionCapabilities {
  albumFolderEnrichment: boolean;
  playlistOutput: boolean;
  nameFormat?: boolean;
  /** The download searches, so skipping also checks the index and music folders, not only the destination. */
  libraryCheck?: boolean;
}

const wording: { [K in keyof DownloadOptions]: (value: DownloadOptions[K]) => string } = {
  outputParentDir: path => `folder: ${basename(path.replace(/[\\/]+$/, '')) || path}`,
  nameFormat: format => format ? `name format: ${format}` : 'default name format',
  skipExisting: on => onOff(on, 'skip existing'),
  loadFullAlbumFolder: on => onOff(on, 'load full folder'),
  writePlaylist: on => onOff(on, 'create playlist'),
};

/** The options a kind of download has. */
function offered(field: keyof DownloadOptions, capabilities: DownloadOptionCapabilities): boolean {
  return field === 'loadFullAlbumFolder' ? capabilities.albumFolderEnrichment
    : field === 'writePlaylist' ? capabilities.playlistOutput
    : field === 'nameFormat' ? capabilities.nameFormat ?? true : true;
}

/** What the options change from the baseline, in words. */
export function changedDownloadOptions(value: DownloadOptions, baseline: DownloadOptions, capabilities: DownloadOptionCapabilities): string[] {
  const text = <K extends keyof DownloadOptions>(field: K) => wording[field](value[field]);
  return (Object.keys(wording) as (keyof DownloadOptions)[])
    .filter(field => offered(field, capabilities) && value[field] !== baseline[field]).map(text);
}

export function downloadOptionsFromResolved(settings: Schema<'EffectiveDownloadSettingsDto'>): DownloadOptions {
  const values = settings.values;
  const skipExisting = values.skip?.skipExisting;
  const noBrowseFolder = values.search?.noBrowseFolder;
  const writePlaylist = values.output?.writePlaylist;
  const parentDir = values.output?.parentDir;
  const nameFormat = values.output?.nameFormat;
  if (typeof skipExisting !== 'boolean' || typeof noBrowseFolder !== 'boolean'
    || typeof writePlaylist !== 'boolean' || typeof parentDir !== 'string' || typeof nameFormat !== 'string') {
    throw new Error('The daemon returned incomplete effective download settings.');
  }
  return { skipExisting, loadFullAlbumFolder: !noBrowseFolder, writePlaylist, outputParentDir: parentDir, nameFormat };
}

export function buildDownloadOptionsPatch(value: DownloadOptions, baseline: DownloadOptions, capabilities: DownloadOptionCapabilities, forceFields: ReadonlySet<keyof DownloadOptions> = new Set()): Schema<'SubmissionOptionsDto'> {
  const settings: Schema<'DownloadSettingsPatchDto'> = {};
  const changed = (field: keyof DownloadOptions) => offered(field, capabilities) && (value[field] !== baseline[field] || forceFields.has(field));
  if (changed('skipExisting')) settings.skip = { skipExisting: value.skipExisting };
  if (changed('loadFullAlbumFolder')) settings.search = { noBrowseFolder: !value.loadFullAlbumFolder };
  if (changed('nameFormat')) settings.output = { nameFormat: value.nameFormat };
  if (changed('writePlaylist')) settings.output = { ...settings.output, writePlaylist: value.writePlaylist };
  return {
    ...(changed('outputParentDir') ? { outputParentDir: value.outputParentDir || null } : {}),
    ...(Object.keys(settings).length ? { downloadSettings: settings } : {}),
  };
}

/** Later edits win over an earlier patch, field by field within each section, as the daemon combines patches. */
export function mergeSettingsPatch(base: Schema<'DownloadSettingsPatchDto'> | undefined,
  edits: Schema<'DownloadSettingsPatchDto'>): Schema<'DownloadSettingsPatchDto'> {
  const result: Record<string, unknown> = { ...base };
  for (const [section, value] of Object.entries(edits)) {
    if (value == null) continue;
    const earlier = (base as Record<string, unknown> | undefined)?.[section];
    if (section === 'search') result.search = mergeSearchSettings(base?.search ?? undefined, value as Schema<'SearchSettingsPatchDto'>);
    else if (typeof value !== 'object' || typeof earlier !== 'object' || earlier === null) result[section] = value;
    else {
      const merged: Record<string, unknown> = { ...earlier, ...value };
      // A field cannot be both set and cleared; the later instruction stands.
      for (const [key, edit] of Object.entries(value)) {
        if (key.startsWith('clear')) { if (edit === true) delete merged[key.charAt(5).toLowerCase() + key.slice(6)]; }
        else delete merged[`clear${key.charAt(0).toUpperCase()}${key.slice(1)}`];
      }
      result[section] = merged;
    }
  }
  return result;
}

/** Move untouched fields to a new resolved baseline, retaining explicit edits. */
export function rebaseOptions<T extends object>(previous: T | null, value: T, baseline: T, explicitFields?: ReadonlySet<keyof T>): T {
  if (!previous) return { ...baseline };
  const next = { ...baseline };
  for (const key of Object.keys(value) as (keyof T)[])
    if (value[key] !== previous[key] || explicitFields?.has(key)) next[key] = value[key];
  return next;
}

export function changedOptions<T extends object>(value: T, baseline: T): Partial<T> {
  return Object.fromEntries(Object.entries(value).filter(([key, item]) => item !== baseline[key as keyof T])) as Partial<T>;
}
