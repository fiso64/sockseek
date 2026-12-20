import type { Schema } from '../../api/types';
import { createEmptySearchConditions, type SearchConditions } from './config-state';
import { isGroupSearchMode, searchModeFamily, type SearchModeFamily, type SearchResultMode } from './model';

type Settings = Schema<'SearchSettingsPatchDto'>;
type FileConditions = Schema<'FileConditionsPatchDto'>;
const bounds = ['minBitrate', 'maxBitrate', 'minSampleRate', 'maxSampleRate', 'minBitDepth', 'maxBitDepth'] as const;
const clearBound = {
  minBitrate: 'clearMinBitrate', maxBitrate: 'clearMaxBitrate',
  minSampleRate: 'clearMinSampleRate', maxSampleRate: 'clearMaxSampleRate',
  minBitDepth: 'clearMinBitDepth', maxBitDepth: 'clearMaxBitDepth',
} as const;
const integer = (value: number | null | undefined) => value == null ? null : Number(value);
// A single comma separates names and a doubled comma belongs to the name.
const parseUsernames = (text: string) => (text.match(/(?:[^,]|,,)+/g) ?? [])
  .map(name => name.trim().replaceAll(',,', ',')).filter(Boolean);
const formatUsernames = (names: string[]) => names.map(name => name.replaceAll(',', ',,')).join(', ');

/** Read an effective (fully resolved) snapshot, not a sparse request patch. */
export function readSearchConditions(settings: Settings, expectedLength?: number): SearchConditions {
  const result = createEmptySearchConditions();
  function readCommon(source: FileConditions, target: SearchConditions['ranking']['common']) {
    for (const key of bounds) target[key] = integer(source[key]);
    target.formats = (source.formats?.replace ?? []).map((format) => format.toUpperCase());
    target.allowedUsers = formatUsernames(source.allowedUsers?.replace ?? []);
    target.bannedUsers = formatUsernames(source.bannedUsers?.replace ?? []);
    target.strictArtist = source.strictArtist ?? false;
    target.excludeLocked = source.excludeLocked ?? false;
  }
  const required = settings.necessaryCond ?? {};
  const preferred = settings.preferredCond ?? {};
  readCommon(required, result.common);
  readCommon(preferred, result.ranking.common);
  result.common.rejectUnknownMetadata = required.acceptMissingProps === false;
  result.track.strictTitle = required.strictTitle ?? false;
  result.track.acceptNoLength = required.acceptNoLength ?? true;
  result.track.expectedLength = integer(expectedLength);
  result.track.lengthTolerance = Number(required.lengthTolerance) < 0 ? null : integer(required.lengthTolerance);
  result.ranking.track.strictTitle = preferred.strictTitle ?? false;
  result.ranking.track.lengthTolerance = Number(preferred.lengthTolerance) < 0 ? null : integer(preferred.lengthTolerance);
  result.album.strictAlbum = required.strictAlbum ?? false;
  result.ranking.album.strictAlbum = preferred.strictAlbum ?? false;
  result.album.strictAlbumQuality = settings.strictAlbumQuality ?? false;
  result.ranking.preferCommonTrackCount = settings.preferCommonTrackCount ?? false;
  result.album.minTrackCount = integer(settings.necessaryFolderCond?.minTrackCount);
  result.album.maxTrackCount = integer(settings.necessaryFolderCond?.maxTrackCount);
  result.album.requiredTrackTitles = [...(settings.necessaryFolderCond?.requiredTrackTitles?.replace ?? [])];
  result.group.minShares = integer(settings.minGroupShares);
  result.group.lengthTolerance = integer(settings.groupLengthTol);
  return result;
}

function changedNumber(before: number | null, after: number | null, label: string, clearValue?: number): number | undefined {
  if (after === before) return undefined;
  if (after == null) {
    if (clearValue !== undefined) return clearValue;
    throw new Error(`The daemon cannot yet clear an inherited ${label}. Restore its value to continue.`);
  }
  if (!Number.isSafeInteger(after) || after < 0 || after > 2147483647) throw new Error(`${label} must be a non-negative 32-bit integer.`);
  return after;
}

/** Settings that require exactly these formats, as the panel writes them. */
export function requiredFormatsSettings(formats: readonly string[]): Settings {
  return { necessaryCond: { formats: { replace: formats.map(format => format.toLowerCase()) } } };
}

/** Only edited fields become overrides; all other fields retain daemon inheritance. */
export function searchConditionsPatch(mode: SearchResultMode, before: SearchConditions, after: SearchConditions): Settings {
  const patch = searchConditionsPatchForFamily(searchModeFamily(mode), before, after);
  if (isGroupSearchMode(mode)) {
    const shares = changedNumber(before.group.minShares, after.group.minShares, 'minimum sharers', 1);
    // Unlike a file-condition bound, grouping tolerance has no disabled state.
    // An empty field means inherit the resolved/default value.
    const tolerance = after.group.lengthTolerance != null
      ? changedNumber(before.group.lengthTolerance, after.group.lengthTolerance, 'grouping tolerance')
      : undefined;
    if (shares !== undefined) patch.minGroupShares = shares;
    if (tolerance !== undefined) patch.groupLengthTol = tolerance;
  }
  return patch;
}

