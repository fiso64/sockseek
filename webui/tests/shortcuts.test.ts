import { readdirSync, readFileSync } from 'node:fs';
import { join, relative, resolve } from 'node:path';
import { expect, test } from 'vitest';
import { pressed, shortcutGroups, shortcuts, type ShortcutId } from '../src/lib/shortcuts';

const root = resolve(__dirname, '../src');
const sources = (function walk(directory: string): string[] {
  return readdirSync(directory, { withFileTypes: true }).flatMap(entry => entry.isDirectory()
    ? walk(join(directory, entry.name))
    : /\.(ts|svelte)$/.test(entry.name) && entry.name !== 'generated.ts' ? [join(directory, entry.name)] : []);
})(root).filter(file => relative(root, file) !== join('lib', 'shortcuts.ts'))
  .map(file => ({ name: relative(root, file), text: readFileSync(file, 'utf8') }));

// Settings → Keyboard shortcuts lists the registry. A letter, digit or key code
// matched anywhere else would be a shortcut missing from it.
test('letter, digit and key-code shortcuts are matched only through the registry', () => {
  const unregistered = [
    /\.key(?:\.to(?:Lower|Upper)Case\(\))?\s*[!=]==?\s*'[^' ]'/,
    /\.code\s*[!=]==?\s*'(?:Key|Digit)/,
    /\.test\(\s*event\.key\s*\)/,
    /\[[^\]]*'[^' ]'[^\]]*\]\.includes\(\s*event\.key\s*\)/,
  ];
  const found = sources.flatMap(file => file.text.split('\n').flatMap((line, index) =>
    unregistered.some(pattern => pattern.test(line)) ? [`${file.name}:${index + 1}`] : []));
  expect(found, 'Add these shortcuts to src/lib/shortcuts.ts and match them with pressed()').toEqual([]);
});

test('every button shortcut is in the registry', () => {
  const registered = new Set(Object.values(shortcuts).flatMap(shortcut => 'aria' in shortcut ? [shortcut.aria] : []));
  const used = sources.flatMap(file => [...file.text.matchAll(/aria-keyshortcuts="([^"]+)"/g)].map(match => match[1]!));
  expect(used.filter(value => !registered.has(value))).toEqual([]);
});

test('every registered shortcut is listed exactly once', () => {
  const listed = shortcutGroups.flatMap(group => group.ids);
  expect([...listed].sort()).toEqual(Object.keys(shortcuts).sort() as ShortcutId[]);
});

test('a shortcut matches its keys without other modifiers', () => {
  const key = (init: Partial<KeyboardEvent>) =>
    ({ key: '', code: '', ctrlKey: false, metaKey: false, altKey: false, shiftKey: false, ...init }) as KeyboardEvent;
  expect(pressed(key({ key: 'd' }), 'focusSearch')).toBe(true);
  expect(pressed(key({ key: 'D', shiftKey: true }), 'focusSearch')).toBe(true);
  expect(pressed(key({ key: 'd', ctrlKey: true }), 'focusSearch')).toBe(false);
  expect(pressed(key({ key: 'ß', code: 'KeyS', altKey: true }), 'splitFields')).toBe(true);
  expect(pressed(key({ key: 'a', ctrlKey: true }), 'selectBothFields')).toBe(true);
});
