import { describe, expect, it } from 'vitest';
import { createEmptySearchConditions } from '../src/domains/search/config-state';
import { conditionPills, missedPreferences, rankingPills, visibleFormatPills } from '../src/domains/search/applied-conditions';
import { readSearchConditions, rebaseEdits, replaceConditionsSection, searchConditionsPatch, searchConditionsPatchForFamily, mergeSearchSettings, songLengthSettings } from '../src/domains/search/config-mapping';

describe('resolved search configuration edits', () => {
  it('leaves untouched settings inherited and explicitly clears lists and booleans', () => {
    const before = readSearchConditions({ preferredCond: { formats: { replace: ['mp3'] }, strictTitle: true, minBitrate: 200, excludeLocked: true } });
    expect(before.ranking.common.formats).toEqual(['MP3']);
    expect(searchConditionsPatch('track', before, structuredClone(before))).toEqual({});
    const after = structuredClone(before);
    after.ranking.common.formats = [];
    after.ranking.track.strictTitle = false;
    after.ranking.common.excludeLocked = false;
    after.common.excludeLocked = true;
    expect(conditionPills('track', after).length).toBeGreaterThan(0);
    expect(searchConditionsPatch('track', before, after)).toEqual({ preferredCond: { formats: { replace: [] }, strictTitle: false, excludeLocked: false }, necessaryCond: { excludeLocked: true } });
  });

  it('normalizes format vocabulary without changing exact peer spelling', () => {
    const before = readSearchConditions({ necessaryCond: { allowedUsers: { replace: ['Lee,Jr', ',DJ'] } } });
    const after = structuredClone(before);
    after.common.formats = ['TXT'];
    after.common.allowedUsers += ', PeerA, peera';
    expect(searchConditionsPatch('generic', before, after)).toEqual({ necessaryCond: { formats: { replace: ['txt'] }, allowedUsers: { replace: ['Lee,Jr', ',DJ', 'PeerA', 'peera'] } } });
  });

  it('clears inherited numeric bounds explicitly instead of turning them into inheritance', () => {
    const before = readSearchConditions({ preferredCond: { maxSampleRate: 48000 } });
    const after = structuredClone(before);
    after.ranking.common.maxSampleRate = null;
    expect(searchConditionsPatch('track', before, after)).toEqual({ preferredCond: { clearMaxSampleRate: true } });
    after.ranking.common.maxSampleRate = 44100;
    expect(searchConditionsPatch('track', before, after)).toEqual({ preferredCond: { maxSampleRate: 44100 } });
  });

  it('clears album track bounds and supersedes an older bound patch in the same draft', () => {
    const before = readSearchConditions({ necessaryFolderCond: { minTrackCount: 3 } });
    const after = structuredClone(before);
    after.album.minTrackCount = null;
    const clear = searchConditionsPatch('album', before, after);
    expect(clear).toEqual({ necessaryFolderCond: { clearMinTrackCount: true } });
    expect(mergeSearchSettings({ necessaryFolderCond: { minTrackCount: 4 } }, clear))
      .toEqual({ necessaryFolderCond: { clearMinTrackCount: true } });
    expect(mergeSearchSettings(clear, { necessaryFolderCond: { minTrackCount: 5 } }))
      .toEqual({ necessaryFolderCond: { minTrackCount: 5 } });
  });

  it('uses the supported length-disable sentinel', () => {
    const before = readSearchConditions({ necessaryCond: { lengthTolerance: 3 } });
    const after = structuredClone(before);
    after.track.lengthTolerance = null;
    expect(searchConditionsPatch('track', before, after)).toEqual({ necessaryCond: { lengthTolerance: -1 } });
  });

  it('sets, words and clears length limits for songs only', () => {
    const before = readSearchConditions({});
    const after = readSearchConditions({ necessaryCond: { minLength: 221, maxLength: 345 }, preferredCond: { maxLength: 300 } });
    const patch = { necessaryCond: { minLength: 221, maxLength: 345 }, preferredCond: { maxLength: 300 } };
    expect(searchConditionsPatch('track', before, after)).toEqual(patch);
    expect(searchConditionsPatch('album', before, after)).toEqual({});
    const pill = conditionPills('track', after).find(({ fields }) => fields.includes('minLength'))!;
    expect(pill.fields).toEqual(['length', 'lengthTolerance', 'minLength', 'maxLength']);
    const removed = structuredClone(after);
    conditionPills('track', removed).find(({ fields }) => fields.includes('minLength'))!.remove();
    expect(mergeSearchSettings(patch, searchConditionsPatch('track', after, removed)))
      .toEqual({ necessaryCond: { clearMinLength: true, clearMaxLength: true }, preferredCond: { maxLength: 300 } });
    // A song of one length replaces the limits of one with several.
    const several = songLengthSettings({ length: 342, minLength: 224, maxLength: 342 });
    expect(readSearchConditions(several)).toMatchObject({ track: { minLength: 224, maxLength: 342 }, ranking: { track: { minLength: 342, maxLength: 342 } } });
    const other = readSearchConditions(mergeSearchSettings(several, songLengthSettings({ length: 200 })));
    for (const track of [other.track, other.ranking.track]) expect(track).toMatchObject({ minLength: 200, maxLength: 200 });
    // Without limits, a tolerance filters by the song's own length, which has to show; removing that turns the tolerance off.
    const tolerance = readSearchConditions({ necessaryCond: { lengthTolerance: 3 } });
    expect(conditionPills('track', tolerance)).toHaveLength(0);
    conditionPills('track', tolerance, 200)[0]!.remove();
    expect(tolerance.track.lengthTolerance).toBeNull();
    expect(conditionPills('track', tolerance, 200)).toHaveLength(0);
  });

  it('clears a grouped sharer filter while inheriting an empty grouping tolerance', () => {
    const before = readSearchConditions({ minGroupShares: 2, groupLengthTol: 3 });
    const after = structuredClone(before);
    after.group.minShares = null;
    after.group.lengthTolerance = null;
    expect(searchConditionsPatch('song-groups', before, after))
      .toEqual({ minGroupShares: 1 });
    after.group.lengthTolerance = 5;
    expect(searchConditionsPatch('song-groups', before, after))
      .toEqual({ minGroupShares: 1, groupLengthTol: 5 });
  });

  it('retains existing overrides when another condition changes', () => {
    expect(mergeSearchSettings({ searchTimeout: 5000, necessaryCond: { strictArtist: true } }, { necessaryCond: { formats: { replace: [] } } })).toEqual({ searchTimeout: 5000, necessaryCond: { strictArtist: true, formats: { replace: [] } } });
  });

  it('resets a section to its defaults alone, without sharing them', () => {
    const defaults = readSearchConditions({ necessaryCond: { minBitrate: 200 } });
    const edited = readSearchConditions({ preferredCond: { minBitrate: 320 }, necessaryFolderCond: { minTrackCount: 3, requiredTrackTitles: { replace: ['One'] } } });
    const reset = replaceConditionsSection(edited, 'filtering', defaults);
    expect(reset).toEqual({ ...defaults, ranking: edited.ranking });
    reset.common.minBitrate = null;
    expect(defaults.common.minBitrate).toBe(200);
  });

  it('maps mixed-source song and album controls through the shared sparse patch', () => {
    const before = readSearchConditions({});
    const after = structuredClone(before);
    after.track.strictTitle = true;
    after.album.strictAlbum = true;
    after.album.minTrackCount = 3;
    after.ranking.common.formats = ['FLAC'];
    expect(searchConditionsPatchForFamily('mixed', before, after)).toEqual({
      necessaryCond: { strictTitle: true, strictAlbum: true },
      preferredCond: { formats: { replace: ['flac'] } },
      necessaryFolderCond: { minTrackCount: 3 },
    });
  });

  it('rebases only explicit edits when auto-profile defaults change', () => {
    const before = readSearchConditions({ necessaryCond: { formats: { replace: ['mp3'] }, strictTitle: false } });
    const edited = structuredClone(before);
    edited.common.formats = ['FLAC'];
    const next = readSearchConditions({ necessaryCond: { formats: { replace: ['ogg'] }, strictTitle: true } });
    const rebased = rebaseEdits(before, edited, next);
    expect(rebased.common.formats).toEqual(['FLAC']);
    expect(rebased.track.strictTitle).toBe(true);
  });
});