/** Shared settings mapping for search drafts and mixed-source automatic download drafts. */
export function searchConditionsPatchForFamily(
  family: SearchModeFamily | 'mixed', before: SearchConditions, after: SearchConditions,
): Settings {
  function filePatch(ranking: boolean): FileConditions {
    const a = ranking ? before.ranking : before;
    const b = ranking ? after.ranking : after;
    const patch: FileConditions = {};
    for (const key of bounds) {
      if (a.common[key] != null && b.common[key] == null) patch[clearBound[key]] = true;
      else {
        const value = changedNumber(a.common[key], b.common[key], key);
        if (value !== undefined) patch[key] = value;
      }
    }
    for (const key of ['formats', 'allowedUsers', 'bannedUsers'] as const) {
      const first = key === 'formats' ? a.common[key] : parseUsernames(a.common[key]);
      const second = key === 'formats' ? b.common[key] : parseUsernames(b.common[key]);
      if (JSON.stringify(first) !== JSON.stringify(second)) patch[key] = { replace: key === 'formats' ? second.map((format) => format.toLowerCase()) : [...second] };
    }
    if (a.common.excludeLocked !== b.common.excludeLocked) patch.excludeLocked = b.common.excludeLocked;
    if (family !== 'generic' && a.common.strictArtist !== b.common.strictArtist) patch.strictArtist = b.common.strictArtist;
    if (family === 'track' || family === 'mixed') {
      if (a.track.strictTitle !== b.track.strictTitle) patch.strictTitle = b.track.strictTitle;
      const tolerance = changedNumber(a.track.lengthTolerance, b.track.lengthTolerance, 'length tolerance', -1);
      if (tolerance !== undefined) patch.lengthTolerance = tolerance;
    }
    if ((family === 'album' || family === 'mixed') && a.album.strictAlbum !== b.album.strictAlbum) patch.strictAlbum = b.album.strictAlbum;
    if (!ranking) {
      if (before.common.rejectUnknownMetadata !== after.common.rejectUnknownMetadata) patch.acceptMissingProps = !after.common.rejectUnknownMetadata;
      if ((family === 'track' || family === 'mixed') && before.track.acceptNoLength !== after.track.acceptNoLength) patch.acceptNoLength = after.track.acceptNoLength;
    }
    return patch;
  }
  const patch: Settings = {};
  const necessary = filePatch(false), preferred = filePatch(true);
  if (Object.keys(necessary).length) patch.necessaryCond = necessary;
  if (Object.keys(preferred).length) patch.preferredCond = preferred;
  if (family === 'album' || family === 'mixed') {
    const folder: Schema<'FolderConditionsPatchDto'> = {};
    for (const key of ['minTrackCount', 'maxTrackCount'] as const) {
      if (before.album[key] != null && after.album[key] == null) folder[key === 'minTrackCount' ? 'clearMinTrackCount' : 'clearMaxTrackCount'] = true;
      else {
        const value = changedNumber(before.album[key], after.album[key], key);
        if (value !== undefined) folder[key] = value;
      }
    }
    if (JSON.stringify(before.album.requiredTrackTitles) !== JSON.stringify(after.album.requiredTrackTitles)) folder.requiredTrackTitles = { replace: [...after.album.requiredTrackTitles] };
    if (Object.keys(folder).length) patch.necessaryFolderCond = folder;
    if (before.album.strictAlbumQuality !== after.album.strictAlbumQuality) patch.strictAlbumQuality = after.album.strictAlbumQuality;
    if (before.ranking.preferCommonTrackCount !== after.ranking.preferCommonTrackCount) patch.preferCommonTrackCount = after.ranking.preferCommonTrackCount;
  }
  return patch;
}

/** Keep explicit UI edits when a new daemon baseline is resolved for the same intent. */
export function rebaseSearchConditions(
  previous: SearchConditions, edited: SearchConditions, baseline: SearchConditions,
): SearchConditions {
  const rebase = (before: unknown, current: unknown, next: unknown): unknown => {
    if (Array.isArray(next) || next === null || typeof next !== 'object') {
      return JSON.stringify(before) === JSON.stringify(current) ? next : current;
    }
    const result: Record<string, unknown> = {};
    for (const [key, value] of Object.entries(next)) {
      result[key] = rebase(
        (before as Record<string, unknown>)[key],
        (current as Record<string, unknown>)[key], value);
    }
    return result;
  };
  return rebase(previous, edited, baseline) as SearchConditions;
}

/**
 * Conditions being edited. `carried` is the defaults with what the search or job brings along, such as
 * a chosen suggestion's track counts; `values` adds the edits not yet in it. All that differs from the
 * defaults counts as changed.
 */
