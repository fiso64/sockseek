import { test, expect } from '../fixtures';
import type { Locator, Page } from '@playwright/test';
import { existsSync, readFileSync } from 'node:fs';
import type { Schema } from '../../src/api/types';

// Documentation screenshots from the test daemon's invented "showcase" network
// (e2e/daemon/Showcase.cs). Run with: npm run docs:screenshots
const output = new URL('../../../docs/pages/screenshots/', import.meta.url).pathname;

test.use({ deviceScaleFactor: 2 });

const viewport = { width: 1440, height: 900 };

async function capture(page: Page, name: string, around?: Locator[]): Promise<void> {
  await page.evaluate(() => document.fonts.ready);
  // Let entrance transitions and live updates finish.
  await page.waitForTimeout(800);
  await page.screenshot({ path: `${output}${name}.png`, clip: around && await bounds(page, around, 12) });
}

/** The box around the elements, with a margin above and beside them (the page goes on below), shaped like the
 * full-page screenshots: the window is widened or narrowed until the box has their proportions. */
async function bounds(page: Page, elements: Locator[], margin: number) {
  const ratio = viewport.width / viewport.height;
  let box = await around(elements, margin);
  await page.setViewportSize({ width: Math.round(page.viewportSize()!.width + box.height * ratio - box.width), height: viewport.height });
  box = await around(elements, margin);
  return { ...box, height: box.width / ratio };
}

async function around(elements: Locator[], margin: number) {
  const boxes = (await Promise.all(elements.map(element => element.boundingBox()))).filter(box => box != null);
  const left = Math.min(...boxes.map(box => box.x)) - margin, top = Math.min(...boxes.map(box => box.y)) - margin;
  const right = Math.max(...boxes.map(box => box.x + box.width)) + margin, bottom = Math.max(...boxes.map(box => box.y + box.height)) + 1;
  return { x: Math.max(0, left), y: Math.max(0, top), width: right - Math.max(0, left), height: bottom - Math.max(0, top) };
}

async function selectFolder(page: Page, peer: string): Promise<void> {
  await page.locator('.peer-item-group', { hasText: peer }).locator('.folder-item-card input[type="checkbox"]').first().check();
}