it('hides only the complete built-in music format set, retaining other filters and generic formats', () => {
  const formats = ['ALAC', 'AAC', 'WAV', 'OPUS', 'M4A', 'OGG', 'FLAC', 'mp3', 'MP3'];
  const conditions = readSearchConditions({ necessaryCond: { formats: { replace: formats } } });
  for (const mode of ['track', 'album', 'song-groups', 'album-groups'] as const) {
    expect(visibleFormatPills(mode, formats)).toEqual([]);
    expect(conditionPills(mode, conditions).length).toBe(0);
  }
  expect(visibleFormatPills('generic', formats)).toEqual(formats);
  expect(conditionPills('generic', conditions).length).toBeGreaterThan(0);
  expect(visibleFormatPills('track', ['FLAC'])).toEqual(['FLAC']);
  expect(visibleFormatPills('album', formats.slice(1))).toEqual(formats.slice(1));
  expect(visibleFormatPills('album', [...formats, 'M4B'])).toEqual([...formats, 'M4B']);
  conditions.group.minShares = 1;
  expect(conditionPills('album-groups', conditions).length).toBe(0);
  conditions.group.minShares = 2;
  expect(conditionPills('album-groups', conditions).length).toBeGreaterThan(0);
  expect(conditionPills('track', conditions).length).toBe(0);
  conditions.common.minBitrate = 256;
  expect(conditionPills('track', conditions).length).toBeGreaterThan(0);
});


