import type { MenuPlace } from './anchored-menu';
import { copyText } from './clipboard';
import { notify } from './notifications.svelte';

/** One line of a menu: an action, or a further menu of them. */
export type MenuEntry =
  | { label: string; onselect: () => void; disabled?: boolean; danger?: boolean; checked?: boolean; testId?: string }
  | { label: string; items: MenuEntries; testId?: string };
/** Lines in order. `'-'` rules off a group; anything falsy is left out, so a line can be conditional. */
export type MenuEntries = readonly (MenuEntry | '-' | false | null | undefined)[];

interface ShownMenu {
  entries: (MenuEntry | '-')[];
  at: MenuPlace;
  /** The element the menu was opened from, where it has one: a second press on it closes the menu. */
  trigger: HTMLElement | null;
  /** At least as wide as the trigger. */
  fill: boolean;
  /** Takes the keyboard back when Escape closes the menu. */
  focused: HTMLElement | null;
}

/** The app's one free-standing menu: a row's context menu, or the menu of a control that is not a button. */
export const menu = $state<{ shown: ShownMenu | null }>({ shown: null });

/** Drops what is left out, and the rules that would then begin, end or double up. */
export function menuLines(entries: MenuEntries): (MenuEntry | '-')[] {
  const kept: (MenuEntry | '-')[] = [];
  for (const entry of entries) {
    if (!entry || (entry !== '-' && 'items' in entry && !menuLines(entry.items).length)) continue;
    if (entry === '-' && (!kept.length || kept.at(-1) === '-')) continue;
    kept.push(entry);
  }
  if (kept.at(-1) === '-') kept.pop();
  return kept;
}

/** Opens the menu at a point or below an element, as wide as it with `fill`; on the element it is already open from, closes it. */
export function showMenu(entries: MenuEntries, at: HTMLElement | { x: number; y: number }, fill = false): void {
  const trigger = at instanceof HTMLElement ? at : null;
  if (trigger && menu.shown?.trigger === trigger) { menu.shown = null; return; }
  const shown = menuLines(entries);
  const place = trigger ?? { getBoundingClientRect: () => new DOMRect((at as { x: number }).x, (at as { y: number }).y, 0, 0) };
  menu.shown = shown.length ? { entries: shown, at: place, trigger, fill, focused: document.activeElement instanceof HTMLElement ? document.activeElement : null } : null;
}

export function closeMenu(refocus = false): void {
  const focused = menu.shown?.focused;
  menu.shown = null;
  if (refocus && focused?.isConnected) focused.focus();
}

// Elements with a context menu, by the action below. One pair of window listeners
// (ContextMenu.svelte) serves them all, so a long list costs a map entry a row.
const providers = new WeakMap<Element, MenuProvider>();
/** The lines for a press on `target`, an element inside the one that declared the menu. */
type MenuProvider = (target: Element) => MenuEntries;

/** Gives an element a context menu: right-click, the Menu key, or a long press on a touch screen. */
export function contextMenu(node: HTMLElement, entries: MenuProvider): { update: (next: MenuProvider) => void; destroy: () => void } {
  providers.set(node, entries);
  return { update: next => void providers.set(node, next), destroy: () => void providers.delete(node) };
}

/** Where the browser's own menu serves better: text being written, selected text, and links. */
export function nativeMenuServes(target: EventTarget | null): boolean {
  if (!(target instanceof Element)) return false;
  if (target.closest('textarea, [contenteditable], a[href], input:not([type="checkbox"], [type="radio"], [type="range"], [type="button"], [type="submit"])')) return true;
  const selection = getSelection();
  return Boolean(selection && !selection.isCollapsed && selection.containsNode(target, true));
}

/** The menu of the innermost element around `target` that has one to offer. */
export function contextEntries(target: EventTarget | null): { entries: MenuEntries; owner: HTMLElement } | null {
  if (nativeMenuServes(target)) return null;
  if (!(target instanceof Element)) return null;
  for (let node: Element | null = target; node; node = node.parentElement) {
    const entries = providers.get(node)?.(target);
    if (entries && menuLines(entries).length) return { entries, owner: node as HTMLElement };
  }
  return null;
}

/** A menu line that copies text. */
export function copyEntry(label: string, text: string | null | undefined): MenuEntry | false {
  return Boolean(text) && { label, onselect: () => void copyAndSay(text!) };
}

/** Copies and says so briefly; a failure shows the text to copy by hand. */
export async function copyAndSay(text: string, said = 'Copied'): Promise<void> {
  notify(await copyText(text) ? { key: 'copy', tone: 'success', title: said }
    : { key: 'copy', tone: 'error', title: 'Could not copy', details: [text] });
}
