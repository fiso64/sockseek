import type { Schema } from '../../api/types';
import type { SearchConditions, TrackSearchRanking } from './config-state';
import { SEARCH_CONFIG_FIELDS as fields, type SearchConfigFieldDefinition, type ShortWording } from './config-schema';
import { onOff } from '../../app/format';
import type { ConditionsSection } from './config-mapping';
import { isGroupSearchMode, searchModeFamily, type SearchResultMode } from './model';

// Matches Core's SearchDefaults.Formats, not the shorter format-button suggestions.
// The real-daemon browser journey verifies that its music defaults stay hidden.
const defaultMusicFormats = new Set(['mp3', 'flac', 'ogg', 'm4a', 'opus', 'wav', 'aac', 'alac']);

function range({ value = String, unit = '' }: ShortWording, min: number | null, max: number | null): string {
  if (min != null && max != null) return `${value(min)}–${value(max)}${unit}`;
  return min != null ? `≥ ${value(min)}${unit}` : `≤ ${value(max ?? 0)}${unit}`;
}

function boundsText(short: ShortWording, min: number | null, max: number | null): string {
  if (min == null && max == null) return short.none ?? `any ${short.name}`;
  return min === max ? conditionText({ ...short, value: bound => `= ${(short.value ?? String)(bound)}` }, min) : `${short.name} ${range(short, min, max)}`;
}

/** A condition in words, also once it is turned off or emptied. */
function conditionText({ name, value = String, unit = '', none = `any ${name}` }: ShortWording, now: boolean | number | string | readonly string[] | null): string {
  if (typeof now === 'boolean') return onOff(now, name);
  if (typeof now === 'number') return `${name} ${value(now)}${unit}`;
  const text = typeof now === 'string' ? now.trim() : now?.join(', ');
  return text ? `${name}: ${text}` : none;
}

/** The length limits with the slack the tolerance gives them; null without limits. */
function lengthText({ minLength, maxLength, lengthTolerance }: TrackSearchRanking): string | null {
  if (!minLength && !maxLength) return null;
  const { value, unit } = fields.lengthTolerance.conditions.short;
  return boundsText(fields.minLength.conditions.short, minLength, maxLength) + (lengthTolerance ? ` ${value(lengthTolerance)}${unit}` : '');
}

/** The three length settings are one condition. */
function lengthWording(track: TrackSearchRanking): string {
  return lengthText(track) ?? conditionText(fields.lengthTolerance.conditions.short, track.lengthTolerance);
}

const lengthFields = ['lengthTolerance', 'minLength', 'maxLength'] as const;
/** Any length will do; the song keeps its own. */
function clearLength(track: TrackSearchRanking): void {
  for (const field of lengthFields) track[field] = null;
}

export function visibleFormatPills(mode: SearchResultMode, formats: string[]): string[] {
  if (mode === 'generic') return formats;
  const selected = new Set(formats.map(format => format.toLowerCase()));
  return selected.size === defaultMusicFormats.size && [...selected].every(format => defaultMusicFormats.has(format))
    ? [] : formats;
}

export interface ConditionPill {
  label: string;
  removeLabel: string;
  remove: () => void;
  /** Where the pill's setting is edited: a panel tab and its field ids. */
  tab: 'conditions' | 'ranking';
  fields: string[];
}

/** One list owns visibility, presentation and removal; ranking preferences aren't filter pills.
 *  `songLength` is the song's own, which a tolerance applies to where no limits are set. */
