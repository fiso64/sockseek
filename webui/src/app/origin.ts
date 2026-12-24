/**
 * Where a page was opened from: what its back link names and leads to. It is kept in the page's
 * history entry, so it holds after a reload and after the browser's Back, and ends with the page.
 */
export interface Origin {
  path: string;
  label: string;
  /** Where that page was opened from itself. */
  from: Origin | null;
}

const page = (path: string) => path.split('?')[0];

/** The origin of `path` when it is opened from `here`: a page that led here is returned to, not nested again. */
export function originOf(path: string, here: Origin | null): Origin | null {
  for (let step = here; step; step = step.from) if (page(step.path) === page(path)) return step.from;
  return here;
}

/** Whether a job page was reached from a wishlist, by way of other job pages or not. */
export function openedFromWishlist(origin: Origin | null): boolean {
  while (origin?.path.startsWith('/jobs/')) origin = origin.from;
  return /^\/wishlists\b/.test(origin?.path ?? '');
}
