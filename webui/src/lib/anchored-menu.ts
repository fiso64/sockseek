export type AnchoredMenuAlign = 'start' | 'end';

/** Where a menu opens: an element, or anything with a rectangle, such as the point of a click. */
export type MenuPlace = Pick<Element, 'getBoundingClientRect'>;

export interface AnchoredMenuOptions {
  anchor: MenuPlace | null | undefined;
  align?: AnchoredMenuAlign;
  /** Below the anchor (or above, for room), or beside it as a submenu is. */
  side?: 'below' | 'beside';
  gap?: number;
  viewportMargin?: number;
}

function placeMenu(node: HTMLElement, options: AnchoredMenuOptions): void {
  if (typeof window === 'undefined' || !options.anchor) return;
  const gap = options.gap ?? 6;
  const margin = options.viewportMargin ?? 8;
  const anchorRect = options.anchor.getBoundingClientRect();
  const menuRect = node.getBoundingClientRect();
  const viewportWidth = document.documentElement.clientWidth;
  const viewportHeight = document.documentElement.clientHeight;

  if (options.side === 'beside') {
    // To the right, level with the anchor; to the left when the right has no room.
    const right = anchorRect.right + gap;
    const left = right + menuRect.width > viewportWidth - margin && anchorRect.left - menuRect.width - gap >= margin
      ? anchorRect.left - menuRect.width - gap : Math.min(right, Math.max(margin, viewportWidth - menuRect.width - margin));
    const padding = parseFloat(getComputedStyle(node).paddingTop) || 0;
    const top = Math.min(Math.max(anchorRect.top - padding, margin), Math.max(margin, viewportHeight - menuRect.height - margin));
    node.style.left = `${Math.round(left)}px`;
    node.style.top = `${Math.round(top)}px`;
    return;
  }

  const preferredLeft = options.align === 'end'
    ? anchorRect.right - menuRect.width
    : anchorRect.left;
  const left = Math.min(
    Math.max(preferredLeft, margin),
    Math.max(margin, viewportWidth - menuRect.width - margin),
  );

  const below = anchorRect.bottom + gap;
  const above = anchorRect.top - menuRect.height - gap;
  let top = below;
  if (below + menuRect.height > viewportHeight - margin && above >= margin) top = above;
  else top = Math.min(Math.max(below, margin), Math.max(margin, viewportHeight - menuRect.height - margin));

  node.style.left = `${Math.round(left)}px`;
  node.style.top = `${Math.round(top)}px`;
}

/**
 * Positions an anchored popup menu inside the viewport and flips it above the
 * trigger when there is not enough room below. The browser's popover layer keeps
 * it above row stacking contexts and outside ancestor clipping. Components still
 * own open/close state; `menuDismiss` closes on outside clicks and Escape.
 */
export function anchoredMenu(node: HTMLElement, initial: AnchoredMenuOptions) {
  let options = initial;
  let frame = 0;
  node.popover = 'manual';
  node.showPopover();

  const schedule = () => {
    cancelAnimationFrame(frame);
    frame = requestAnimationFrame(() => placeMenu(node, options));
  };

  const observer = typeof ResizeObserver !== 'undefined' ? new ResizeObserver(schedule) : null;
  observer?.observe(node);
  // A dialog that changes size moves the anchor in it.
  const dialog = options.anchor instanceof Element && options.anchor.closest('[role="dialog"]');
  if (dialog) observer?.observe(dialog);
  window.addEventListener('resize', schedule);
  window.addEventListener('scroll', schedule, true);
  placeMenu(node, options);
  schedule();

  return {
    update(next: AnchoredMenuOptions) {
      options = next;
      schedule();
    },
    destroy() {
      cancelAnimationFrame(frame);
      observer?.disconnect();
      window.removeEventListener('resize', schedule);
      window.removeEventListener('scroll', schedule, true);
    },
  };
}

export interface AnchoredPopoverOptions extends AnchoredMenuOptions {
  anchor: HTMLElement | null | undefined;
  /** Minimum useful height before preferring the opposite side of the anchor. */
  minHeight?: number;
}

/** The visible rectangle of the nearest ancestor that scrolls vertically. */
function scrollport(element: Element): DOMRect | null {
  for (let node = element.parentElement; node && node !== document.body; node = node.parentElement) {
    const overflow = getComputedStyle(node).overflowY;
    if (overflow === 'auto' || overflow === 'scroll') return node.getBoundingClientRect();
  }
  return null;
}

