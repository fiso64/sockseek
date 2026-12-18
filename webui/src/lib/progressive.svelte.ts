import { untrack } from 'svelte';

/**
 * Renders a long list a slice per frame when it first appears, so building it
 * never blocks input for long. Later growth (appended pages, live additions)
 * keeps what is already shown. A change of `replaced` means the list is another
 * one, such as a new filter's: it is built from the first slice again. With
 * `wholeAtFirst` only such replacements are sliced, for a list whose first
 * appearance restores a scroll position.
 */
export function progressiveCount(total: () => number, slice = 6, replaced?: () => unknown, wholeAtFirst = false) {
  let count = $state(wholeAtFirst ? Infinity : slice);
  let rowHeight = $state(0);
  if (replaced) {
    // Derived, so that only another value restarts the list: the state it is read
    // from may be written again with the same one on every live update.
    const key = $derived(replaced());
    let first = true;
    $effect.pre(() => {
      void key;
      if (first) first = false;
      else untrack(() => (count = slice));
    });
  }
  $effect(() => {
    const target = total();
    if (count >= target) return;
    const frame = requestAnimationFrame(() => (count = Math.min(target, count + slice)));
    return () => cancelAnimationFrame(frame);
  });
  return {
    get count() { return count; },
    /**
     * For an element after the list: it takes the estimated height of the rows
     * not built yet, so the scrollbar shows the whole list from the start
     * instead of growing under the reader. `start` finds where the list begins.
     */
    reserve(node: HTMLElement, start: (node: HTMLElement) => Element | null | undefined) {
      $effect(() => {
        node.style.height = `${Math.max(0, Math.round(rowHeight * (total() - Math.min(count, total()))))}px`;
      });
      $effect(() => {
        // Measure the first slice once: reading layout on every frame would force
        // the whole growing list to lay out again each time.
        const built = Math.min(count, total());
        const first = count === slice && built ? start(node) : null;
        if (first) rowHeight = (node.getBoundingClientRect().top - first.getBoundingClientRect().top) / built;
      });
    },
  };
}
