import { tick } from 'svelte';
import { pressed } from './shortcuts';

function keyboardTargetIsEditing(target: EventTarget | null): boolean {
  return target instanceof Element && Boolean(target.closest(
    'textarea, select, [contenteditable]:not([contenteditable="false"]), [role="textbox"], '
    + 'input:not([type="checkbox"]):not([type="radio"]):not([type="button"]):not([type="submit"]):not([type="reset"])',
  ));
}

/**
 * A modal may be rendered inside a list row. Its events bubble through that row,
 * but they belong to the modal: the row's handlers must not select, open or move on them.
 * A list that is itself in a modal still handles its own.
 */
export function insideModal(target: EventTarget | null, handler: Element): boolean {
  const layer = target instanceof Element ? target.closest('.modal-layer') : null;
  return layer !== null && handler.contains(layer);
}

function keyboardTargetUsesNativeActivation(target: EventTarget | null): boolean {
  if (!(target instanceof Element)) return false;
  return Boolean(target.closest('button, a[href], input, select, textarea, [role="button"], [role="tab"], [role^="menuitem"]'));
}

export function keyboardShortcutsBlocked(event: KeyboardEvent, allowControl = false, allowMeta = false): boolean {
  return event.defaultPrevented || (event.ctrlKey && !allowControl) || (event.metaKey && !allowMeta) || event.altKey
    || keyboardTargetIsEditing(event.target)
    || Boolean(document.querySelector('[role="dialog"][aria-modal="true"], dialog[open], [data-shortcuts-blocked="true"], [popover]:popover-open'));
}

type ApplyRange = (rows: HTMLElement[], selected: boolean) => void;

interface KeyboardListOptions {
  /** Changing scope cancels pending navigation; arriving pages do not. */
  scope: string;
  enabled?: boolean;
  /** Rows/loading state: triggers reconciliation after Svelte renders a page. */
  revision: unknown;
  /** Capture the starting selection once so reversing direction can shrink a range. */
  beginRange?: (additive: boolean) => ApplyRange;
  retrieve?: () => void;
  horizontal?: (direction: -1 | 1) => void;
  loadPage?: (key: string) => void;
  /** The id of a field above the list, such as its filter: Down enters the list, Up from its first row returns. */
  field?: string;
  /** Takes keys only while focus is in the list or its field, for a list that shares its page. */
  contained?: boolean;
}

/** Navigate rendered rows in display order, including branch-local page boundaries.
 * Selection and requests stay with the feature owners. No polling or shadow row list. */
