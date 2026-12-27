import type { AlbumSearchConditions, AlbumSearchRanking, CommonSearchConditions, CommonSearchRanking, SearchRankingPreferences, TrackSearchConditions, TrackSearchRanking } from './config-state';
import type { SearchResultMode } from './model';
import type { Schema } from '../../api/types';

export type SearchConfigTab = 'conditions' | 'ranking';
export type SearchConfigRelationship = 'paired' | 'partial' | 'conditions-only' | 'ranking-only';

type ConditionField = keyof (CommonSearchConditions & TrackSearchConditions & AlbumSearchConditions);

/** A condition in a few words, for the pills over results and the rows of settings. */
export interface ShortWording {
  /** Said alone of a switch, else before the value. */
  name: string;
  value?: (value: number) => string;
  unit?: string;
  /** When nothing is set; `any <name>` unless given. */
  none?: string;
  /** The fields of a range's lower and upper end, which are named together. */
  ends?: readonly [ConditionField, ConditionField];
}

export interface SearchConfigSideDefinition {
  label: string;
  short?: ShortWording;
  section: 'quality' | 'matching' | 'peers' | 'album-structure' | 'grouping';
  help?: readonly string[];
}

export interface SearchConfigFieldDefinition {
  id: string;
  modes: readonly SearchResultMode[] | 'all';
  relationship: SearchConfigRelationship;
  conditions?: SearchConfigSideDefinition;
  ranking?: SearchConfigSideDefinition;
}

const artistMatchHelp = [
  'The artist’s whole name must appear in the path in one piece, with a boundary character on each side, like a space or punctuation such as - . , ( ) [ ].',
  '“Joe Yamanaka” matches “Joe Yamanaka - Best” but not “Joe Hisaishi - Yamanaka Theme”. Casing and accents are ignored.',
] as const;

const titleMatchHelp = [
  'The track title must appear in the file name with a boundary on each side: punctuation such as - . , ( ) [ ], or the start or end of the name. A space alone is not a boundary, except after a number such as a track number.',
  'For “Song name”, “01 Song name” and “Artist - Song name (Live)” match, but “Song name II” does not. Casing and accents are ignored.',
] as const;

const albumMatchHelp = [
  'The album name must appear in the folder path with a boundary character on each side, like - . , ( ) [ ]. Unlike the artist match, a space alone is not a boundary, except after a number such as a year.',
  'For “Ashita no Joe”, “Artist - Ashita no Joe [FLAC]” and “1980 Ashita no Joe” match, but “Ashita no Joe 2 Soundtrack” does not. Casing and accents are ignored.',
] as const;

const bitrate = { name: 'bitrate', unit: ' kbps', ends: ['minBitrate', 'maxBitrate'] } as const;
const sampleRate = { name: 'sample rate', ends: ['minSampleRate', 'maxSampleRate'], value: (rate: number) => SEARCH_SAMPLE_RATES.find(({ value }) => value === rate)?.label ?? String(rate) } as const;
const bitDepth = { name: 'bit depth', unit: '-bit', ends: ['minBitDepth', 'maxBitDepth'] } as const;
const tracks = { name: 'tracks', none: 'any track count', ends: ['minTrackCount', 'maxTrackCount'] } as const;
const length = { name: 'length', unit: 's', ends: ['minLength', 'maxLength'] } as const;
const lengthTolerance = { name: 'length', value: (seconds: number) => `±${seconds}`, unit: 's' } as const;

// Every condition a section holds needs its short wording, or a change to it could not be named.
type Worded<Side extends 'conditions' | 'ranking'> = SearchConfigFieldDefinition & Record<Side, SearchConfigSideDefinition & { short: ShortWording }>;
type WordedFields = { [K in ConditionField]: Worded<'conditions'> }
  & { [K in keyof (CommonSearchRanking & TrackSearchRanking & AlbumSearchRanking & Pick<SearchRankingPreferences, 'preferCommonTrackCount'>)]: Worded<'ranking'> };

