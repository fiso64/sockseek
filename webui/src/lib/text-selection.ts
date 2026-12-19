const controls = 'input, button, a[href], select, textarea, summary';

/**
 * A click that ends a text selection selected text; it does not activate the
 * row it was made in. Rows that open details, toggle folders or check their
 * box on click keep their text selectable this way.
 */
export function ignoreClicksThatSelectText(target: EventTarget): void {
  let pressedAt: { x: number; y: number } | null = null;
  target.addEventListener('pointerdown', (event) => {
    const { clientX: x, clientY: y } = event as PointerEvent;
    pressedAt = { x, y };
  }, { capture: true });
  target.addEventListener('click', (event) => {
    // Only a drag selects; a click on text that is still selected is an ordinary click.
    const { clientX, clientY } = event as MouseEvent;
    const dragged = pressedAt !== null && Math.hypot(clientX - pressedAt.x, clientY - pressedAt.y) > 4;
    pressedAt = null;
    const element = event.target;
    if (!dragged || !(element instanceof Element) || element.closest(controls)) return;
    const selection = window.getSelection();
    if (!selection || selection.isCollapsed) return;
    // The drag ends in the clicked element; a selection elsewhere does not count.
    const { anchorNode, focusNode } = selection;
    if (!(anchorNode && element.contains(anchorNode)) && !(focusNode && element.contains(focusNode))
      && !selection.containsNode(element, true)) return;
    event.preventDefault();
    event.stopPropagation();
  }, { capture: true });
}

/**
 * Keyboard activation for an element with `role="button"`. Used where a
 * `<button>` would make its text unselectable.
 */
export function activateOnKey(event: KeyboardEvent, activate: (event: KeyboardEvent) => void): void {
  // With a modifier the key is a shortcut, such as Ctrl+Enter to download, not this control's.
  if (event.key !== 'Enter' && event.key !== ' ' || event.ctrlKey || event.metaKey || event.altKey) return;
  event.preventDefault();
  activate(event);
}

/**
 * Text stays in its field. Pressing on selected text in a field and moving would
 * otherwise drag the text away, which WebKit starts at once: the same gesture
 * that elsewhere selects.
 */
export function keepFieldTextInPlace(target: EventTarget): void {
  target.addEventListener('dragstart', (event) => {
    if (event.target instanceof HTMLInputElement || event.target instanceof HTMLTextAreaElement) event.preventDefault();
  });
}