export function keyboardList(root: HTMLElement, initial: KeyboardListOptions) {
  let options = initial;
  let current: HTMLElement | null = null;
  let pending: { item: HTMLElement; page: string; known: Set<string>; extend: boolean } | null = null;
  let anchor: HTMLElement | null = null;
  let applyRange: ApplyRange | undefined;
  let rangeMode: 'select' | 'clear' | 'shrink' = 'select';
  let pointerDown = false;
  // Firefox for Android delivers a tap's focus after its pointerup. Focus that
  // lands on the row the pointer was just released in came from that tap.
  let released: { item: Element | null; at: number } | null = null;
  const pointerFocus = (target: EventTarget | null) => pointerDown || (released !== null
    && performance.now() - released.at < 500 && target instanceof Element
    && target.closest('[data-keyboard-item]') === released.item);
  let disposed = false;
  // A row may already be marked current, such as the open page; the cursor leaves that mark alone.
  let ownsAriaCurrent = false;

  function mark(item: HTMLElement | null, highlight = true): void {
    if (current !== item) {
      current?.classList.remove('keyboard-current');
      if (ownsAriaCurrent) current?.removeAttribute('aria-current');
      current = item;
      ownsAriaCurrent = Boolean(item && !item.hasAttribute('aria-current'));
      if (ownsAriaCurrent) item!.setAttribute('aria-current', 'true');
    }
    current?.classList.toggle('keyboard-current', highlight);
  }

  function focus(item: HTMLElement, first = false): void {
    mark(item);
    // A row that is no control of its own takes focus at its first one, such as a username.
    const target = item.querySelector<HTMLElement>('[data-keyboard-focus]')
      ?? (item.matches('[tabindex], button, a[href]') ? item : item.querySelector<HTMLElement>('button, a[href], [tabindex="0"]')) ?? item;
    target.focus({ preventScroll: true });
    if (first && !options.contained) root.closest('.page-content')?.scrollTo({ top: 0 });
    else item.scrollIntoView({ block: 'nearest', inline: 'nearest' });
  }

  // Rows in a hidden page or closed panel stay in the document but take no box.
  const shown = (item: HTMLElement) => item.getClientRects().length > 0;
  const candidates = () => [...root.querySelectorAll<HTMLElement>('[data-keyboard-item], [data-keyboard-page]')];
  const entries = () => candidates().filter(shown);

  /** The shown row after or before the current one, measuring only the rows it passes. */
  function neighbour(direction: 1 | -1): { row: HTMLElement; first: boolean } | null {
    const all = candidates();
    const from = current && shown(current) ? all.indexOf(current) : -1;
    for (let index = from < 0 ? (direction > 0 ? 0 : all.length - 1) : from + direction; index >= 0 && index < all.length; index += direction) {
      const row = all[index]!;
      // Up walks loaded rows; only Down requests more at a page boundary.
      if (direction < 0 && row.dataset.keyboardPage !== undefined) continue;
      if (!shown(row)) continue;
      let before = index - 1;
      while (before >= 0 && !shown(all[before]!)) before--;
      return { row, first: before < 0 };
    }
    return null;
  }

  function selectionControl(row: HTMLElement): HTMLElement | null {
    return row.hasAttribute('data-range-disabled') ? null
      : row.querySelector<HTMLElement>('input[type="checkbox"], button[data-range-toggle]');
  }

  function checked(row: HTMLElement): boolean {
    return Boolean(selectionControl(row)?.matches(':checked:not(:indeterminate), [aria-pressed="true"]'));
  }

  function startAt(item: HTMLElement | null): void {
    anchor = item;
    applyRange = undefined;
    rangeMode = 'select';
  }

  /**
   * Returns whether the range selects its rows; otherwise it clears them.
   * `rows` may hold hidden rows: only those inside the range are measured, so a step costs its range, not the list.
   */
  function extendTo(item: HTMLElement, rows: HTMLElement[], keyboard: boolean): boolean {
    if (!keyboard && rangeMode === 'shrink') startAt(current);
    const usable = (row: HTMLElement | null): row is HTMLElement => Boolean(row && rows.includes(row) && shown(row));
    if (!usable(anchor)) startAt(usable(current) ? current : item);
    const origin = anchor ?? item;
    const start = rows.indexOf(origin), end = rows.indexOf(item);
    // Reaching a checked row from an unchecked one clears the rows between, as does a click that starts on one.
    // From a checked edge, the keys leave the new cursor checked as the block shrinks.
    if (!applyRange && checked(item)) {
      if (keyboard && start === end) return true; // First key only places the cursor on an already checked row.
      if (!checked(origin) || start === end) rangeMode = 'clear';
      else if (keyboard) rangeMode = 'shrink';
    }
    const selects = rangeMode === 'select';
    const omit = rangeMode === 'shrink' ? item : rangeMode === 'clear' && !checked(origin) ? anchor : null;
    const range = rows.slice(Math.min(start, end), Math.max(start, end) + 1)
      .filter(row => row.hasAttribute('data-keyboard-item') && !row.hasAttribute('data-range-disabled')
        && row !== omit && shown(row));
    if (!range.length && !applyRange) return selects;
    applyRange ??= options.beginRange?.(true);
    applyRange?.(range, selects);
    if (!selects && start === end) startAt(item);
    return selects;
  }

  function isPageControl(target: EventTarget | null): boolean {
    return target instanceof Element && root.contains(target) && Boolean(target.closest('[data-keyboard-page]'));
  }

  function clickRow(event: MouseEvent): HTMLElement | null {
    if (!options.beginRange || options.enabled === false || !(event.target instanceof Element) || !root.contains(event.target)
      || insideModal(event.target, root)) return null;
    const control = event.target.closest('input, button, label, a, select, textarea, [role="button"]');
    if (control && !control.matches('input[type="checkbox"], label, [data-range-toggle], [data-keyboard-disclosure]')) return null;
    const row = event.target.closest<HTMLElement>('[data-keyboard-item]');
    return row?.hasAttribute('data-range-disabled') ? null : row;
  }

  function mousedown(event: MouseEvent): void {
    if (event.shiftKey && clickRow(event)) event.preventDefault(); // Avoid selecting row text.
  }

  function click(event: MouseEvent): void {
    if (insideModal(event.target, root)) return;
    pending = null;
    const row = clickRow(event);
    if (!row) {
      if (!isPageControl(event.target)) startAt(null);
      return;
    }
    const additive = event.ctrlKey || event.metaKey;
    if (event.shiftKey) {
      const box = event.target instanceof HTMLInputElement ? event.target : null;
      // The click has already flipped the box it is on: the range starts from the row as it was.
      if (box) box.checked = !box.checked;
      const selected = extendTo(row, candidates(), false);
      if (box) {
        // A cancelled checkbox click rolls back checked *after* our render.
        // Accept its activation and consume the single-row change instead.
        box.checked = selected;
        box.addEventListener('change', change => change.stopImmediatePropagation(), { once: true });
      }
    } else {
      startAt(row);
      const target = event.target as Element;
      // Keep explicit selection controls and plain folder disclosures native.
      if (event.detail === 0 || target.closest('input, [data-range-toggle]')
        || (!additive && target.closest('button[aria-expanded], [data-keyboard-disclosure-area]'))) {
        mark(row, event.detail === 0);
        return;
      }
      // A click toggles the row like its checkbox; it never clears other rows.
      selectionControl(row)?.click();
    }
    if (!(event.target instanceof HTMLInputElement)) event.preventDefault();
    event.stopPropagation();
    mark(row, false);
    row.focus({ preventScroll: true });
  }

  function focusIn(event: FocusEvent): void {
    const item = event.target instanceof Element ? event.target.closest<HTMLElement>('[data-keyboard-item]') : null;
    // Moving focus elsewhere while a page loads must not let its response steal focus.
    if (pending && item !== pending.item) pending = null;
    if (!pointerFocus(event.target) && item && root.contains(item)) {
      if (item !== current) { startAt(item); mark(item); }
    } else if (current && !current.contains(event.target as Node)) {
      if (!pointerFocus(event.target) && !isPageControl(event.target)) startAt(null);
      mark(null);
    }
  }

  function pointerdown(event: PointerEvent): void {
    pointerDown = true;
    if (!clickRow(event) && !isPageControl(event.target)) startAt(null);
    if (current && event.target instanceof Node && !current.contains(event.target)) {
      pending = null;
      if (document.activeElement instanceof HTMLElement && current.contains(document.activeElement)) document.activeElement.blur();
      mark(null);
    }
  }

  function pointerup(event: PointerEvent): void {
    pointerDown = false;
    const item = event.target instanceof Element ? event.target.closest('[data-keyboard-item]') : null;
    released = item ? { item, at: performance.now() } : null;
  }

  const fieldElement = () => options.field ? document.getElementById(options.field) : null;
  // Measure only from the end it starts at, as `neighbour` does: lists can hold thousands of rows.
  const isRow = (row: HTMLElement) => row.dataset.keyboardItem !== undefined && shown(row);
  const firstRow = () => candidates().find(isRow);
  function lastRow(): HTMLElement | undefined {
    const all = candidates();
    for (let index = all.length - 1; index >= 0; index--) if (isRow(all[index]!)) return all[index];
    return undefined;
  }

  function keydown(event: KeyboardEvent): void {
    released = null;
    if (options.enabled === false || event.defaultPrevented || event.isComposing) return;
    const field = fieldElement();
    if (field && event.target === field) {
      const row = event.key === 'ArrowDown' && !event.shiftKey && !event.ctrlKey && !event.metaKey && !event.altKey ? firstRow() : null;
      if (row) { event.preventDefault(); pending = null; startAt(row); focus(row, true); }
      return;
    }
    if (options.contained && (!(event.target instanceof Node && root.contains(event.target)) || keyboardTargetIsEditing(event.target))) return;
    const arrow = event.key === 'ArrowDown' || event.key === 'ArrowUp';
    const extend = Boolean(options.beginRange && event.shiftKey && arrow);
    // The key test first: the blocked check searches the whole page.
    const retrieve = pressed(event, 'retrieveFolders');
    if (!arrow && !retrieve && !['Escape', 'ArrowLeft', 'ArrowRight', 'Enter', 'Tab', ' ', 'Home', 'End'].includes(event.key)) return;
    // A contained list takes its keys even in a dialog, since focus is in it.
    if (options.contained ? (event.ctrlKey && !extend) || (event.metaKey && !extend) || event.altKey
      : keyboardShortcutsBlocked(event, extend, extend)) return;
    // In a dialog, Escape is the dialog's to close it.
    if (event.key === 'Escape' && current && !document.querySelector('[role="menu"]') && !root.closest('[role="dialog"]')) {
      event.preventDefault();
      pending = null;
      startAt(null);
      if (document.activeElement instanceof HTMLElement && current.contains(document.activeElement)) document.activeElement.blur();
      mark(null);
    } else if ((event.key === 'Home' || event.key === 'End') && current && !event.shiftKey) {
      const row = event.key === 'Home' ? firstRow() : lastRow();
      if (!row) return;
      event.preventDefault();
      pending = null;
      startAt(row);
      focus(row, event.key === 'Home');
    } else if (arrow) {
      const found = neighbour(event.key === 'ArrowDown' ? 1 : -1);
      if (!found && event.key === 'ArrowUp' && current && !extend && field) {
        event.preventDefault();
        pending = null;
        startAt(null);
        mark(null);
        field.focus();
        return;
      }
      if (!found) return;
      const next = found.row;
      event.preventDefault();
      if (next.dataset.keyboardPage !== undefined) {
        if (pending || next.dataset.loading === 'true' || next.dataset.failed === 'true' || !current) return;
        pending = { item: current, page: next.dataset.keyboardPage, extend,
          known: new Set(candidates().flatMap(row => row.dataset.keyboardItem === undefined ? [] : [row.dataset.keyboardItem])) };
        options.loadPage?.(pending.page);
      } else {
        pending = null;
        if (extend) extendTo(next, candidates(), true);
        else startAt(next);
        focus(next, found.first);
      }
    } else if ((event.key === 'ArrowLeft' || event.key === 'ArrowRight') && options.horizontal) {
      pending = null;
      event.preventDefault();
      options.horizontal(event.key === 'ArrowRight' ? 1 : -1);
    } else if (!event.shiftKey && (event.key === 'ArrowLeft' || event.key === 'ArrowRight' || event.key === 'Enter')) {
      const disclosure = current?.querySelector<HTMLButtonElement>('button[data-keyboard-disclosure]');
      if (!disclosure) return;
      event.preventDefault();
      pending = null;
      if (!event.repeat) disclosure.click();
    } else if (event.key === 'Tab' && !event.shiftKey && event.target === current) {
      const control = current?.querySelector<HTMLElement>('button:not([disabled]), input:not([disabled]), a[href], [tabindex="0"]');
      if (control) { event.preventDefault(); control.focus(); }
    } else if (!event.repeat && event.key === ' ' && current && options.beginRange
      && !keyboardTargetUsesNativeActivation(event.target)) {
      event.preventDefault();
      startAt(current);
      selectionControl(current)?.click();
    } else if (!event.repeat && retrieve && options.retrieve) {
      event.preventDefault();
      options.retrieve();
    }
  }

  root.addEventListener('click', click, true);
  root.addEventListener('mousedown', mousedown);
  window.addEventListener('keydown', keydown);
  window.addEventListener('focusin', focusIn);
  window.addEventListener('pointerdown', pointerdown);
  window.addEventListener('pointerup', pointerup);
  window.addEventListener('pointercancel', pointerup);
  return {
    update(next: KeyboardListOptions) {
      if (next.scope !== options.scope || next.enabled === false) { pending = null; mark(null); startAt(null); }
      if (!next.beginRange) startAt(null);
      options = next;
      // A page can arrive through HTTP or a replacement live snapshot. Reconcile
      // after rendering, and advance only if the user is still on its prior row.
      if (!pending && (!current || root.contains(current))) return;
      void tick().then(() => {
        if (disposed) return;
        if (current && !root.contains(current)) { mark(null); pending = null; }
        if (!pending) return;
        const rows = entries();
        const page = rows.find(row => row.dataset.keyboardPage === pending!.page);
        if (page?.dataset.loading === 'true') return;
        if (page?.dataset.failed === 'true') { pending = null; return; }
        const isNew = (row: HTMLElement) => row.dataset.keyboardItem !== undefined
          && !pending!.known.has(row.dataset.keyboardItem);
        // Shares place files before child folders, so a branch's next file page
        // may insert before the old boundary row. Prefer continuation after the
        // cursor, otherwise focus the first newly loaded row in that branch.
        const nextRow = rows.slice(rows.indexOf(pending.item) + 1).find(isNew) ?? rows.find(isNew);
        const continuation = pending;
        pending = null;
        if (nextRow) {
          if (continuation.extend && options.beginRange) extendTo(nextRow, rows, true);
          else startAt(nextRow);
          focus(nextRow);
        }
      });
    },
    destroy() {
      disposed = true;
      root.removeEventListener('click', click, true);
      root.removeEventListener('mousedown', mousedown);
      window.removeEventListener('keydown', keydown);
      window.removeEventListener('focusin', focusIn);
      window.removeEventListener('pointerdown', pointerdown);
      window.removeEventListener('pointerup', pointerup);
      window.removeEventListener('pointercancel', pointerup);
    },
  };
}

