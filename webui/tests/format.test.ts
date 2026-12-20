import { setupStep } from '../src/domains/system/setup';
import { expect, it } from 'vitest';
import { formatCount, formatCountWithNoun, formatSpeed } from '../src/app/format';

it('formats integer counts', () => {
  expect(formatCount(9007199254740991)).toBe(9007199254740991n.toLocaleString());
  expect(formatCount(1234)).toBe((1234).toLocaleString());
  expect(formatCount(0)).toBe('0');
});

it('keeps exact large count labels and singular grammar', () => {
  expect(formatCountWithNoun(1, 'file')).toBe('1 file');
  expect(formatCountWithNoun(1, 'directory', 'directories')).toBe('1 directory');
  expect(formatCountWithNoun(2, 'directory', 'directories')).toBe('2 directories');
  expect(formatCountWithNoun(9007199254740991, 'peer')).toBe(`${9007199254740991n.toLocaleString()} peers`);
});

it('formats observed transfer speed with the prototype precision', () => {
  expect(formatSpeed(8_450_000)).toBe('8.45 MB/s');
  expect(formatSpeed(14_800_000)).toBe('14.8 MB/s');
  expect(formatSpeed(400)).toBe('400 B/s');
  expect(formatSpeed(0)).toBeNull();
  expect(formatSpeed(null)).toBeNull();
});

it('keeps a deliberate logout apart from a setup that needs a restart', () => {
  const daemon = (loggedOut: boolean) => ({
    configuration: { restartRequired: true, canRestart: true, setupNeeded: [] },
    soulseekClient: { state: 'Disconnected', flags: [], isReady: false, loggedOut },
  }) as unknown as Parameters<typeof setupStep>[0];
  expect(setupStep(daemon(false))).toBe('restart');
  expect(setupStep(daemon(true))).toBeNull();
});
