import type { BrowseDirectoryEntryDto, BrowseFileEntryDto, BrowseSearchPageDto, UserBrowseDto, UserProfileDto } from '../../api/types';

import type { SelectionSize } from '../../app/tree-selection';
import type { DownloadOptions } from '../jobs/download-options';

export type UserBrowseView = 'user' | 'shares';
export interface PageState { directoryCursor: string | null; fileCursor: string | null; loading: boolean; loaded: boolean; error: Error | null; }

/** The Users page remembers its last explicit user, whose profile and files it shows, and saves its view on unmount.
 * Requests and DOM remain owned by the mounted page, not by this cache. */
export interface UserBrowserSession {
  username: string;
  /** Opened by the user, not restored after a reload: reused shares then say how old they are. */
  opened: boolean;
  shares: ShareBrowserSession;
  snapshot?: {
    profile: UserProfileDto | null;
    browse: UserBrowseDto | null;
    reusedBrowse: boolean;
  };
}

export function userBrowserSession(username = '', opened = false): UserBrowserSession {
  return { username, opened, shares: {} };
}

export function loadUserBrowserSession(): UserBrowserSession {
  try { return userBrowserSession(sessionStorage.getItem('sockseek.userBrowser') ?? ''); }
  catch { return userBrowserSession(); }
}

export function saveUserBrowserUsername(username: string): void {
  try { sessionStorage.setItem('sockseek.userBrowser', username); }
  catch { /* Navigation still works when browser storage is disabled. */ }
}

/** The stored browse last shown as reused, so a reload still dates it. */
export function reusedBrowseId(): string | null {
  try { return sessionStorage.getItem('sockseek.userBrowser.reused'); }
  catch { return null; }
}

export function rememberReusedBrowse(browseId: string | null): void {
  try {
    if (browseId) sessionStorage.setItem('sockseek.userBrowser.reused', browseId);
    else sessionStorage.removeItem('sockseek.userBrowser.reused');
  } catch { /* The label is lost on reload when browser storage is disabled. */ }
}

export interface ShareBrowserSession {
  /** A Soulseek link's folder or file to show once, by filtering to its path. */
  focus?: { path: string };
  snapshot?: {
    browseId: string;
    directories: Map<string, BrowseDirectoryEntryDto>;
    childDirectoryIds: Map<string, string[]>;
    filesByDirectory: Map<string, BrowseFileEntryDto[]>;
    pageStates: Map<string, PageState>;
    expanded: Set<string>;
    filterText: string;
    filterKey: string;
    filterPage: BrowseSearchPageDto | null;
    filterItems: BrowseSearchPageDto['items'];
    collapsedFiltered: Set<string>;
    lastRequest?: { id: string; options: string };
    selected: Set<string>;
    excludedSelection: Set<string>;
    selectedParents: Map<string, string | null>;
    selectedSizes: Map<string, SelectionSize>;
    options: {
      baseline: DownloadOptions | null;
      values: DownloadOptions | null;
      profileNames: string[];
      open: boolean;
    };
  };
}

/** Presentation that can be restored against fresh share entries. */
export interface ShareBrowserPosition {
  filterText: string;
  expandedPaths: Set<string>;
  options: NonNullable<ShareBrowserSession['snapshot']>['options'];
  scrollTop: number;
  focusedFilter: boolean;
  focusedPath: string | null | undefined;
  focusedControl: 'input' | 'button' | null;
}
