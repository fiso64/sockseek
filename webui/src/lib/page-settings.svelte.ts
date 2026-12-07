// The daemon serves some settings in the page itself, as attributes of <html>
// (theme, color scheme, default search mode and sort, labels, icons, docs).
// After a settings change, the open page takes them from a fresh copy of the
// page, so it follows without a reload.

const root = globalThis.document?.documentElement;

/** The default search mode the page was last served with. */
export const pageSettings = $state({ searchMode: root?.dataset.searchMode });

export async function refreshPageSettings(): Promise<void> {
  const response = await fetch(document.baseURI);
  if (!response.ok) return;
  const fresh = new DOMParser().parseFromString(await response.text(), 'text/html').documentElement;
  for (const name of root.getAttributeNames())
    if (name.startsWith('data-') && !fresh.hasAttribute(name)) root.removeAttribute(name);
  for (const name of fresh.getAttributeNames())
    if (name.startsWith('data-')) root.setAttribute(name, fresh.getAttribute(name)!);
  // The page sets style properties of its own; only the color scheme comes from the daemon.
  root.style.colorScheme = fresh.style.colorScheme;
  pageSettings.searchMode = root.dataset.searchMode;
}