test('documentation screenshots', async ({ page, daemon }) => {
  test.setTimeout(120_000);
  await daemon.command('showcase');
  await daemon.command('webui-settings:flat:dark:album:relevance');
  await page.setViewportSize(viewport);
  await page.goto('/overview');
  // Typing the dash splits the bar; merged again, the search keeps its artist and album.
  await page.locator('#global-search-simple').fill('Lake Vesper - Static Bloom');
  await page.getByRole('button', { name: 'merge', exact: true }).click();
  await expect(page.locator('#global-search-simple')).toHaveValue('Lake Vesper - Static Bloom');
  await page.locator('#global-search-simple').press('Enter');
  // Ranked by format from the results, so the new-search settings stay at their defaults.
  await page.getByRole('button', { name: 'Filtering', exact: true }).click();
  const settings = page.getByRole('region', { name: "This search's settings" });
  await settings.getByRole('button', { name: 'Ranking', exact: true }).click();
  await settings.getByRole('button', { name: 'FLAC', exact: true }).click();
  await page.keyboard.press('Escape');
  await expect(page.locator('.result-condition-pills .ranking', { hasText: 'FLAC' })).toBeVisible();
  await expect(page.getByText('mossgarden', { exact: true }).first()).toBeVisible({ timeout: 30_000 });
  // With the first folder selected, so its download button shows.
  const firstFolder = page.locator('.folder-item-card input[type="checkbox"]').first();
  await firstFolder.check();
  await expect(page.locator('.floating-download-action')).toBeVisible();
  await capture(page, 'search-results');
  await firstFolder.uncheck();

  // Downloads list the newest peer first. Request the in-progress hi-res folder
  // last, once the finished one is listed, so it is always on top.
  await selectFolder(page, 'harbormaster');
  await page.locator('.floating-download-action').click();
  await expect(page.locator('.app-notification')).toContainText('requested');
  await page.goto('/downloads');
  await expect(page.getByText('harbormaster', { exact: true }).first()).toBeVisible();
  await page.goBack();
  await page.locator('.peer-item-group', { hasText: 'harbormaster' }).locator('.folder-item-card input[type="checkbox"]').first().uncheck();
  await selectFolder(page, 'vinylwolf');
  await page.locator('.floating-download-action').click();
  await expect(page.locator('.app-notification').last()).toContainText('requested');
  await page.goto('/downloads');
  await expect(page.locator('.peer-item-group').first()).toContainText('vinylwolf');
  await capture(page, 'downloads');

  await page.goto('/shares/mossgarden');
  // The single root folder opens by itself.
  for (const folder of ['Lake Vesper', '2021 - Static Bloom'])
    await page.getByRole('button', { name: `Expand ${folder}`, exact: true }).click();
  await expect(page.getByText('03 - Glass Harbour.flac')).toBeVisible();
  await capture(page, 'shares');

  await page.goto('/overview');
  await expect(page.getByRole('img', { name: /Bytes transferred per interval/ })).toBeVisible();
  await capture(page, 'overview');

  // Wishlists list in the order they were made. Albums the showcase library has are
  // downloaded at once; the others stay wanted.
  await page.goto('/wishlists');
  async function wishlist(name: string, kind: 'album' | 'track', items: string[], tracks: string[] = []): Promise<void> {
    await page.getByTestId('wishlist-new').click();
    await page.getByTestId('wishlist-name').fill(name);
    await page.getByTestId('wishlist-save').click();
    for (const [mode, entries] of [['track', tracks], [kind, items]] as const) {
      if (entries.length === 0) continue;
      await page.getByTestId('wishlist-add-menu').click();
      await page.getByTestId(`wishlist-add-${mode}`).click();
      for (const item of entries) {
        await page.locator('#wishlist-add-simple').fill(item);
        await page.locator('#wishlist-add-title').press('Enter');
      }
      await page.locator('#wishlist-add-simple').press('Escape');
    }
    await expect(page.getByTestId('wishlist-item-row')).toHaveCount(items.length + tracks.length);
  }
  // The showcase search finds tracks by their album, so the wanted track is a title track.
  await wishlist('Wanted', 'album', ['Juniper Hall - Sundays in Colour', 'North Lantern - Tinderbox',
    'Pale Cartography - Atlas of Small Rooms', 'Ana Ribeira - Casa Azul', 'Odessa Fields - Night Freight'], ['Kite Theory - Parallax']);
  await expect(page.locator('[data-testid="wishlist-item-row"][data-state="Fulfilled"]')).toHaveCount(3);
  await wishlist('Artist Releases', 'album', ['Kite Theory - Updraft', 'Lake Vesper - Tidewater']);
  await wishlist('Playlist Sync', 'track', ['Juniper Hall - Lighthouse Keeper', 'Ana Ribeira - Noite Clara', 'North Lantern - Snowline',
    'The Saltmarsh Band - Shoreline Waltz']);
  // Two of the downloaded albums have been looked at already; the newest is still new.
  const wishlists = await (await page.request.get('/api/wishlists')).json() as Schema<'WishlistDto'>[];
  const wanted = wishlists.find(list => list.settings.name === 'Wanted')!;
  const items = await (await page.request.get(`/api/wishlists/${wanted.wishlistId}/items`)).json() as Schema<'WishlistItemDto'>[];
  for (const item of items.filter(item => item.state === 'Fulfilled').slice(1))
    expect((await page.request.post(`/api/wishlists/items/${item.itemId}/seen`)).ok()).toBe(true);
  await page.getByTestId('wishlist-open').first().click();
  await expect(page.getByTestId('wishlist-item-row')).toHaveCount(6);
  await expect(page.getByTestId('wishlist-section-new').getByTestId('wishlist-item-row')).toHaveCount(1);
  await page.mouse.move(0, 0);
  await capture(page, 'wishlists');

  // Real suggestions, recorded from the published index: no index or network is needed. To record them again,
  // save GET /api/search-completions?kind=album&q=melt%20bana from a daemon with suggestions and covers on as
  // melt-banana.json (with nextOffset null), and each suggestion's cover as covers/<album MBID>.jpg.
  await daemon.command('search-completions:covers');
  const recorded = new URL('./', import.meta.url).pathname;
  await page.route('**/api/search-completions?**', route => route.fulfill({ path: `${recorded}melt-banana.json` }));
  await page.route('**/api/search-completions/covers/**', route => {
    const cover = `${recorded}covers/${new URL(route.request().url()).pathname.split('/').pop()}.jpg`;
    return existsSync(cover) ? route.fulfill({ contentType: 'image/jpeg', body: readFileSync(cover) }) : route.fulfill({ status: 404 });
  });
  await page.goto('/overview');
  const search = page.locator('#global-search-simple');
  await search.fill('melt bana');
  const suggestions = page.getByTestId('search-completions');
  await expect(suggestions.locator('img.loaded')).toHaveCount(7);
  await search.press('ArrowDown');
  await search.press('ArrowDown');
  await expect(suggestions.getByRole('option', { selected: true })).toContainText('Cell-Scape');
  await capture(page, 'search-suggestions', [search, suggestions]);
});