it('shows the ranking preferences the daemon applies, and removing one turns that preference off', () => {
  const conditions = readSearchConditions({ preferredCond: { formats: { replace: ['flac'] }, strictAlbum: true, excludeLocked: true,
    allowedUsers: { replace: ['friend'] }, bannedUsers: { replace: ['flaky'] } } });
  // Ranking order: downranked users, matching, preferred users, then audio quality.
  expect(rankingPills(['Format', 'Album', 'Username'], conditions).map(pill => pill.fields[0]))
    .toEqual(['bannedUsers', 'strictAlbum', 'allowedUsers', 'formats']);
  const pills = rankingPills(['Format', 'Album'], conditions);
  expect(pills).toHaveLength(2);
  for (const pill of pills) pill.remove();
  expect(conditions.ranking.common.formats).toEqual([]);
  expect(conditions.ranking.album.strictAlbum).toBe(false);
  expect(conditions.ranking.common.excludeLocked).toBe(true);
  const summary = missedPreferences([{ condition: 'Album', count: 12 }, { condition: 'Format', count: 31 }], conditions);
  expect(summary.map(line => line.text.match(/\d+/)?.[0])).toEqual(['31', '12']);
  expect(summary.map(line => line.fields)).toEqual([['formats'], ['strictAlbum']]);
});

it('keeps required, preferred and separate draft values independent', () => {
  const first = createEmptySearchConditions(), second = createEmptySearchConditions();
  first.common.formats.push('FLAC');
  first.track.strictTitle = true;
  first.album.strictAlbum = true;
  expect(first.ranking).toEqual(second.ranking);
  expect(second.common.formats).toEqual([]);
  expect(second.track.strictTitle).toBe(false);
  expect(second.album.strictAlbum).toBe(false);
});

it.each(['generic', 'track', 'album', 'song-groups', 'album-groups'] as const)(
  'removes visible %s filters without changing ranking or unrelated conditions', mode => {
    const conditions = readSearchConditions({
      necessaryCond: { formats: { replace: ['flac', 'mp3'] }, minBitrate: 256, excludeLocked: true, strictArtist: true, strictTitle: true, strictAlbum: true },
      preferredCond: { formats: { replace: ['mp3'] }, excludeLocked: true },
      necessaryFolderCond: { requiredTrackTitles: { replace: ['One', 'Two'] } },
      minGroupShares: 2, groupLengthTol: 5,
    });
    const ranking = structuredClone(conditions.ranking);
    const pills = conditionPills(mode, conditions);
    for (const [i, pill] of pills.entries()) {
      pill.remove();
      expect(conditionPills(mode, conditions)).toHaveLength(pills.length - i - 1);
    }
    expect(conditions.ranking).toEqual(ranking);
    if (mode === 'generic') expect(conditions.common.strictArtist).toBe(true);
    if (mode === 'track' || mode === 'song-groups') {
      expect(conditions.album.requiredTrackTitles).toEqual(['One', 'Two']);
      expect(conditions.track.lengthTolerance).toBeNull();
    }
  },
);
