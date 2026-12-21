const settingsPinnedKey = 'sockseek.search.settingsPinned';

/**
 * The search bar's settings apply to the next search; an open results page has
 * its own. The search bar uses this to point from one to the other.
 */
export const searchPanels = $state({
  /** Results pages currently shown. */
  resultsShown: 0,
  /** Incremented to ask the shown results page to open its settings. */
  openResultsSettings: 0,
  /** Whether a results page's settings are pinned beside the results, remembered by the browser. */
  settingsPinned: (() => { try { return localStorage.getItem(settingsPinnedKey) === 'true'; } catch { return false; } })(),
});

export function pinResultsSettings(pinned: boolean): void {
  searchPanels.settingsPinned = pinned;
  try {
    if (pinned) localStorage.setItem(settingsPinnedKey, 'true');
    else localStorage.removeItem(settingsPinnedKey);
  } catch { /* Storage unavailable: the choice lasts until reload. */ }
}
