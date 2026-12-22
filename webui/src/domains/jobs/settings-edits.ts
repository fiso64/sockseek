import type { Schema } from '../../api/types';
import { daemonApi } from '../../api/client';
import { createEmptySearchConditions, type SearchConditions } from '../search/config-state';
import { conditionsSectionSet, dropInheritedEdits, mergeSearchSettings, nextEditSession, readSearchConditions,
  replaceConditionsSection, searchConditionsPatchForFamily, type EditSession } from '../search/config-mapping';
import type { SearchModeFamily } from '../search/model';
import { changedConditions } from '../search/applied-conditions';
import { buildDownloadOptionsPatch, changedDownloadOptions, changedOptions, downloadOptionsFromResolved, mergeSettingsPatch, type DownloadOptionCapabilities, type DownloadOptions } from './download-options';
import { artistReleasesFromResolved, buildArtistReleasesPatch, buildImportPatch, changedCsvMapping, changedImportOptions, importOptionsFromResolved, type ArtistReleases, type ImportOptions } from './import-options';

type Patch = Schema<'DownloadSettingsPatchDto'>;
type Resolved = Schema<'ResolveEffectiveSettingsResponseDto'>;

/** `opened` is what the dialog opened with: what differs from it was changed in the dialog. */
type DialogSession<T> = EditSession<T> & { opened: T };
export interface SettingsSessions {
  conditions: DialogSession<SearchConditions>;
  download: DialogSession<DownloadOptions>;
  imports: DialogSession<ImportOptions>;
  csv: DialogSession<Schema<'CsvSettingsPatchDto'>>;
  artistReleases: DialogSession<ArtistReleases>;
}
type ResolvedSettings = Record<'defaults' | 'opened' | 'carried', Resolved>;

/** The settings a job, wishlist or wishlist item is edited in: only the sessions given are shown and saved. */
export interface SettingsEdits extends Partial<SettingsSessions> {
  family: Exclude<SearchModeFamily, 'generic'> | 'mixed';
  capabilities: DownloadOptionCapabilities;
}

export type SettingsSection = 'import' | 'filtering' | 'ranking' | 'download';
const labels: Record<SettingsSection, string> = { import: 'Import options', filtering: 'Filtering', ranking: 'Ranking', download: 'Download' };

/** What applies to a request without settings of its own, with those the dialog opened with, and with those it has now. */
export async function resolveSettings(request: Schema<'JobRequestDto'>, openedWith: Patch | undefined, own: Patch | undefined, signal: AbortSignal): Promise<ResolvedSettings> {
  const without = daemonApi.resolveEffectiveSettings(request, signal);
  const resolve = (settings: Patch | undefined) => settings && Object.keys(settings).length ? daemonApi.resolveEffectiveSettings({ ...request,
    options: { ...request.options, downloadSettings: mergeSettingsPatch(request.options?.downloadSettings ?? undefined, settings) } }, signal) : without;
  const withOpened = resolve(openedWith);
  const [defaults, opened, carried] = await Promise.all([without, withOpened, own === openedWith ? withOpened : resolve(own)]);
  return { defaults, opened, carried };
}

/** The sessions after their settings were resolved again. `lengths`: the expected length of an edited song, as the dialog opened and now. */
export function nextSettingsSessions(previous: Partial<SettingsSessions> | null, resolved: ResolvedSettings, lengths: { opened?: number; carried?: number } = {}): SettingsSessions {
  const next = <T>(session: DialogSession<T> | undefined, read: (settings: Resolved['settings'], length?: number) => T): DialogSession<T> => ({
    ...nextEditSession(session ?? null, read(resolved.defaults.settings), read(resolved.carried.settings, lengths.carried)),
    opened: read(resolved.opened.settings, lengths.opened) });
  return {
    conditions: next(previous?.conditions, (settings, length) => {
      if (!settings.values.search) throw new Error('The daemon did not return resolved search settings.');
      return readSearchConditions(settings.values.search, length);
    }),
    download: next(previous?.download, downloadOptionsFromResolved),
    imports: next(previous?.imports, importOptionsFromResolved),
    csv: next(previous?.csv, settings => settings.values.csv ?? {}),
    artistReleases: next(previous?.artistReleases, artistReleasesFromResolved),
  };
}