interface ResultListOptions {
  /** The id of the field whose text the list shows results for. */
  field: string;
  /** The shown results: the cursor returns to the first when they change with the field's text. */
  revision: unknown;
}

/**
 * The results a filter field lists below it, as a suggestion list: while the field has focus,
 * the first shown result is current, the arrows move through them and Enter opens the current
 * one. Results are the root's `[data-result]` elements; Enter clicks a result's
 * `[data-keyboard-focus]`, its first control, or the result itself.
 */
export function resultList(root: HTMLElement, initial: ResultListOptions) {
  let options = initial;
  let current: HTMLElement | null = null;
  let text: string | null = null;
  let disposed = false;
  const field = () => document.getElementById(options.field) as HTMLInputElement | null;
  // Every result is shown: no layout is measured, whatever their number.
  const results = () => [...root.querySelectorAll<HTMLElement>('[data-result]')];

  function show(item: HTMLElement | null): void {
    current?.classList.remove('result-current');
    current = item;
    current?.classList.add('result-current');
    current?.scrollIntoView({ block: 'nearest' });
  }
  /** Keeps the current result while it is shown and the text is unchanged; otherwise the first. */
  function reconcile(): void {
    const input = field();
    if (!input || document.activeElement !== input) { show(null); text = null; return; }
    const shown = results();
    if (input.value !== text || !current || !shown.includes(current)) show(shown[0] ?? null);
    else current.classList.add('result-current');
    text = input.value;
  }
  function keydown(event: KeyboardEvent): void {
    if (event.target !== field() || event.defaultPrevented || event.isComposing
      || event.altKey || event.ctrlKey || event.metaKey || event.shiftKey) return;
    const shown = results();
    if (!shown.length) return;
    if (event.key === 'ArrowDown' || event.key === 'ArrowUp') {
      event.preventDefault();
      const index = current ? shown.indexOf(current) : -1;
      show(shown[(index + (event.key === 'ArrowDown' ? 1 : shown.length - 1) + (index < 0 && event.key === 'ArrowUp' ? 1 : 0)) % shown.length]!);
    } else if (event.key === 'Enter' && current && shown.includes(current)) {
      event.preventDefault();
      const target = current.querySelector<HTMLElement>('[data-keyboard-focus]')
        ?? (current.matches('button, a[href]') ? current : current.querySelector<HTMLElement>('button, a[href], [role="button"]')) ?? current;
      target.click();
      // Chosen: the field lets go, unless choosing moved focus on, as into a menu.
      if (document.activeElement === event.target) (event.target as HTMLElement).blur();
    }
  }
  const focusChange = () => queueMicrotask(() => { if (!disposed) reconcile(); });
  document.addEventListener('keydown', keydown, true);
  document.addEventListener('focusin', focusChange);
  document.addEventListener('focusout', focusChange);
  return {
    update(next: ResultListOptions) {
      options = next;
      void tick().then(() => { if (!disposed) reconcile(); });
    },
    destroy() {
      disposed = true;
      show(null);
      document.removeEventListener('keydown', keydown, true);
      document.removeEventListener('focusin', focusChange);
      document.removeEventListener('focusout', focusChange);
    },
  };
}