function placePopover(node: HTMLElement, options: AnchoredPopoverOptions): void {
  if (typeof window === 'undefined' || !options.anchor) return;
  // Phones show these surfaces as full-screen sheets, positioned by CSS.
  if (window.matchMedia('(max-width: 640px)').matches) {
    for (const property of ['left', 'top', 'max-height']) node.style.removeProperty(property);
    return;
  }
  const gap = options.gap ?? 8;
  const margin = options.viewportMargin ?? 16;
  const minHeight = options.minHeight ?? 220;
  const anchorRect = options.anchor.getBoundingClientRect();
  const viewportWidth = document.documentElement.clientWidth;
  const viewportHeight = document.documentElement.clientHeight;

  const naturalRect = node.getBoundingClientRect();
  const preferredLeft = options.align === 'end'
    ? anchorRect.right - naturalRect.width
    : anchorRect.left;
  const left = Math.min(
    Math.max(preferredLeft, margin),
    Math.max(margin, viewportWidth - naturalRect.width - margin),
  );

  // An anchor scrolled out of view pins the surface at the viewport edge;
  // measure the room from there so the surface never outgrows the viewport.
  // Stay inside the area the anchor scrolls in, below a fixed app header.
  const port = scrollport(options.anchor);
  const topLimit = Math.max(0, port?.top ?? 0) + margin;
  const bottomLimit = Math.min(viewportHeight, port?.bottom ?? viewportHeight) - margin;
  const belowTop = Math.max(topLimit, anchorRect.bottom + gap);
  const belowAvailable = Math.max(0, bottomLimit - belowTop);
  const aboveBottom = Math.min(bottomLimit, anchorRect.top - gap);
  const aboveAvailable = Math.max(0, aboveBottom - topLimit);
  const placeAbove = belowAvailable < minHeight && aboveAvailable > belowAvailable;
  const availableHeight = Math.max(0, placeAbove ? aboveAvailable : belowAvailable);

  node.style.maxHeight = `${Math.floor(availableHeight)}px`;
  const constrainedRect = node.getBoundingClientRect();
  const top = placeAbove
    ? Math.max(topLimit, aboveBottom - constrainedRect.height)
    : belowTop;

  node.style.left = `${Math.round(left)}px`;
  node.style.top = `${Math.round(top)}px`;
}

/**
 * Positions a larger anchored surface (such as a configuration popover) inside
 * the viewport. Unlike compact menus, the surface keeps its preferred side of
 * the anchor when there is useful room and constrains its own height to the
 * remaining viewport so its contents scroll instead of crossing a screen edge.
 */
export function anchoredPopover(node: HTMLElement, initial: AnchoredPopoverOptions) {
  let options = initial;
  let frame = 0;

  const schedule = () => {
    cancelAnimationFrame(frame);
    frame = requestAnimationFrame(() => placePopover(node, options));
  };

  const observer = typeof ResizeObserver !== 'undefined' ? new ResizeObserver(schedule) : null;
  observer?.observe(node);
  window.addEventListener('resize', schedule);
  window.addEventListener('scroll', schedule, true);
  placePopover(node, options);
  schedule();

  return {
    update(next: AnchoredPopoverOptions) {
      options = next;
      schedule();
    },
    destroy() {
      cancelAnimationFrame(frame);
      observer?.disconnect();
      window.removeEventListener('resize', schedule);
      window.removeEventListener('scroll', schedule, true);
      node.style.removeProperty('left');
      node.style.removeProperty('top');
      node.style.removeProperty('max-height');
    },
  };
}

/**
 * Keeps a sticky panel beside a page's content no taller than the room below its
 * top, as `--docked-room`, so its end is in reach wherever the page is scrolled.
 */