// TODO: Consider moving some matching and other options to an "advanced" (maybe collapsed) part of the search config panel.
/** Filtering and ranking labels, help and mode coverage for the search configuration panel. */
export const SEARCH_CONFIG_FIELDS = {
  formats: {
    id: 'formats', modes: 'all', relationship: 'paired',
    conditions: { label: 'File extensions', short: { name: 'format' }, section: 'quality' },
    ranking: { label: 'Preferred file extensions', short: { name: 'format' }, section: 'quality' },
  },
  minBitrate: {
    id: 'minBitrate', modes: 'all', relationship: 'paired',
    conditions: { label: 'Min bitrate', short: bitrate, section: 'quality' },
    ranking: { label: 'Min bitrate', short: bitrate, section: 'quality' },
  },
  maxBitrate: {
    id: 'maxBitrate', modes: 'all', relationship: 'paired',
    conditions: { label: 'Max bitrate', short: bitrate, section: 'quality' },
    ranking: { label: 'Max bitrate', short: bitrate, section: 'quality' },
  },
  minSampleRate: {
    id: 'minSampleRate', modes: 'all', relationship: 'paired',
    conditions: { label: 'Min sample rate', short: sampleRate, section: 'quality' },
    ranking: { label: 'Min sample rate', short: sampleRate, section: 'quality' },
  },
  maxSampleRate: {
    id: 'maxSampleRate', modes: 'all', relationship: 'paired',
    conditions: { label: 'Max sample rate', short: sampleRate, section: 'quality' },
    ranking: { label: 'Max sample rate', short: sampleRate, section: 'quality' },
  },
  minBitDepth: {
    id: 'minBitDepth', modes: 'all', relationship: 'paired',
    conditions: { label: 'Min bit depth', short: bitDepth, section: 'quality' },
    ranking: { label: 'Min bit depth', short: bitDepth, section: 'quality' },
  },
  maxBitDepth: {
    id: 'maxBitDepth', modes: 'all', relationship: 'paired',
    conditions: { label: 'Max bit depth', short: bitDepth, section: 'quality' },
    ranking: { label: 'Max bit depth', short: bitDepth, section: 'quality' },
  },
  strictArtist: {
    id: 'strictArtist', modes: ['track', 'album', 'song-groups', 'album-groups'], relationship: 'paired',
    conditions: { label: 'Require exact artist name in path', short: { name: 'exact artist name' }, section: 'matching', help: artistMatchHelp },
    ranking: { label: 'Prefer exact artist name in path', short: { name: 'exact artist name' }, section: 'matching', help: artistMatchHelp },
  },
  strictTitle: {
    id: 'strictTitle', modes: ['track', 'song-groups'], relationship: 'paired',
    conditions: { label: 'Require exact track title in filename', short: { name: 'exact title' }, section: 'matching', help: titleMatchHelp },
    ranking: { label: 'Prefer exact track title in filename', short: { name: 'exact title' }, section: 'matching', help: titleMatchHelp },
  },
  strictAlbum: {
    id: 'strictAlbum', modes: ['album', 'album-groups'], relationship: 'paired',
    conditions: { label: 'Require exact album name in folder path', short: { name: 'exact album name' }, section: 'matching', help: albumMatchHelp },
    ranking: { label: 'Prefer exact album name in folder path', short: { name: 'exact album name' }, section: 'matching', help: albumMatchHelp },
  },
  acceptNoLength: {
    id: 'acceptNoLength', modes: ['track', 'song-groups'], relationship: 'conditions-only',
    conditions: {
      label: 'Accept unknown length', short: { name: 'accept unknown length' }, section: 'matching',
      help: ['This applies when a length is set. Enable this to let a file pass the length check when its peer omits the duration.'],
    },
  },
  lengthTolerance: {
    id: 'lengthTolerance', modes: ['track', 'song-groups'], relationship: 'partial',
    conditions: { label: 'Tolerance', short: lengthTolerance, section: 'matching' },
    ranking: { label: 'Length tolerance', short: lengthTolerance, section: 'matching' },
  },
  length: {
    id: 'length', modes: ['track', 'song-groups'], relationship: 'paired',
    conditions: { label: 'Length', section: 'matching' },
    ranking: { label: 'Length', section: 'matching' },
  },
  minLength: {
    id: 'minLength', modes: ['track', 'song-groups'], relationship: 'paired',
    conditions: { label: 'Min length', short: length, section: 'matching' },
    ranking: { label: 'Min length', short: length, section: 'matching' },
  },
  maxLength: {
    id: 'maxLength', modes: ['track', 'song-groups'], relationship: 'paired',
    conditions: { label: 'Max length', short: length, section: 'matching' },
    ranking: { label: 'Max length', short: length, section: 'matching' },
  },
  allowedUsers: {
    id: 'allowedUsers', modes: 'all', relationship: 'paired',
    conditions: { label: 'Allowed users', short: { name: 'allow', none: 'any user' }, section: 'peers' },
    ranking: { label: 'Preferred users', short: { name: 'prefer', none: 'no preferred users' }, section: 'peers' },
  },
  excludeLocked: {
    id: 'excludeLocked', modes: 'all', relationship: 'paired',
    conditions: { label: 'Hide locked files', short: { name: 'hide locked' }, section: 'peers' },
    ranking: { label: 'Prefer unlocked files', short: { name: 'unlocked' }, section: 'peers' },
  },
  bannedUsers: {
    id: 'bannedUsers', modes: 'all', relationship: 'paired',
    conditions: { label: 'Banned users', short: { name: 'ban', none: 'no banned users' }, section: 'peers' },
    ranking: { label: 'Downranked users', short: { name: 'avoid', none: 'no avoided users' }, section: 'peers' },
  },
  rejectUnknownMetadata: {
    id: 'rejectUnknownMetadata', modes: ['track', 'song-groups', 'album', 'album-groups'], relationship: 'conditions-only',
    conditions: {
      label: 'Reject unknown metadata', short: { name: 'reject unknown metadata' }, section: 'quality',
      help: [
        "Some peers' clients do not report properties such as bitrate. By default, a file with an unknown bitrate is still accepted even when you set a minimum bitrate.",
        'Enable this to reject files when a property you require is unknown. Use with care: This can exclude otherwise valid files because of the client sharing them.',
      ],
    },
  },
  strictAlbumQuality: {
    id: 'strictAlbumQuality', modes: ['album', 'album-groups'], relationship: 'conditions-only',
    conditions: {
      label: 'Every track must meet quality conditions', short: { name: 'all tracks meet quality' }, section: 'quality',
      help: [
        'By default, mixed-quality folders are ranked by coverage. For example, if you require FLAC, a folder with 9 FLAC files and 1 MP3 is still accepted (ranking above a mostly-MP3 folder).',
        'Enable this to require every audio file in the folder to meet your audio quality conditions.',
      ],
    },
  },
  preferCommonTrackCount: {
    id: 'preferCommonTrackCount', modes: ['album', 'album-groups'], relationship: 'ranking-only',
    ranking: { label: 'Prefer the most common track count', short: { name: 'most common track count' }, section: 'album-structure' },
  },
  trackCount: {
    id: 'trackCount', modes: ['album', 'album-groups'], relationship: 'conditions-only',
    conditions: { label: 'Track count', section: 'album-structure' },
  },
  minTrackCount: {
    id: 'minTrackCount', modes: ['album', 'album-groups'], relationship: 'conditions-only',
    conditions: { label: 'Min tracks', short: tracks, section: 'album-structure' },
  },
  maxTrackCount: {
    id: 'maxTrackCount', modes: ['album', 'album-groups'], relationship: 'conditions-only',
    conditions: { label: 'Max tracks', short: tracks, section: 'album-structure' },
  },
  requiredTrackTitles: {
    id: 'requiredTrackTitles', modes: ['album', 'album-groups'], relationship: 'conditions-only',
    conditions: { label: 'Required track title', short: { name: 'contains', none: 'no required tracks' }, section: 'album-structure' },
  },
  minShares: {
    id: 'minShares', modes: ['song-groups', 'album-groups'], relationship: 'conditions-only',
    conditions: { label: 'Minimum sharers', section: 'grouping' },
  },
  groupLengthTolerance: {
    id: 'groupLengthTolerance', modes: ['song-groups', 'album-groups'], relationship: 'conditions-only',
    conditions: { label: 'Grouping tolerance', section: 'grouping' },
  },
} as const satisfies Record<string, SearchConfigFieldDefinition> & WordedFields;