export function conditionPills(mode: SearchResultMode, conditions: SearchConditions, songLength?: number): ConditionPill[] {
  const { common, track, album, group } = conditions;
  const family = searchModeFamily(mode);
  const pills: ConditionPill[] = [];
  function add(targets: string[], label: string, remove: () => void, removeLabel = `Remove ${label} filter`): void {
    pills.push({ label, removeLabel, remove, tab: 'conditions', fields: targets });
  }

  if (isGroupSearchMode(mode)) {
    // One sharer is every group; only a higher minimum filters.
    if ((group.minShares ?? 0) > 1) add(['minShares'], `≥${group.minShares} sharers`, () => { group.minShares = null; }, 'Remove minimum sharers filter');
    if (group.lengthTolerance && group.lengthTolerance !== 3)
      add(['groupLengthTolerance'], `group ±${group.lengthTolerance}s`, () => { group.lengthTolerance = 3; }, 'Reset grouping tolerance');
  }
  for (const format of visibleFormatPills(mode, common.formats))
    add(['formats'], conditionText(fields.formats.conditions.short, [format]), () => { common.formats = common.formats.filter(item => item !== format); }, `Remove ${format} format`);

  for (const { conditions: { short } } of [fields.minBitrate, fields.minSampleRate, fields.minBitDepth]) {
    const [min, max] = short.ends;
    if (common[min]) add([min], boundsText(short, common[min], null), () => { common[min] = null; });
    if (common[max]) add([max], boundsText(short, null, common[max]), () => { common[max] = null; });
  }
  if (family !== 'generic' && common.strictArtist) add(['strictArtist'], fields.strictArtist.conditions.short.name, () => { common.strictArtist = false; });
  if (common.rejectUnknownMetadata) add(['rejectUnknownMetadata'], fields.rejectUnknownMetadata.conditions.short.name, () => { common.rejectUnknownMetadata = false; });

  if (family === 'track') {
    if (track.strictTitle) add(['strictTitle'], fields.strictTitle.conditions.short.name, () => { track.strictTitle = false; });
    const length = lengthText(track) ?? (songLength && track.lengthTolerance != null ? lengthText({ ...track, minLength: songLength, maxLength: songLength }) : null);
    if (length) add(['length', ...lengthFields], length, () => clearLength(track));
  } else if (family === 'album') {
    if (album.strictAlbum) add(['strictAlbum'], fields.strictAlbum.conditions.short.name, () => { album.strictAlbum = false; });
    const tracks = fields.minTrackCount.conditions.short;
    if (album.minTrackCount != null && album.minTrackCount === album.maxTrackCount)
      add(['trackCount', 'minTrackCount', 'maxTrackCount'], boundsText(tracks, album.minTrackCount, album.maxTrackCount), () => { album.minTrackCount = null; album.maxTrackCount = null; });
    else {
      if (album.minTrackCount) add(['minTrackCount'], boundsText(tracks, album.minTrackCount, null), () => { album.minTrackCount = null; });
      if (album.maxTrackCount) add(['maxTrackCount'], boundsText(tracks, null, album.maxTrackCount), () => { album.maxTrackCount = null; });
    }
    for (const title of album.requiredTrackTitles)
      add(['requiredTrackTitles'], conditionText(fields.requiredTrackTitles.conditions.short, [title]), () => { album.requiredTrackTitles = album.requiredTrackTitles.filter(item => item !== title); });
    if (album.strictAlbumQuality) add(['strictAlbumQuality'], fields.strictAlbumQuality.conditions.short.name, () => { album.strictAlbumQuality = false; });
  }

  if (common.excludeLocked) add(['excludeLocked'], fields.excludeLocked.conditions.short.name, () => { common.excludeLocked = false; }, 'Remove locked files filter');
  for (const field of ['allowedUsers', 'bannedUsers'] as const)
    if (common[field].trim()) add([field], conditionText(fields[field].conditions.short, common[field]), () => { common[field] = ''; });
  return pills;
}

/** What a section of conditions changes from `defaults`, in words. */
export function changedConditions(values: SearchConditions, defaults: SearchConditions, section: ConditionsSection): string[] {
  const side = section === 'ranking' ? 'ranking' : 'conditions';
  const held = (conditions: SearchConditions): Record<string, Parameters<typeof conditionText>[1]> => {
    const { common, track, album } = side === 'ranking' ? conditions.ranking : conditions;
    return { ...common, ...track, ...album, ...(side === 'ranking' ? { preferCommonTrackCount: conditions.ranking.preferCommonTrackCount } : {}) };
  };
  const now = held(values), was = held(defaults);
  const changed = (field: string) => JSON.stringify(now[field]) !== JSON.stringify(was[field]);
  return Object.entries<SearchConfigFieldDefinition>(fields).flatMap(([field, definition]) => {
    if (lengthFields.some(name => name === field))
      return field === lengthFields[0] && lengthFields.some(changed) ? [lengthWording(side === 'ranking' ? values.ranking.track : values.track)] : [];
    const short = definition[side]?.short;
    const [first, last] = short?.ends ?? [field, field];
    // A range is named once, at its lower end.
    if (!short || !(field in now) || field !== first || !changed(first) && !changed(last)) return [];
    return [short.ends ? boundsText(short, now[first] as number | null, now[last] as number | null) : conditionText(short, now[field]!)];
  });
}

export type PreferenceCondition = Schema<'SearchPreferenceCondition'>;

// The daemon's ranking order. One Username condition covers both user lists,
// which rank at different places: downranked users first, preferred users above audio quality.
type RankingSlot = PreferenceCondition | 'PreferredUsers';
const rankingOrder: RankingSlot[] = ['Username', 'Title', 'Album', 'Artist', 'Length', 'PreferredUsers', 'Format', 'Bitrate', 'SampleRate', 'BitDepth', 'ExcludeLocked'];

