import type { JobsTab } from '../domains/jobs/job-list.svelte';
import { parseSearchResultMode, type SearchResultMode } from '../domains/search/model';
import { systemTabs, type SystemTab } from '../domains/system/tabs';
import type { UserBrowseView } from '../domains/users/session';
import { soulseekLinkPath } from '../domains/users/soulseek-link';
import type { DownloadsView } from './navigation';

/** What a link shows on the Settings page: one setting, highlighted, or the section (card) holding a setting. */
export type SettingTarget = { setting: string } | { section: string };

/** The page an address names. */
export type Route =
  | { page: 'overview' | 'searches' | 'uploads' }
  | { page: 'downloads'; view: DownloadsView }
  /** A search or a download: only the job itself tells which. */
  | { page: 'job'; jobId: string; results: SearchResultMode | null }
  /** `path` is the shared folder or file a link shows. */
  | { page: 'users'; view: UserBrowseView; username: string | null; path: string | null }
  | { page: 'wishlists'; wishlistId: string | null }
  | { page: 'chat'; username: string | null }
  | { page: 'system'; tab: SystemTab }
  | { page: 'settings'; category: string | null; focus: SettingTarget | null };

export function parseRoute(address: string): Route {
  const [pathname, query = ''] = address.split(/\?(.*)/s);
  const params = new URLSearchParams(query);
  const [root, first = null, ...rest] = pathname!.split('/').filter(Boolean).map(decodeSegment);
  switch (root) {
    case 'jobs':
      if (first) return { page: 'job', jobId: first, results: parseSearchResultMode(params.get('results')) };
      return params.get('tab') === 'downloads' ? { page: 'downloads', view: 'requests' } : { page: 'searches' };
    case 'downloads': return { page: 'downloads', view: 'files' };
    case 'uploads': return { page: 'uploads' };
    case 'users': return { page: 'users', view: 'user', username: first, path: null };
    case 'shares': return { page: 'users', view: 'shares', username: first, path: rest.join('\\') || null };
    case 'wishlists': return { page: 'wishlists', wishlistId: first };
    case 'chat': return { page: 'chat', username: first === 'users' ? rest[0] ?? null : null };
    case 'system': return { page: 'system', tab: systemTabs.find(tab => tab === first) ?? 'status' };
    case 'settings': {
      const setting = params.get('setting'), section = params.get('section');
      return { page: 'settings', category: first, focus: setting ? { setting } : section ? { section } : null };
    }
    default: return { page: 'overview' };
  }
}

/** The app's own address for one from outside, which may be a pasted slsk:// link or name no page. */
export function canonicalAddress(address: string): string {
  // The link follows the app's address, or /shares/ or /users/. Some proxies merge its '//'.
  const pasted = /^(?:\/(?:shares|users))?\/slsk:\/*([^?]*)/i.exec(address);
  const linked = pasted && soulseekLinkPath(`slsk://${pasted[1]}`);
  return linked || (parseRoute(address).page === 'overview' ? '/overview' : address);
}

export const jobsListPath = (tab: JobsTab): string => tab === 'downloads' ? '/jobs?tab=downloads' : '/jobs';
export const jobPath = (jobId: string, results?: SearchResultMode): string =>
  `/jobs/${encodeURIComponent(jobId)}${results ? `?results=${results}` : ''}`;
export const wishlistPath = (wishlistId: string | null): string =>
  wishlistId ? `/wishlists/${encodeURIComponent(wishlistId)}` : '/wishlists';
export const userPath = (view: UserBrowseView, username: string): string =>
  `/${view === 'shares' ? 'shares' : 'users'}${username ? `/${encodeURIComponent(username)}` : ''}`;
export const chatPath = (username: string): string => `/chat/users/${encodeURIComponent(username)}`;
export const systemPath = (tab: SystemTab): string => tab === 'status' ? '/system' : `/system/${tab}`;
export const settingsPath = (category: string): string => `/settings/${encodeURIComponent(category)}`;
export const settingPath = (target: SettingTarget): string => 'setting' in target
  ? `/settings?setting=${encodeURIComponent(target.setting)}`
  : `/settings?section=${encodeURIComponent(target.section)}`;

function decodeSegment(value: string): string {
  try { return decodeURIComponent(value); }
  catch { return value; }
}