/** Settings named differently from their field. */
const settingFields: Record<string, string> = { acceptMissingProps: 'rejectUnknownMetadata', minGroupShares: 'minShares', groupLengthTol: 'groupLengthTolerance' };

export function modeHasField(mode: SearchResultMode, id: string): boolean {
  const modes = (SEARCH_CONFIG_FIELDS as Record<string, SearchConfigFieldDefinition | undefined>)[id]?.modes ?? 'all';
  return modes === 'all' || modes.includes(mode);
}

/** A search's settings without the conditions, required or preferred, that the panel does not show in this mode. */
export function settingsInMode(settings: Schema<'SearchSettingsPatchDto'>, mode: SearchResultMode): Schema<'SearchSettingsPatchDto'> | undefined {
  const inMode = (values: object): object | undefined => {
    const kept: Record<string, unknown> = {};
    for (const [key, value] of Object.entries(values)) {
      const setting = key.replace(/^clear./, start => start.at(-1)!.toLowerCase());
      if (key.endsWith('Cond') && value) kept[key] = inMode(value);
      else if (modeHasField(mode, settingFields[setting] ?? setting)) kept[key] = value;
      if (kept[key] === undefined) delete kept[key];
    }
    return Object.keys(kept).length ? kept : undefined;
  };
  return inMode(settings);
}

export const SEARCH_AUDIO_FORMATS = ['FLAC', 'MP3', 'OGG', 'OPUS', 'M4A', 'WAV'] as const;
/** Matches Core's Utils.KnownAudioExtensions: the files track and album searches match. */
export const AUDIO_EXTENSIONS: ReadonlySet<string> = new Set(['mp3', 'flac', 'ogg', 'm4a', 'm4b', 'opus', 'wav', 'aac', 'alac',
  'aif', 'aiff', 'ape', 'wv', 'wma', 'dsf', 'mka', 'mpc']);
export const SEARCH_GENERIC_FORMATS = ['PDF', 'EPUB', 'ZIP', 'TXT', 'JPG', 'PNG'] as const;
export const SEARCH_SAMPLE_RATES = [
  { value: 44100, label: '44.1 kHz' },
  { value: 48000, label: '48 kHz' },
  { value: 88200, label: '88.2 kHz' },
  { value: 96000, label: '96 kHz' },
  { value: 176400, label: '176.4 kHz' },
  { value: 192000, label: '192 kHz' },
] as const;
export const SEARCH_BIT_DEPTHS = [16, 24, 32] as const;
