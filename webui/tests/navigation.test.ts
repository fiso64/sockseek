import { expect, it } from 'vitest';
import { openedFromWishlist, originOf, type Origin } from '../src/app/origin';
import { canonicalAddress, jobPath, jobsListPath, parseRoute, settingPath, userPath, wishlistPath } from '../src/app/route';

const wishlist: Origin = { path: '/wishlists/w', label: 'Wanted', from: null };
const results: Origin = { path: '/jobs/search?results=track', label: 'Song', from: wishlist };
const download: Origin = { path: '/jobs/download', label: 'Song', from: results };

it('returns to a page that led here instead of nesting it again', () => {
  expect(originOf('/jobs/other', download)).toBe(download);
  // The same results in another view are the same page.
  expect(originOf('/jobs/search?results=album', download)).toBe(wishlist);
  expect(originOf('/jobs/other', null)).toBeNull();
});

it('knows a job page reached from a wishlist through other job pages', () => {
  expect(openedFromWishlist(download)).toBe(true);
  expect(openedFromWishlist({ ...download, from: null })).toBe(false);
  expect(openedFromWishlist({ path: '/jobs?tab=downloads', label: 'All requests', from: wishlist })).toBe(false);
});

it('reads back the addresses it writes', () => {
  expect(parseRoute(jobsListPath('searches'))).toEqual({ page: 'searches' });
  expect(parseRoute(jobsListPath('downloads'))).toEqual({ page: 'downloads', view: 'requests' });
  expect(parseRoute(jobPath('a/b', 'song-groups'))).toEqual({ page: 'job', jobId: 'a/b', results: 'song-groups' });
  expect(parseRoute(jobPath('a'))).toEqual({ page: 'job', jobId: 'a', results: null });
  expect(parseRoute(userPath('shares', 'a?b%'))).toEqual({ page: 'users', view: 'shares', username: 'a?b%', path: null });
  expect(parseRoute(wishlistPath(null))).toEqual({ page: 'wishlists', wishlistId: null });
  expect(parseRoute(settingPath({ section: 'x' }))).toEqual({ page: 'settings', category: null, focus: { section: 'x' } });
});

it('takes a pasted Soulseek link and an unknown address to a page of the app', () => {
  for (const pasted of ['/slsk://peer/Music/Album/', '/slsk:/peer/Music/Album/', '/shares/slsk://peer/Music/Album/'])
    expect(parseRoute(canonicalAddress(pasted))).toEqual({ page: 'users', view: 'shares', username: 'peer', path: 'Music\\Album' });
  expect(canonicalAddress('/users/slsk:/peer')).toBe('/users/peer');
  expect(canonicalAddress('/nothing')).toBe('/overview');
  expect(canonicalAddress('/jobs/a?results=track')).toBe('/jobs/a?results=track');
});
