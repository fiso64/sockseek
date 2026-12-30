import { test, expect, openJobSetting } from './fixtures';
import type { Response } from '@playwright/test';
import type { Schema } from '../src/api/types';

test('adds an item to a wishlist, downloads it and deals with a wrong download there and on its page', async ({ page, daemon }, testInfo) => {
  await daemon.command('music-search');
  await page.goto('/wishlists');
  await page.getByTestId('wishlist-new').click();
  await page.getByTestId('wishlist-name').fill('Wanted');
  await page.getByTestId('wishlist-save').click();
  await expect(page).toHaveURL(/\/wishlists\/[0-9a-f-]{36}$/);
  await expect(page.getByTestId('wishlist-open')).toHaveCount(1);

  // The item dialog is the automatic download dialog, saving to the wishlist instead of starting.
  await page.getByTestId('wishlist-add-menu').click();
  await page.getByTestId('wishlist-add-more').click();
  await page.getByTestId('job-type-song').click();
  await page.getByPlaceholder('Song title…').fill('Fixture song');
  await openJobSetting(page, 'download');
  await page.getByLabel('Output directory', { exact: true }).fill(testInfo.outputPath('wanted'));
  const added = page.waitForRequest(request => request.method() === 'POST' && /\/api\/wishlists\/[^/]+\/items$/.test(new URL(request.url()).pathname));
  await page.getByTestId('wishlist-item-save').click();
  const { item } = (await added).postDataJSON() as Schema<'SaveWishlistItemRequestDto'>;
  expect(item.job.kind).toBe('Song');
  expect(item.job.downloadSettings?.output?.parentDir).toBe(testInfo.outputPath('wanted'));

  const row = page.getByTestId('wishlist-item-row');
  await expect(row).toHaveAttribute('data-state', 'Fulfilled');
  await expect(page.getByRole('navigation', { name: 'Primary navigation' }).locator('[data-page="wishlists"] .count-badge')).toHaveCount(0);

  // The download's page leads back to the wishlist, also once it is reloaded.
  await row.getByTestId('wishlist-item-open').click();
  await expect(page).toHaveURL(/\/jobs\//);
  await page.reload();
  await expect(page.getByTestId('detail-back')).toHaveText('Wanted');

  // From there it is searched for again with changed options, and stays the wishlist's item.
  await page.getByTestId('run-again-menu').click();
  await page.getByTestId('run-again-wrong').click();
  await page.getByTestId('wrong-download-delete').check();
  await page.getByTestId('wrong-download-again-menu').click();
  await page.getByTestId('wrong-download-again-options').click();
  await openJobSetting(page, 'download');
  await page.getByLabel('Output directory', { exact: true }).fill(testInfo.outputPath('edited'));
  const isMarked = (response: Response) => /\/api\/jobs\/[^/]+\/wrong-download$/.test(new URL(response.url()).pathname);
  const marked = page.waitForResponse(isMarked);
  await page.getByTestId('wishlist-item-save').click();
  const wrong = await (await marked).json() as Schema<'WrongDownloadResponseDto'>;
  expect(wrong.bannedUsername).toBeTruthy();
  expect(wrong.deletedFileCount).toBe(1);
  await expect(page).toHaveURL(new RegExp(`/jobs/${wrong.job!.jobId}$`));
  await page.getByTestId('detail-back').filter({ hasText: 'Wanted' }).click();
  await expect(page).toHaveURL(new RegExp(`/wishlists/${wrong.wishlistId}$`));
  // Downloads does not go back to the job that was just left.
  await page.locator('[data-page="downloads"]').click();
  await expect(page).toHaveURL(/\/jobs\?tab=downloads$/);
  await page.locator('[data-page="wishlists"]').click();
  // The fixture has one peer and filters nothing out, so the new search finds it once more.
  await expect(row).toHaveAttribute('data-state', 'Fulfilled');
  const items = await (await page.request.get(`/api/wishlists/${wrong.wishlistId}/items`)).json() as Schema<'WishlistItemDto'>[];
  expect(items[0]!.request.job.downloadSettings?.search?.necessaryCond?.bannedUsers?.append).toContain(wrong.bannedUsername);
  expect(items[0]!.request.job.downloadSettings?.output?.parentDir).toBe(testInfo.outputPath('edited'));

  // Given up instead, it leaves the wishlist.
  await row.getByTestId('wishlist-item-menu').click();
  await page.getByTestId('wishlist-item-wrong').click();
  const given = page.waitForResponse(isMarked);
  await page.getByTestId('wrong-download-stop').click();
  expect((await (await given).json() as Schema<'WrongDownloadResponseDto'>).job).toBeUndefined();
  await expect(row).toHaveCount(0);

  // A search-only wishlist takes songs and albums only, and phones reach wishlists from Searches.
  await page.getByTestId('wishlist-new').click();
  await page.getByTestId('wishlist-name').fill('Searched');
  await page.getByTestId('wishlist-on-found-search-only').click();
  await page.getByTestId('wishlist-save').click();
  await expect(page.getByTestId('wishlist-open')).toHaveCount(2);
  // A track or an album is added in a bar the button opens; the button then offers the kind added last.
  await expect(page.getByTestId('wishlist-add')).toHaveAccessibleName(/album/);
  await page.getByTestId('wishlist-add-menu').click();
  await expect(page.getByTestId('wishlist-add-more')).toHaveCount(0);
  await page.getByTestId('wishlist-add-track').click();
  await page.locator('#wishlist-add-simple').fill('Fixture artist - Fixture song');
  await page.locator('#wishlist-add-title').press('Enter');
  await expect(page.getByTestId('wishlist-item-row')).toHaveCount(1);
  // The bar stays for the next item.
  await expect(page.locator('#wishlist-add-simple')).toBeFocused();
  await page.reload();
  await expect(page.getByTestId('wishlist-add')).toHaveAccessibleName(/track/);

  // A search is put on a wishlist from its results.
  await page.locator('#global-search-simple').fill('Fixture');
  await page.locator('#global-search-simple').press('Enter');
  await page.getByTestId('add-to-wishlist').click();
  const fromSearch = page.waitForResponse(response => response.request().method() === 'POST'
    && /\/api\/wishlists\/[^/]+\/items$/.test(new URL(response.url()).pathname));
  await page.getByTestId('add-to-wishlist-choice').last().click();
  expect((await fromSearch).ok()).toBe(true);

  await page.setViewportSize({ width: 390, height: 844 });
  await page.goto('/jobs');
  await page.locator('#searches-view-wishlists').click();
  await expect(page.getByTestId('wishlist-open')).toHaveCount(2);
  await expect(page.getByTestId('wishlist-add')).toBeHidden();
  await page.getByTestId('wishlist-open').first().click();
  await expect(page.getByTestId('wishlist-add')).toBeVisible();
  await page.getByRole('button', { name: 'All wishlists' }).click();
  await expect(page.getByTestId('wishlist-add')).toBeHidden();
});

test('a wishlist and its items mark what is edited, and let go of what is reset', async ({ page, daemon }) => {
  await daemon.command('music-search');
  // A setting the dialog does not show stays through every save.
  const created = await page.request.post('/api/wishlists', { data: { name: 'Lossless', onFound: 'Download', automatic: false, searchOnAdd: false,
    downloadSettings: { output: { nameFormat: '{title}' }, search: { searchTimeout: 4321, necessaryCond: { formats: { replace: ['flac'] }, minBitrate: 250 },
      necessaryFolderCond: { requiredTrackTitles: { replace: ['Fixture song'] } } } } } });
  expect(created.ok()).toBe(true);
  const settings = async () => ((await (await page.request.get('/api/wishlists')).json()) as Schema<'WishlistDto'>[])[0]!.settings.downloadSettings;
  const save = async () => {
    const saved = page.waitForResponse(response => response.request().method() === 'PUT' && /\/api\/wishlists\//.test(response.url()));
    await page.getByTestId('wishlist-save').click();
    expect((await saved).ok()).toBe(true);
  };
  const reset = (section: string) => page.getByTestId(`wishlist-settings-${section}-reset`);
  const edited = page.locator('.settings-rows .settings-disclosure-customized');

  await page.goto('/wishlists');
  await page.getByTestId('wishlist-open').click();
  await page.getByTestId('wishlist-settings-open').click();
  await expect(reset('filtering')).toBeVisible();
  await expect(reset('download')).toBeVisible();
  await expect(reset('ranking')).toHaveCount(0);
  // What was saved is named and there to reset, but was not edited here.
  await expect(edited).toHaveCount(0);
  await expect(page.getByTestId('wishlist-settings-filtering-changes')).toContainText('250');
  await expect(page.getByTestId('wishlist-settings-ranking-changes')).toHaveCount(0);

  // Saving without a change keeps everything, and so does undoing one.
  const before = await settings();
  await reset('filtering').click();
  await reset('filtering').click();
  await page.getByTestId('wishlist-settings-filtering-undo').click();
  await expect(edited).toHaveCount(0);
  await save();
  expect(await settings()).toEqual(before);

  await page.getByTestId('wishlist-settings-open').click();
  await reset('filtering').click();
  await expect(page.getByTestId('wishlist-settings-filtering-changes')).toHaveCount(0);
  await expect(edited).toHaveCount(1);
  await reset('download').click();
  await save();
  expect(await settings()).toEqual({ search: { searchTimeout: 4321 } });

  // An item inherits from its wishlist: only what it sets itself can be reset.
  const { wishlistId } = await created.json() as Schema<'WishlistDto'>;
  const updated = await page.request.put(`/api/wishlists/${wishlistId}`, { data: { name: 'Lossless', onFound: 'Download', automatic: false, searchOnAdd: false,
    downloadSettings: { search: { necessaryCond: { minBitrate: 250 } } } } });
  expect(updated.ok()).toBe(true);
  const added = await page.request.post(`/api/wishlists/${wishlistId}/items`, { data: { item: { profileNames: [], job: { kind: 'Album',
    albumQuery: { artist: 'Fixture artist', album: 'Fixture album', artistMaybeWrong: false }, downloadAgain: false,
    downloadSettings: { search: { searchTimeout: 4321, necessaryFolderCond: { minTrackCount: 12, maxTrackCount: 12 } } } } } } });
  expect(added.ok(), await added.text()).toBe(true);
  await page.getByTestId('wishlist-item-menu').click();
  await page.getByTestId('wishlist-item-edit').click();
  await expect(page.getByTestId('new-job-filtering-reset')).toBeVisible();
  await expect(page.getByTestId('new-job-filtering-changes')).toContainText('12');
  await expect(page.getByTestId('new-job-ranking-reset')).toHaveCount(0);
  await expect(page.getByTestId('new-job-download-reset')).toHaveCount(0);
  await expect(edited).toHaveCount(0);
  await page.getByTestId('new-job-filtering-reset').click();
  await expect(page.getByTestId('new-job-filtering-changes')).toHaveCount(0);
  await expect(edited).toHaveCount(1);
  await openJobSetting(page, 'filtering');
  await expect(page.getByLabel('Min bitrate kbps')).toHaveValue('250');
  const saved = page.waitForResponse(response => response.request().method() === 'PUT' && /\/items\//.test(response.url()));
  await page.getByTestId('wishlist-item-save').click();
  expect(((await (await saved).json()) as Schema<'WishlistItemDto'>).request.job.downloadSettings).toEqual({ search: { searchTimeout: 4321 } });

  // A song of a list inherits from the list and its own line in it as well, and stays the list's when it is renamed.
  const list = await page.request.post(`/api/wishlists/${wishlistId}/items`, { data: { item: { profileNames: [], job: { kind: 'Extract', input: 'songs.txt', inputType: 'List',
    inputText: 's:"Fixture artist - Lsited song"  "bitrate>=192"\n', downloadSettings: { search: { necessaryCond: { maxBitrate: 320 } } } } } } });
  expect(list.ok(), await list.text()).toBe(true);
  await page.getByTestId('wishlist-source-toggle').click();
  await page.getByTestId('wishlist-member-row').getByTestId('wishlist-item-menu').click();
  await page.getByTestId('wishlist-item-edit').click();
  await openJobSetting(page, 'filtering');
  await expect(page.getByLabel('Min bitrate kbps')).toHaveValue('192');
  await expect(page.getByLabel('Max bitrate kbps')).toHaveValue('320');
  await expect(page.getByTestId('new-job-filtering-reset')).toHaveCount(0);
  await page.locator('#new-job-search-title').fill('Listed song');
  const renamed = page.waitForResponse(response => response.request().method() === 'PUT' && /\/items\//.test(response.url()));
  await page.getByTestId('wishlist-item-save').click();
  const member = await (await renamed).json() as Schema<'WishlistItemDto'>;
  expect([member.edited, member.parentItemId, member.request.job.downloadSettings]).toEqual([true, (await list.json()).itemId, undefined]);
  await expect(page.getByTestId('wishlist-member-row')).toContainText('Listed song');
});

test('notes are edited in place, and text that could not be saved is kept', async ({ page, daemon: _daemon }) => {
  const created = await page.request.post('/api/wishlists', { data: { name: 'Noted', automatic: false } });
  const { wishlistId } = await created.json() as Schema<'WishlistDto'>;
  await page.goto(`/wishlists/${wishlistId}`);
  const notes = page.getByTestId('wishlist-notes'), field = page.getByTestId('wishlist-notes-field');
  await expect(notes).toHaveCount(0);
  await page.getByTestId('wishlist-notes-edit').click();
  await field.fill('that mix\nfrom the radio');
  // The button that opened the field saves and closes it.
  await page.getByTestId('wishlist-notes-edit').click();
  await expect(field).toHaveCount(0);
  await expect(notes).toHaveText('that mix\nfrom the radio');

  await notes.click();
  await field.fill('that mix');
  await field.blur();
  await expect(notes).toHaveText('that mix');

  await notes.click();
  await field.fill('discarded');
  await field.press('Escape');
  await expect(notes).toHaveText('that mix');

  await page.route('**/api/wishlists/*/notes', route => route.abort(), { times: 1 });
  await notes.click();
  await field.fill('kept');
  await field.press('Control+Enter');
  await expect(page.getByRole('alert')).toBeVisible();
  await expect(field).toHaveValue('kept');
  // The field can be opened again before the daemon has answered, and keeps its text when it does.
  let answer = () => {};
  const answered = new Promise<void>(resolve => { answer = resolve; });
  await page.route('**/api/wishlists/*/notes', async route => { await answered; await route.continue(); }, { times: 1 });
  const saved = page.waitForResponse(response => response.url().endsWith('/notes'));
  await field.press('Control+Enter');
  await expect(notes).toHaveText('kept');
  await notes.click();
  answer();
  await saved;
  await field.press('Control+Enter');
  await expect(notes).toHaveText('kept');
  // A field that was only opened does not put back what was changed elsewhere meanwhile.
  await notes.click();
  const read = page.waitForResponse(response => new URL(response.url()).pathname === '/api/wishlists');
  await page.request.put(`/api/wishlists/${wishlistId}/notes`, { data: { notes: 'changed elsewhere' } });
  await read;
  await field.blur();
  await expect(notes).toHaveText('changed elsewhere');
  await page.reload();
  await expect(notes).toHaveText('changed elsewhere');
});