export function dockedPanel(node: HTMLElement): () => void {
  let frame = 0;
  const place = () => {
    const bottom = Math.min(document.documentElement.clientHeight, scrollport(node)?.bottom ?? Infinity);
    node.style.setProperty('--docked-room', `${Math.floor(bottom - node.getBoundingClientRect().top)}px`);
  };
  const schedule = () => {
    cancelAnimationFrame(frame);
    frame = requestAnimationFrame(place);
  };
  // Content above the panel, such as wrapping filter pills, moves it without a scroll.
  const observer = new ResizeObserver(schedule);
  for (const sibling of node.parentElement?.parentElement?.children ?? []) observer.observe(sibling);
  window.addEventListener('resize', schedule);
  window.addEventListener('scroll', schedule, true);
  place();
  return () => {
    cancelAnimationFrame(frame);
    observer.disconnect();
    window.removeEventListener('resize', schedule);
    window.removeEventListener('scroll', schedule, true);
    node.style.removeProperty('--docked-room');
  };
}

const menuItemsOf = (node: HTMLElement) =>
  [...node.querySelectorAll<HTMLElement>(':is([role="menuitem"], [role="menuitemradio"], [role="menuitemcheckbox"]):not(:disabled)')]
    .filter(item => item.closest('[role="menu"]') === node);

/** Moves the focus to a menu's first item, or its last. */
export function focusMenuItem(node: HTMLElement | undefined, last = false): void {
  if (node) menuItemsOf(node).at(last ? -1 : 0)?.focus();
}

// Whether the user last acted with the pointer: a menu opened that way has no item to point out.
let byPointer = false;
if (typeof window !== 'undefined') {
  window.addEventListener('pointerdown', () => (byPointer = true), true);
  window.addEventListener('keydown', () => (byPointer = false), true);
}

/**
 * Keyboard use of a menu: opened from the keyboard, its first item takes the
 * focus; opened with the pointer, the menu itself does, so no item is marked
 * before the user moves to one. The arrow keys, Home and End move between its
 * items. Items of a submenu belong to that menu.
 */
export function menuKeys(node: HTMLElement, options: { focus?: boolean } = {}): { destroy: () => void } {
  const keydown = (event: KeyboardEvent) => {
    const all = menuItemsOf(node);
    // -1 when the focus is on the panel itself: down then takes the first item, up the last.
    const at = all.indexOf(document.activeElement as HTMLElement);
    const next = event.key === 'ArrowDown' ? all[(at + 1) % all.length]
      : event.key === 'ArrowUp' ? all.at(at <= 0 ? -1 : at - 1)
      : event.key === 'Home' ? all[0] : event.key === 'End' ? all.at(-1) : undefined;
    if (!next || (event.target as Element).closest('[role="menu"]') !== node) return;
    event.preventDefault();
    next.focus();
  };
  node.addEventListener('keydown', keydown);
  if (options.focus !== false) queueMicrotask(() => {
    if (!byPointer) return focusMenuItem(node);
    node.tabIndex = -1;
    node.focus();
  });
  return { destroy: () => node.removeEventListener('keydown', keydown) };
}

/**
 * Closes an open menu when the user turns elsewhere: a press or a focus move
 * outside `root` (the trigger and the menu together), a scroll outside the menu,
 * or Escape. A `trigger` that is not inside `root` counts as part of it. Only Escape asks for the focus back; the others leave it where the
 * user put it. It lives on the panel, so a closed menu listens to nothing.
 */
export function menuDismiss(node: HTMLElement, options: { root: HTMLElement | null | undefined; trigger?: HTMLElement | null; close: (refocus: boolean) => void }): { destroy: () => void } {
  const root = options.root ?? node;
  const listening = new AbortController();
  const signal = listening.signal;
  const outside = (target: EventTarget | null, of: HTMLElement) => !(target instanceof Node && (of.contains(target) || options.trigger?.contains(target)));
  window.addEventListener('pointerdown', (event) => { if (outside(event.target, root)) options.close(false); }, { signal });
  window.addEventListener('keydown', (event) => {
    if (event.key !== 'Escape') return;
    event.preventDefault();
    options.close(true);
  }, { signal });
  // The anchor may scroll out of sight, where the menu would otherwise wait at the viewport edge.
  window.addEventListener('scroll', (event) => { if (outside(event.target, node)) options.close(false); }, { signal, capture: true });
  // No related target means the window lost the focus or a press landed on nothing focusable; the press is handled above.
  root.addEventListener('focusout', (event) => { if (event.relatedTarget && outside(event.relatedTarget, root)) options.close(false); }, { signal });
  return { destroy: () => listening.abort() };
}
