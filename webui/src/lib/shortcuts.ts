/**
 * Every keyboard shortcut the WebUI offers, as Settings → Shortcuts lists them.
 * Handlers match letter, digit and modifier keys through `pressed`, and a unit
 * test rejects such keys written anywhere else, so a shortcut cannot be added
 * without appearing here. Escape, Tab and plain Enter in forms are not listed.
 */

interface KeyCombo {
  /** The character typed, compared without case; or `code`, the physical key. */
  key?: string;
  code?: string;
  ctrl?: boolean;
  meta?: boolean;
  alt?: boolean;
  /** Compared only when given: a character such as `/` may need Shift on some layouts. */
  shift?: boolean;
}

export interface Shortcut {
  /** As shown, one string per alternative. */
  keys: string[];
  description: string;
  /** What `pressed` matches. Without it the keys are handled in context, as in lists. */
  match?: KeyCombo[];
  /** The `aria-keyshortcuts` value of a button this shortcut presses. */
  aria?: string;
}

const digits = Array.from({ length: 9 }, (_, index) => ({ key: String(index + 1) }));

export const shortcuts = {
  openPage: { keys: ['1–9'], description: 'Open a page, numbered as in the sidebar', match: digits },
  focusSearch: { keys: ['/', 'D'], description: 'Focus the search bar', match: [{ key: '/' }, { key: 'd' }] },

  changeSearchMode: { keys: ['↑', '↓', 'Shift+↑', 'Shift+↓'], description: 'Change the search mode, or the user bar’s mode. While suggestions show, hold Shift' },
  splitFields: { keys: ['Alt+S'], description: 'Split the search into artist and title fields, or merge them',
    match: [{ code: 'KeyS', alt: true, shift: false }] },
  selectBothFields: { keys: ['Ctrl+A'], description: 'With one split field fully selected, select both, so Backspace clears the search',
    match: [{ key: 'a', ctrl: true, shift: false }, { key: 'a', meta: true, shift: false }] },
  mergeFields: { keys: ['Backspace'], description: 'In an empty split field, merge the fields' },
  automaticDownload: { keys: ['Ctrl+Enter'], description: 'Run an automatic download of the search or the highlighted suggestion' },
  suggestionInsert: { keys: ['→'], description: 'Show the ways to insert the highlighted suggestion' },
  suggestionArtist: { keys: ['Tab', 'Shift+Tab'], description: 'Insert only the highlighted suggestion’s artist, or only its title' },

  listMove: { keys: ['↑', '↓'], description: 'Move through results, share trees and lists' },
  listExpand: { keys: ['←', '→'], description: 'Collapse or expand the current folder or group' },
  listSelect: { keys: ['Space'], description: 'Select the current row' },
  listRange: { keys: ['Shift+↑', 'Shift+↓', 'Shift+click'], description: 'Select a range of rows' },
  retrieveFolders: { keys: ['R'], description: 'In search results, retrieve the full contents of the selected folders', match: [{ key: 'r' }] },

  downloadSelection: { keys: ['Ctrl+Enter'], description: 'Download the selected files', aria: 'Control+Enter' },
  dialogAction: { keys: ['Ctrl+Enter'], description: 'In a dialog, start or confirm its main action', aria: 'Control+Enter' },
  sendMessage: { keys: ['Ctrl+Enter'], description: 'Send a chat message' },

  // Of the desktop app: what a browser has of its own, and quitting.
  goBack: { keys: ['Alt+←', 'Alt+→'], description: 'Go back or forward' },
  reload: { keys: ['Ctrl+R', 'F5'], description: 'Reload Sockseek’s window', match: [{ key: 'r', ctrl: true }, { key: 'r', meta: true }, { key: 'f5' }] },
  quit: { keys: ['Ctrl+Q'], description: 'Quit Sockseek', match: [{ key: 'q', ctrl: true }] },
} satisfies Record<string, Shortcut>;

export type ShortcutId = keyof typeof shortcuts;

export const shortcutGroups: { title: string; ids: ShortcutId[]; desktop?: true }[] = [
  { title: 'Anywhere', ids: ['focusSearch', 'openPage'] },
  { title: 'Search bar', ids: ['changeSearchMode', 'automaticDownload', 'splitFields', 'selectBothFields', 'mergeFields',
    'suggestionInsert', 'suggestionArtist'] },
  { title: 'Results and lists', ids: ['listMove', 'listExpand', 'listSelect', 'listRange', 'retrieveFolders'] },
  { title: 'Actions', ids: ['downloadSelection', 'dialogAction', 'sendMessage'] },
  { title: 'Window', ids: ['goBack', 'reload', 'quit'], desktop: true },
];

/** Whether the event is one of the shortcut's key combinations, with no other modifier held. */
export function pressed(event: KeyboardEvent, id: ShortcutId): boolean {
  const shortcut: Shortcut = shortcuts[id];
  return shortcut.match?.some(combo =>
    (combo.code ? event.code === combo.code : event.key.toLowerCase() === combo.key)
    && event.ctrlKey === Boolean(combo.ctrl) && event.metaKey === Boolean(combo.meta) && event.altKey === Boolean(combo.alt)
    && (combo.shift === undefined || event.shiftKey === combo.shift)) ?? false;
}