/** A ranking preference's wording and setting; `set` is false once the preference is turned off here, before the results catch up. */
function rankingPreference(condition: RankingSlot, conditions: SearchConditions): { pill: string; missed: string; remove: () => void; fields: string[]; set: boolean } {
  const { common, track, album } = conditions.ranking;
  const exact = <K extends 'strictAlbum' | 'strictArtist' | 'strictTitle'>(values: Record<K, boolean>, field: K) => {
    const { name } = fields[field].ranking.short;
    return { set: values[field], fields: [field], pill: `prefer ${name}`, missed: `no ${name}`, remove: () => { values[field] = false; } };
  };
  const quality = ({ ranking: { short } }: typeof fields.minBitrate | typeof fields.minSampleRate | typeof fields.minBitDepth) => {
    const [min, max] = short.ends;
    const set = [min, max].filter(field => common[field] != null);
    return { set: set.length > 0, fields: set, pill: `prefer ${range(short, common[min], common[max])}`, missed: `other ${short.name}`, remove: () => { common[min] = null; common[max] = null; } };
  };
  const users = (field: 'allowedUsers' | 'bannedUsers') => ({ set: Boolean(common[field].trim()), pill: conditionText(fields[field].ranking.short, common[field]),
    missed: 'other users', remove: () => { common[field] = ''; } });
  switch (condition) {
    case 'Album': return exact(album, 'strictAlbum');
    case 'Artist': return exact(common, 'strictArtist');
    case 'Title': return exact(track, 'strictTitle');
    case 'Format': {
      const formats = common.formats.join('/');
      return { set: common.formats.length > 0, fields: ['formats'], pill: `prefer ${formats}`, missed: `not ${formats}`, remove: () => { common.formats = []; } };
    }
    case 'Bitrate': return quality(fields.minBitrate);
    case 'SampleRate': return quality(fields.minSampleRate);
    case 'BitDepth': return quality(fields.minBitDepth);
    case 'Length': {
      const { short } = fields.lengthTolerance.ranking;
      const set = lengthFields.filter(field => track[field] != null);
      return { set: set.length > 0, fields: ['length', ...set], pill: `prefer ${lengthWording(track)}`, missed: `other ${short.name}`, remove: () => clearLength(track) };
    }
    case 'ExcludeLocked': return { set: common.excludeLocked, fields: ['excludeLocked'], pill: `prefer ${fields.excludeLocked.ranking.short.name}`, missed: 'locked', remove: () => { common.excludeLocked = false; } };
    case 'Username': return { ...users('bannedUsers'), fields: ['bannedUsers', 'allowedUsers'] };
    case 'PreferredUsers': return { ...users('allowedUsers'), fields: ['allowedUsers'] };
  }
}

/** Ranking preferences, such as those some results miss, as removable pills in ranking order. */
export function rankingPills(configured: readonly PreferenceCondition[], conditions: SearchConditions): ConditionPill[] {
  // A pill goes as soon as its preference is removed here, not when the refreshed results arrive.
  return rankingOrder.filter(slot => configured.includes(slot === 'PreferredUsers' ? 'Username' : slot) && rankingPreference(slot, conditions).set).map(condition => {
    const { pill, remove, fields } = rankingPreference(condition, conditions);
    // The Username condition covers both user lists; its pill is the avoided users alone.
    return { label: pill, removeLabel: `Stop ranking by: ${pill.replace(/^prefer:? /, '')}`, remove, tab: 'ranking' as const, fields: condition === 'Username' ? ['bannedUsers'] : fields };
  });
}

/** The daemon's per-preference miss counts, leaving out preferences no result misses. */
export function missCounts(misses: Schema<'SearchPreferenceMissesDto'>): { condition: PreferenceCondition; count: number }[] {
  return Object.entries(misses)
    .map(([key, count]) => ({ condition: (key.charAt(0).toUpperCase() + key.slice(1)) as PreferenceCondition, count: Number(count) }))
    .filter(miss => miss.count > 0);
}

/** Why results aren't Preferred: how many miss each preference, most common first, and where to edit it. */
export function missedPreferences(misses: readonly { condition: PreferenceCondition; count: number }[], conditions: SearchConditions): { text: string; fields: string[] }[] {
  return [...misses].sort((a, b) => Number(b.count) - Number(a.count)).map(miss => {
    const { missed, fields } = rankingPreference(miss.condition, conditions);
    return { text: `${Number(miss.count).toLocaleString()} ${missed}`, fields };
  });
}