export type ConditionSession = { defaults: SearchConditions; carried: SearchConditions; values: SearchConditions };
/** The session after its resolved default settings or what it carries changed: edits are kept, the rest follows. */
export function nextConditionSession(previous: ConditionSession | null, defaultSettings: Settings,
  carries: { searchSettings?: Settings; expectedLength?: number }, defaultLength?: number): ConditionSession {
  const carried = readSearchConditions(mergeSearchSettings(defaultSettings, carries.searchSettings ?? {}), carries.expectedLength);
  return {
    defaults: readSearchConditions(defaultSettings, defaultLength),
    carried,
    values: previous ? rebaseSearchConditions(previous.carried, previous.values, carried) : structuredClone(carried),
  };
}

export function searchExpectedLength(value: number | null): number | undefined {
  return changedNumber(null, value, 'expected length');
}

export function mergeSearchSettings(base: Settings | undefined, edits: Settings): Settings {
  const result = { ...base, ...edits };
  for (const key of ['necessaryCond', 'preferredCond', 'necessaryFolderCond', 'preferredFolderCond'] as const) {
    if (edits[key]) {
      const merged = { ...base?.[key], ...edits[key] };
      const pairs: [string, string][] = key === 'necessaryFolderCond' || key === 'preferredFolderCond'
        ? [['minTrackCount', 'clearMinTrackCount'], ['maxTrackCount', 'clearMaxTrackCount']]
        : Object.entries(clearBound);
      for (const [bound, clear] of pairs) {
        if (Object.hasOwn(edits[key], bound)) delete (merged as Record<string, unknown>)[clear];
        if ((edits[key] as Record<string, unknown>)[clear] === true) delete (merged as Record<string, unknown>)[bound];
      }
      for (const list of ['formats', 'allowedUsers', 'bannedUsers', 'requiredTrackTitles']) {
        const before = (base?.[key] as Record<string, Schema<'CollectionPatchDtoOfstring'>> | undefined)?.[list];
        const added = (edits[key] as Record<string, Schema<'CollectionPatchDtoOfstring'>>)[list];
        if (!before || !added?.append || added.replace) continue;
        (merged as Record<string, unknown>)[list] = before.replace
          ? { replace: [...before.replace, ...before.append ?? [], ...added.append] }
          : { append: [...before.append ?? [], ...added.append] };
      }
      result[key] = merged;
    }
  }
  return result;
}

/**
 * Takes out of `merged` every edited field that `overrides`, what still differs from the defaults, does
 * not have: putting a control back to its default removes the old override. Other fields are left alone.
 */
export function dropInheritedEdits<T extends object>(merged: T, edits: object, overrides: object | null | undefined): T {
  const result = { ...merged } as Record<string, unknown>;
  for (const [key, edit] of Object.entries(edits)) {
    const override = (overrides as Record<string, unknown> | null | undefined)?.[key];
    const section = edit !== null && typeof edit === 'object' && !('replace' in edit) && !('append' in edit);
    if (section && result[key]) {
      const left = dropInheritedEdits(result[key], edit, override as object | undefined);
      if (Object.keys(left).length) result[key] = left;
      else delete result[key];
    } else if (override === undefined) delete result[key];
  }
  return result as T;
}

export function editedSearchSettings(mode: SearchResultMode, saved: Settings | null | undefined,
  before: SearchConditions, after: SearchConditions, inherited?: SearchConditions | null): Settings {
  const edits = searchConditionsPatch(mode, before, after);
  const merged = mergeSearchSettings(saved ?? undefined, edits);
  return saved && inherited ? dropInheritedEdits(merged, edits, searchConditionsPatch(mode, inherited, after)) : merged;
}

/** The two sections conditions are edited in: what a result must be, and how results are ordered. */
export type ConditionsSection = 'filtering' | 'ranking';
const sectionOf = (conditions: SearchConditions, section: ConditionsSection) => section === 'ranking' ? conditions.ranking
  : { common: conditions.common, track: conditions.track, album: conditions.album };
export const conditionsSectionDiffers = (one: SearchConditions, other: SearchConditions, section: ConditionsSection): boolean =>
  JSON.stringify(sectionOf(one, section)) !== JSON.stringify(sectionOf(other, section));
/** The section holds any condition at all. */
export const conditionsSectionSet = (conditions: SearchConditions, section: ConditionsSection): boolean =>
  conditionsSectionDiffers(conditions, createEmptySearchConditions(), section);
/**
 * `values` with one section taken from `from`. `mixed`: the conditions are a list's, whose songs'
 * expected titles and lengths name what to find and are not conditions of the section.
 */
export function replaceConditionsSection(values: SearchConditions, section: ConditionsSection, from: SearchConditions, mixed: boolean): SearchConditions {
  const next = JSON.parse(JSON.stringify(from)) as SearchConditions;
  if (section === 'ranking') return { ...values, ranking: next.ranking };
  next.ranking = values.ranking;
  if (mixed) {
    next.album.requiredTrackTitles = values.album.requiredTrackTitles;
    next.track.expectedLength = values.track.expectedLength;
  }
  return next;
}