/** An emptied directory means the default one. */
const downloadValues = ({ values, defaults }: EditSession<DownloadOptions>): DownloadOptions => ({ ...values, outputParentDir: values.outputParentDir || defaults.outputParentDir });

/** What the edited values change from those of another state. */
function settingsChanges(edits: SettingsEdits, from: 'defaults' | 'carried'): Patch {
  const { family, capabilities, conditions, download, imports, csv, artistReleases } = edits;
  const changes: Patch = {};
  if (download) {
    const patch = buildDownloadOptionsPatch(downloadValues(download), download[from], capabilities);
    Object.assign(changes, patch.downloadSettings);
    if (patch.outputParentDir !== undefined) changes.output = { ...changes.output, parentDir: patch.outputParentDir ?? '' };
  }
  if (conditions) {
    const search = searchConditionsPatchForFamily(family, conditions[from], conditions.values);
    if (Object.keys(search).length) changes.search = mergeSearchSettings(changes.search ?? undefined, search);
  }
  if (csv) changes.csv = changedOptions(csv.values, csv[from]);
  if (imports || artistReleases) changes.extraction = { ...(imports ? buildImportPatch(imports.values, imports[from]) : {}),
    ...(artistReleases ? buildArtistReleasesPatch(artistReleases.values, artistReleases[from]) : {}) };
  return changes;
}

/** `own` with the edits on top, and without what they put back to its default. */
export function editedSettings(own: Patch | undefined, edits: SettingsEdits): Patch {
  const changes = settingsChanges(edits, 'carried');
  return dropInheritedEdits(mergeSettingsPatch(own, changes), changes, settingsChanges(edits, 'defaults'));
}

/** The rows the settings are edited in: `edited` since the dialog opened, `resettable` while anything differs from the defaults, which `changes` names. */
export function settingsRows(edits: SettingsEdits, shown: readonly SettingsSection[]): { id: SettingsSection; label: string; changes: string[]; edited: boolean; resettable: boolean; clearable: boolean }[] {
  const { conditions, download, imports, csv, capabilities } = edits;
  const changes = (id: SettingsSection, from: 'opened' | 'defaults'): string[] =>
    id === 'filtering' || id === 'ranking' ? conditions ? changedConditions(conditions.values, conditions[from], id) : []
    : id === 'download' ? download ? changedDownloadOptions(downloadValues(download), download[from], capabilities) : []
    : [...(imports ? changedImportOptions(imports.values, imports[from]) : []), ...(csv ? changedCsvMapping(csv.values, csv[from]) : [])];
  return shown.map(id => {
    const own = changes(id, 'defaults');
    return { id, label: labels[id], changes: own, edited: changes(id, 'opened').length > 0, resettable: own.length > 0,
      clearable: Boolean((id === 'filtering' || id === 'ranking') && conditions && conditionsSectionSet(conditions.values, id)) };
  });
}

/** Puts a section back to its defaults. Returns the changes that takes, for `withoutSettings`. */
export function resetSection(edits: SettingsEdits, section: SettingsSection): Patch {
  const { conditions, download, imports, csv, family, capabilities } = edits;
  if (section === 'filtering' || section === 'ranking') {
    if (!conditions) return {};
    const { carried, defaults } = conditions;
    conditions.carried = replaceConditionsSection(carried, section, defaults);
    conditions.values = replaceConditionsSection(conditions.values, section, defaults);
    // Of every family: conditions this one does not show are taken back too.
    return { search: searchConditionsPatchForFamily('mixed', carried, conditions.carried) };
  }
  const sessions = section === 'download' ? { download } : { imports, csv };
  for (const session of Object.values(sessions)) if (session) session.values = { ...session.defaults };
  const changes = settingsChanges({ family, capabilities, ...sessions }, 'carried');
  for (const session of Object.values(sessions)) if (session) session.carried = { ...session.defaults };
  return changes;
}

export function clearSection({ conditions }: SettingsEdits, section: SettingsSection): void {
  if (conditions && (section === 'filtering' || section === 'ranking'))
    conditions.values = replaceConditionsSection(conditions.values, section, createEmptySearchConditions());
}

/** `own` without the settings that a reset section took back, which then follow the defaults again. */
export const withoutSettings = (own: Patch | undefined, changes: Patch): Patch => dropInheritedEdits(mergeSettingsPatch(own, changes), changes, null);
