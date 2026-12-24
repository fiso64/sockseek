import { expect, it } from 'vitest';
import { openedFromWishlist, originOf, type Origin } from '../src/app/origin';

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
