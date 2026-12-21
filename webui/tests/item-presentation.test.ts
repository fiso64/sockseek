import { describe, expect, it } from 'vitest';
import { audioAttributes, folderNameStart, formatLength } from '../src/domains/presentation/items';

describe('wire audio metadata presentation', () => {
  it('treats omitted, null, and negative fields as absent rather than invalid audio facts', () => {
    expect(audioAttributes({})).toBeUndefined();
    expect(audioAttributes({ bitrate: null, sampleRate: null, bitDepth: null, length: null })).toBeUndefined();
    expect(formatLength(audioAttributes({})?.lengthSeconds)).toBe('—');
    const invalid = Object.freeze({ bitrate: -1, sampleRate: -1, bitDepth: -1, length: -2_147_483_648 });
    expect(audioAttributes(invalid)).toBeUndefined();
    expect(formatLength(audioAttributes(invalid)?.lengthSeconds)).toBe('—');
    expect(invalid.length).toBe(-2_147_483_648);
  });

  it('preserves partial attributes and a real zero duration', () => {
    expect(audioAttributes({ bitrate: 320, sampleRate: 44100, length: 0 })).toEqual({
      bitrateKbps: 320, sampleRateHz: 44100, bitDepth: undefined, lengthSeconds: 0,
    });
    expect(formatLength(audioAttributes({ length: 125 })?.lengthSeconds)).toBe('2:05');
  });
});

describe('folder path highlighting', () => {
  const name = (path: string) => path.slice(folderNameStart(path));
  it('highlights the last folder, or the album with its disc folder', () => {
    expect(name('Music\\Artist\\Album')).toBe('Album');
    expect(name('Music/Artist/Album/CD 2')).toBe('Album/CD 2');
    expect(name('Music\\Artist\\Album\\Disc1')).toBe('Album\\Disc1');
    expect(name('Music\\Artist\\Album\\disk 12')).toBe('Album\\disk 12');
    expect(name('Music\\Artist\\Album\\[Disc One]')).toBe('Album\\[Disc One]');
    expect(name('Music\\Artist\\Album (2CD)\\CD1 - Album')).toBe('Album (2CD)\\CD1 - Album');
    expect(name('Music\\Artist\\Album CD1')).toBe('Album CD1');
    expect(name('Music\\Artist\\Box Set\\CD1 - Album')).toBe('CD1 - Album');
    expect(name('CD1')).toBe('CD1');
    expect(name('Music\\Artist\\CD Collection')).toBe('CD Collection');
  });
});
