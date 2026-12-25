import { test, expect, deferInitialDaemonSnapshot, selectByDragging, failedRead } from './fixtures';
import { stat } from 'node:fs/promises';
import type { Schema } from '../src/api/types';

test('renders populated and partial peer profiles without inventing missing facts', async ({ page }) => {
  const profileReads: string[] = [];
  page.on('request', request => {
    const path = new URL(request.url()).pathname;
    if (request.method() === 'GET' && /^\/api\/users\/[^/]+\/profile$/.test(path)) profileReads.push(path);
  });
  const browseRequests: string[] = [];
  page.on('request', request => {
    if (new URL(request.url()).pathname.startsWith('/api/user-browses')) browseRequests.push(request.url());
  });
  const navigation = page.getByRole('navigation', { name: 'Primary navigation' });
  const input = page.locator('#user-lookup');
  await page.goto('/jobs');
  await navigation.getByRole('button', { name: 'Users', exact: true }).click();
  await expect(input).toHaveAttribute('aria-label', 'Search users');
  await input.fill('fixture-peer');
  await navigation.getByRole('button', { name: 'Users', exact: true }).click();
  await expect(input).toHaveAttribute('aria-label', 'Search users');
  await expect(input).toHaveValue('fixture-peer');
  expect(profileReads).toEqual([]);
  expect(browseRequests).toEqual([]);
  await input.press('Enter');
  const card = page.locator('.user-profile-card');
  await expect(card.getByRole('heading', { name: 'fixture-peer' })).toBeVisible();
  await navigation.getByRole('button', { name: 'Users', exact: true }).click();
  await expect(input).toHaveAttribute('aria-label', 'Search users');
  await expect(card).toBeVisible();
  await expect(page).toHaveURL(/\/users\/fixture-peer$/);
  expect(profileReads).toEqual(['/api/users/fixture-peer/profile']);
  expect(browseRequests).toEqual([]);

  // The field suggests the users opened from it by prefix, none chosen until the arrows choose one.
  const history = page.getByTestId('user-lookup-history');
  const opened = history.getByRole('option', { name: /fixture-peer/ });
  await input.fill('fix');
  await expect(opened).toBeVisible();
  await expect(history.getByRole('option', { selected: true })).toHaveCount(0);
  await input.press('ArrowDown');
  await expect(opened).toHaveAttribute('aria-selected', 'true');
  await input.press('Escape');
  await expect(history).toHaveCount(0);
  await input.press('ArrowDown');
  await opened.getByRole('button', { name: 'Remove fixture-peer from the history' }).click();
  await expect(opened).toHaveCount(0);
  await input.fill('fixture-peer');

  await expect(card.locator('.user-profile-description')).toContainText('A small shared library.');
  expect(await card.locator('.user-profile-description').textContent()).toContain('library.\n\nMore');
  await expect(card.locator('.user-profile-description a')).toHaveAttribute('href', 'https://example.org/fixture');
  await expect(card.locator('.user-profile-facts .user-capacity-inline')).toContainText('Free slot');
  await expect(card.locator('.user-capacity-inline')).toContainText('slots');
  await expect(card.locator('.user-capacity-inline')).toContainText('queued');
  await expect(card.locator('.user-profile-stats > div').nth(0).locator('strong')).toHaveText('5');
  await expect(card.locator('.user-profile-stats > div').nth(1).locator('strong')).toHaveText('3');
  await expect(card.locator('.user-profile-stats > div').nth(2).locator('strong')).toHaveText('8.45 MB/s');
  await expect(card.locator('.user-profile-stats > div').nth(3).locator('strong')).toHaveText('48,231');
  const picture = card.getByRole('button', { name: "View fixture-peer's profile picture" });
  await expect(picture).toBeVisible();
  await expect.poll(() => picture.locator('img').evaluate(image => (image as HTMLImageElement).naturalWidth)).toBeGreaterThan(0);
  await picture.click();
  await expect(page.getByRole('dialog', { name: 'fixture-peer profile picture' })).toBeVisible();
  await page.keyboard.press('Escape');
  await expect(page.getByRole('dialog', { name: 'fixture-peer profile picture' })).toHaveCount(0);

  await page.locator('#user-view-shares').click();
  await expect(navigation.getByRole('button', { name: 'Users', exact: true })).toHaveAttribute('aria-current', 'page');
  await expect(page).toHaveURL(/\/shares\/fixture-peer$/);
  await expect(card).toHaveCount(0);
  await expect(page.getByTestId('shares-username')).toHaveText('fixture-peer');
  await expect(page.getByText('Selected.txt', { exact: true })).toBeVisible();
  await page.locator('#user-view-user').click();
  await expect(navigation.getByRole('button', { name: 'Users', exact: true })).toHaveAttribute('aria-current', 'page');
  await expect(card).toBeVisible();

  await expect(card.locator('[data-presence]')).toHaveAttribute('data-presence', 'online');
  expect(profileReads).toEqual(['/api/users/fixture-peer/profile']);
  const refreshed = page.waitForResponse(response => response.url().includes('/api/users/fixture-peer/profile?refresh=true'));
  await page.getByTestId('refresh-user-profile').click();
  expect((await refreshed).ok()).toBeTruthy();
  expect(profileReads).toHaveLength(2);

  // Actual peer-section failures, not fabricated HTTP DTOs. A successful zero
  // must remain zero/false, whereas an omitted unknown must not become either.
  const infoResponse = page.waitForResponse(response => new URL(response.url()).pathname === '/api/users/info-unavailable-peer/profile');
  await input.fill('info-unavailable-peer');
  await input.press('Enter');
  const info = await (await infoResponse).json();
  expect(info).not.toHaveProperty('hasFreeUploadSlot');
  expect(info.statistics.state).toBe('Available');
  await expect(card.locator('.slot-state')).toHaveText('Slot unknown');
  await expect(card.locator('.user-capacity-inline strong')).toHaveText(['—', '—']);
  await expect(card.locator('.user-profile-stats strong')).toHaveText(['0', '0', '—', '0']);
  await expect(card.getByLabel('Profile section availability')).toContainText('Info unavailable');

  // Files shows the same user, and the sidebar returns to the view left open.
  await page.locator('#user-view-shares').click();
  await expect(page).toHaveURL(/\/shares\/info-unavailable-peer$/);
  await expect(input).toHaveAttribute('aria-label', 'Browse user files');
  await expect(input).toHaveValue('info-unavailable-peer');
  await expect(page.locator('[data-testid="pending-username"], [data-testid="shares-username"]')).toHaveText('info-unavailable-peer');
  await navigation.getByRole('button', { name: 'Overview', exact: true }).click();
  await navigation.getByRole('button', { name: 'Users', exact: true }).click();
  await expect(page).toHaveURL(/\/shares\/info-unavailable-peer$/);

  await page.goto('/users/unreachable-peer');
  await expect(card.locator('[data-reason="peer-unreachable"]')).toBeVisible();
  await expect(card.getByLabel('Profile section availability').locator('span')).toHaveCount(1);

  const statisticsResponse = page.waitForResponse(response => new URL(response.url()).pathname === '/api/users/statistics-unavailable-peer/profile');
  await page.goto('/users/statistics-unavailable-peer');
  const statistics = await (await statisticsResponse).json();
  expect(statistics).not.toHaveProperty('sharedFileCount');
  expect(statistics.info.state).toBe('Available');
  await expect(card.locator('.slot-state')).toHaveText('No free slot');
  await expect(card.locator('.user-capacity-inline strong')).toHaveText(['0', '0']);
  await expect(card.locator('.user-profile-stats strong')).toHaveText(['—', '—', '—', '—']);
  await expect(card.getByLabel('Profile section availability')).toContainText('Statistics unavailable');
  expect(profileReads).toEqual([
    '/api/users/fixture-peer/profile', '/api/users/fixture-peer/profile', '/api/users/info-unavailable-peer/profile',
    '/api/users/unreachable-peer/profile',
    '/api/users/statistics-unavailable-peer/profile',
  ]);
  await page.setViewportSize({ width: 390, height: 900 });
  await page.emulateMedia({ colorScheme: 'dark' });
});

test('restores the user after reloading elsewhere without fetching peer shares again', async ({ page, daemon }) => {
  const navigation = page.getByRole('navigation', { name: 'Primary navigation' });
  await page.goto('/shares/fixture-peer');
  await expect(page.getByText('Selected.txt', { exact: true })).toBeVisible();
  await navigation.getByRole('button', { name: 'Overview', exact: true }).click();
  await page.reload();
  await navigation.getByRole('button', { name: 'Users', exact: true }).click();
  await expect(page).toHaveURL(/\/users\/fixture-peer$/);
  await expect(page.locator('.user-profile-card h2')).toHaveText('fixture-peer');
  await page.locator('#user-view-shares').click();
  await expect(page).toHaveURL(/\/shares\/fixture-peer$/);
  await expect(page.getByText('Selected.txt', { exact: true })).toBeVisible();
  // Restored after a reload: the shares are the ones just viewed, not worth dating.
  await expect(page.getByTestId('shares-fetched')).toHaveCount(0);
  // Opening the user again reuses the stored shares, and says how old they are.
  await page.goto('/shares/unicode-peer');
  await expect(page.getByTestId('shares-username')).toHaveText('unicode-peer');
  await expect(page.getByTestId('shares-fetched')).toHaveCount(0);
  // A link typed into the search bar continues in the Users page's field, which opens it.
  const input = page.locator('#user-lookup');
  await page.locator('#global-search-simple').pressSequentially('slsk://fixture-peer/');
  await expect(input).toBeFocused();
  await expect(input).toHaveValue('slsk://fixture-peer/');
  await expect(page.locator('#global-search-simple')).toHaveValue('');
  await input.press('Enter');
  await expect(page.getByTestId('shares-username')).toHaveText('fixture-peer');
  await expect(page.getByTestId('shares-fetched')).toContainText('Fetched');
  await page.locator('#user-view-user').click();
  await page.locator('#user-view-shares').click();
  await expect(page.getByTestId('shares-fetched')).toContainText('Fetched');
  await page.reload();
  await expect(page.getByTestId('shares-fetched')).toContainText('Fetched');
  await page.getByTestId('refresh-user-shares').click();
  await expect(page.getByTestId('shares-fetched')).toHaveCount(0);
  await daemon.command('report-peer-browses');
  expect(daemon.logs().filter(line => line.startsWith('E2E_METRIC peer-browses ')).at(-1)).toBe('E2E_METRIC peer-browses count=3');
});

test('refreshes shares explicitly and preserves the displayed tree and selections until success', async ({ page, daemon }) => {
  await page.goto('/shares/fixture-peer');
  const file = page.locator('.share-tree-row.file').filter({ has: page.getByText('Selected.txt', { exact: true }) });
  await expect(file).toBeVisible();
  await file.getByRole('checkbox').check();
  const filter = page.getByRole('textbox', { name: 'Filter user shares' });
  await filter.fill('Selected');
  await expect(page.locator('.shares-filter-count:visible')).toBeVisible();
  const refresh = page.getByTestId('refresh-user-shares');
  await daemon.command('fail-next-peer-browse');
  await daemon.command('hold-directory-browse');
  await refresh.click();
  await expect(refresh).toBeDisabled();
  await expect(file.getByRole('checkbox')).toBeChecked();
  await daemon.command('release-directory-browse');
  await expect(page.getByRole('alert')).toContainText('Shares unavailable');
  await expect(refresh).toBeEnabled();
  await expect(file.getByRole('checkbox')).toBeChecked();

  // Retrying uses a new shared generation; only success replaces the old tree.
  await daemon.command('hold-directory-browse');
  await refresh.click();
  await expect(refresh).toBeDisabled();
  await expect(file.getByRole('checkbox')).toBeChecked();
  await daemon.command('release-directory-browse');
  await expect(refresh).toBeEnabled();
  await expect(page.getByRole('alert')).toHaveCount(0);
  await expect(file.getByRole('checkbox')).not.toBeChecked();
  await expect(filter).toHaveValue('Selected');
  await daemon.command('report-peer-browses');
  expect(daemon.logs().filter(line => line.startsWith('E2E_METRIC peer-browses ')).at(-1)).toBe('E2E_METRIC peer-browses count=3');
});

test('distinguishes offline profiles from failed status lookups and follows live recovery', async ({ page, daemon }) => {
  const card = page.locator('.user-profile-card');
  const presence = card.locator('[data-presence]');

  await page.goto('/users/status-unavailable-peer');
  await expect(presence).toHaveAttribute('data-presence', 'unavailable');
  await expect(presence).toHaveText('Status unavailable');
  const unavailableColor = await presence.evaluate(element => getComputedStyle(element).color);

  // A failed watch alone says nothing about whether the peer is offline.
  // Here the info request independently confirms it.
  await page.goto('/users/offline-info-peer');
  await expect(presence).toHaveAttribute('data-presence', 'offline');
  await expect(presence).toHaveText('Offline');
  await expect(card.getByLabel('Profile section availability')).toHaveCount(0);
  expect(await presence.evaluate(element => getComputedStyle(element).color)).not.toBe(unavailableColor);

  // A live update takes precedence over the cached offline profile.
  await daemon.command('profile-peer-online');
  await expect(presence).toHaveAttribute('data-presence', 'online');

  await page.goto('/users/offline-peer');
  await expect(presence).toHaveAttribute('data-presence', 'offline');
  await expect(presence).toHaveText('Offline');
  await expect(card.getByLabel('Profile section availability')).toHaveCount(0);
});

test('opens a pasted Soulseek link at its folder or file, and leaves the link without adding history', async ({ page }) => {
  // The link pasted after the app's address becomes the canonical share address.
  await page.goto('/slsk://fixture-peer/Fixture/Nested/');
  await expect(page).toHaveURL(/\/shares\/fixture-peer\/Fixture\/Nested\/$/);
  const filter = page.getByRole('textbox', { name: 'Filter user shares', exact: true });
  await expect(filter).toHaveValue('Fixture\\Nested');
  await expect(page.getByText('Nested.txt', { exact: true })).toBeVisible();
  await expect(page.getByText('Selected.txt', { exact: true })).toHaveCount(0);
  const entries = await page.evaluate(() => history.length);
  await filter.fill('Fixture\\Nested\\N');
  await filter.fill('Fixture');
  await expect(page).toHaveURL(/\/shares\/fixture-peer$/);
  expect(await page.evaluate(() => history.length)).toBe(entries);
  // The link also works pasted after /shares/.
  await page.goto('/shares/slsk://fixture-peer/Fixture/Nested/');
  await expect(page).toHaveURL(/\/shares\/fixture-peer\/Fixture\/Nested\/$/);
  await expect(filter).toHaveValue('Fixture\\Nested');
  // A file address ends in its name and still loads the app.
  await page.goto('/shares/fixture-peer/Fixture/Nested/Nested.txt');
  await expect(filter).toHaveValue('Fixture\\Nested\\Nested.txt');
  await expect(page.locator('.share-tree-row.file')).toHaveCount(1);
});

test('filters shared files through the daemon and restores the tree when cleared', async ({ page, daemon }) => {
  await page.clock.install();
  let measuringLiveBrowse = false;
  const lifecycleReads: string[] = [];
  const browseSnapshots: string[] = [];
  const profileReads: string[] = [];
  const filterQueries: string[] = [];
  page.on('request', request => {
    if (request.method() === 'GET' && new URL(request.url()).pathname.endsWith('/search'))
      filterQueries.push(new URL(request.url()).searchParams.get('query')!);
    if (request.method() === 'GET' && /^\/api\/users\/[^/]+\/profile$/.test(new URL(request.url()).pathname))
      profileReads.push(request.url());
    if (request.method() === 'GET' && /^\/api\/user-browses\/[^/]+\/snapshot$/.test(new URL(request.url()).pathname))
      browseSnapshots.push(request.url());
    if (measuringLiveBrowse && request.method() === 'GET'
      && /^\/api\/user-browses\/[^/]+$/.test(new URL(request.url()).pathname)) lifecycleReads.push(request.url());
  });
  await daemon.command('hold-directory-browse');
  try {
    await page.goto('/shares/fixture-peer');
    await expect(page.getByLabel('Connection status').locator('strong')).toContainText('Logged in');
    await expect(page.locator('.share-tree-row.file')).toHaveCount(0);
    measuringLiveBrowse = true;
    await page.clock.fastForward(5_000);
    expect(lifecycleReads).toEqual([]);
    expect(profileReads).toEqual([]);
  } finally {
    await daemon.command('release-directory-browse');
  }
  await expect(page.getByText('Selected.txt', { exact: true })).toBeVisible();
  expect(lifecycleReads).toEqual([]);
  expect(browseSnapshots).toHaveLength(1);
  const navigation = page.getByRole('navigation', { name: 'Primary navigation' });
  await navigation.getByRole('button', { name: 'Users', exact: true }).click();
  // Opening an address sets the search bar's mode to its view, and leaves its text alone.
  await expect(page.locator('#user-lookup')).toHaveValue('');
  await expect(page.getByRole('textbox', { name: 'Browse user files', exact: true })).toBeVisible();
  await expect(page).toHaveURL(/\/shares\/fixture-peer$/);
  await expect(page.getByText('Selected.txt', { exact: true })).toBeVisible();
  expect(profileReads).toEqual([]);
  expect(browseSnapshots).toHaveLength(1);
  expect(lifecycleReads).toEqual([]);
  const tree = page.locator('.share-tree');
  await expect(tree.locator('.share-tree-name')).toHaveText(['Fixture', 'Selected.txt', 'Unselected.txt', 'Nested']);
  let releaseFiles!: () => void;
  const heldFiles = new Promise<void>(resolve => { releaseFiles = resolve; });
  await page.route('**/api/user-browses/*/directories/*/files?*', async route => {
    await heldFiles;
    await route.continue();
  }, { times: 1 });
  const spinner = tree.getByRole('status', { name: 'Loading directory' });
  try {
    await page.getByRole('button', { name: 'Expand Nested', exact: true }).press('Enter');
    // The opening folder's own row carries the spinner; no row is inserted below it.
    await expect(spinner).toBeVisible();
    await expect(tree.locator('.share-tree-page')).toHaveCount(0);
  } finally {
    releaseFiles();
  }
  await expect(tree.locator('.share-tree-name')).toHaveText(['Fixture', 'Selected.txt', 'Unselected.txt', 'Nested', 'Nested.txt', 'Deep']);
  await expect(spinner).toHaveCount(0);
  await page.getByRole('button', { name: 'Collapse Nested', exact: true }).click();
  await expect(page.getByText('Nested.txt', { exact: true })).toHaveCount(0);
  // A folder's name is selectable; selecting it does not toggle the folder, a click does.
  const nested = tree.locator('.share-tree-row.folder').filter({ has: page.getByText('Nested', { exact: true }) });
  expect(await selectByDragging(page, nested.locator('.share-tree-name'))).toBe('Nested');
  await expect(nested.locator('[data-keyboard-disclosure]')).toHaveAttribute('aria-expanded', 'false');
  await nested.locator('.share-tree-folder-meta').click();
  await expect(page.getByText('Nested.txt', { exact: true })).toBeVisible();
  await expect(nested.getByRole('checkbox')).not.toBeChecked();
  // Files picked one by one download flat, so their folder stays partial until it is selected itself.
  await page.getByRole('button', { name: 'Expand Deep', exact: true }).click();
  for (const name of ['DeepOne.txt', 'DeepTwo.txt'])
    await page.locator('.share-tree-row.file').filter({ has: page.getByText(name, { exact: true }) }).getByRole('checkbox').check();
  const deep = page.getByRole('checkbox', { name: 'Select Fixture\\Nested\\Deep', exact: true });
  await expect(deep).not.toBeChecked();
  await expect(deep).toHaveJSProperty('indeterminate', true);
  await deep.click();
  await expect(deep).toBeChecked();
  await deep.click();
  await expect(page.locator('.share-tree-row.file').filter({ has: page.getByText('DeepOne.txt', { exact: true }) }).getByRole('checkbox')).not.toBeChecked();
  await page.getByRole('button', { name: 'Collapse Deep', exact: true }).click();
  await page.getByRole('button', { name: 'Collapse Nested', exact: true }).click();
  await expect(page.getByText('Nested.txt', { exact: true })).toHaveCount(0);
  const filter = page.getByRole('textbox', { name: 'Filter user shares', exact: true });
  // Rapid edits should coalesce, then reach the daemon promptly after typing.
  // Freeze time so a slow debounce cannot pass through assertion backoff.
  await page.clock.pauseAt(await page.evaluate(() => Date.now() + 1_000));
  await filter.fill('Uns');
  await page.clock.runFor(60);
  await filter.fill('Unse');
  await page.clock.runFor(60);
  await filter.fill('Unselected');
  await page.clock.runFor(300);
  await expect(page.locator('.shares-filter-count:visible')).toHaveText('1 file');
  expect(filterQueries).toEqual(['Unselected']);
  await filter.fill('');
  await page.clock.resume();
  // The cleared query settles before the next one is typed.
  await expect(page.locator('.shares-filter-count:visible')).toHaveCount(0);
  const filterRoute = '**/api/user-browses/*/search?**';
  await page.route(filterRoute, (request) => request.fulfill(failedRead));
  await filter.fill('Unselected');
  await expect(page.getByRole('alert')).toContainText('Share filter failed');
  await expect(page.locator('.shares-filter-count:visible')).toHaveCount(0);
  await expect(page.locator('.share-browser .search-results-empty')).toHaveCount(0);
  await page.unroute(filterRoute);
  await page.getByRole('button', { name: 'Retry', exact: true }).click();
  await expect(page.locator('.shares-filter-count:visible')).toHaveText('1 file');
  await expect(page.getByText('Unselected.txt', { exact: true })).toBeVisible();
  await expect(page.getByText('Selected.txt', { exact: true })).toHaveCount(0);
  const folderRow = page.locator('.share-tree-row.folder').filter({ has: page.getByText('Fixture', { exact: true }) });
  await expect(folderRow.getByRole('button', { name: 'Collapse Fixture', exact: true })).toBeEnabled();
  await expect(folderRow.locator('[data-keyboard-disclosure]')).toHaveAttribute('aria-expanded', 'true');
  await expect(folderRow.locator('.share-tree-folder-meta')).toHaveText('5 files');
  await expect(folderRow.locator('.share-tree-size')).toHaveText('640 B');
  const fileRow = page.locator('.share-tree-row.file');
  await folderRow.getByRole('button', { name: 'Collapse Fixture', exact: true }).click();
  await expect(fileRow).toHaveCount(0);
  await expect(folderRow.locator('[data-keyboard-disclosure]')).toHaveAttribute('aria-expanded', 'false');
  const previousQueries = [...filterQueries];
  await navigation.getByRole('button', { name: 'Overview', exact: true }).click();
  await navigation.getByRole('button', { name: 'Users', exact: true }).click();
  await expect(filter).toHaveValue('Unselected');
  await expect(folderRow.locator('[data-keyboard-disclosure]')).toHaveAttribute('aria-expanded', 'false');
  await expect(fileRow).toHaveCount(0);
  await expect(filter).toHaveValue('Unselected');
  await folderRow.getByRole('button', { name: 'Expand Fixture', exact: true }).click();
  await expect(fileRow).toHaveCount(1);
  await folderRow.focus();
  for (const key of ['ArrowLeft', 'ArrowRight', 'Enter']) {
    await page.keyboard.press(key);
    await expect(fileRow).toHaveCount(0);
    await page.keyboard.press(key);
    await expect(fileRow).toHaveCount(1);
  }
  expect(filterQueries).toEqual(previousQueries);
  expect(browseSnapshots).toHaveLength(1);
  await page.locator('.share-tree-row.file').getByRole('checkbox').check();
  await filter.fill('NoMatchingFilename');
  await expect(page.locator('.shares-filter-count:visible')).toHaveText('0 files');
  await expect(page.locator('.share-browser .search-results-empty')).toBeVisible();
  await expect(page.getByText('Unselected.txt', { exact: true })).toHaveCount(0);
  await expect(page.getByRole('button', { name: 'Download 1', exact: true })).toBeEnabled();
  await filter.fill('');
  await expect(page.getByText('Selected.txt', { exact: true })).toBeVisible();
  await expect(page.getByText('Unselected.txt', { exact: true })).toBeVisible();
  await expect(page.locator('.shares-filter-count:visible')).toHaveCount(0);
  await expect(page.locator('.share-tree-row.file').filter({ has: page.getByText('Unselected.txt', { exact: true }) }).getByRole('checkbox')).toBeChecked();
  await expect(tree.locator('.share-tree-name')).toHaveText(['Fixture', 'Selected.txt', 'Unselected.txt', 'Nested']);
  await expect(page.getByRole('checkbox', { name: 'Select Fixture', exact: true })).toHaveJSProperty('indeterminate', true);
  expect(profileReads).toEqual([]);
  await page.locator('#user-view-user').click();
  await expect(page.locator('.user-profile-description')).toContainText('A small shared library.');
  expect(profileReads).toHaveLength(1);
  await page.locator('#user-view-shares').click();
  await expect(tree.locator('.share-tree-name')).toHaveText(['Fixture', 'Selected.txt', 'Unselected.txt', 'Nested']);
  await expect(page.locator('.share-tree-row.file').filter({ has: page.getByText('Unselected.txt', { exact: true }) }).getByRole('checkbox')).toBeChecked();
  expect(profileReads).toHaveLength(1);
  expect(browseSnapshots).toHaveLength(1);
  // A click beside a folder's checkbox toggles that folder and keeps the rest of the selection.
  await nested.click({ position: { x: 12, y: 20 } });
  await expect(nested.getByRole('checkbox')).toBeChecked();
  await expect(page.locator('.share-tree-row.file').filter({ has: page.getByText('Unselected.txt', { exact: true }) }).getByRole('checkbox')).toBeChecked();
  // Viewing a peer's folder from filtered results opens its link: the address and the filter follow it.
  await filter.fill('Nest');
  const nestedFolder = tree.locator('.share-tree-row.folder').filter({ has: page.getByText('Nested', { exact: true }) });
  await nestedFolder.locator('[data-action="share-row-menu"]').click();
  await page.locator('[data-testid="view-share-folder"]').click();
  await expect(page).toHaveURL(/\/shares\/fixture-peer\/Fixture\/Nested\/?$/);
  await expect(filter).toHaveValue('Fixture\\Nested');
  await expect(page.getByText('Nested.txt', { exact: true })).toBeVisible();
  // Back returns to the filter it replaced, and Forward to the folder.
  await page.goBack();
  await expect(filter).toHaveValue('Nest');
  await expect(page).toHaveURL(/\/shares\/fixture-peer$/);
  await page.goForward();
  await expect(filter).toHaveValue('Fixture\\Nested');
});

test('filters Unicode share names without changing the selected download identity', async ({ page }) => {
  await page.setViewportSize({ width: 390, height: 900 });
  await page.emulateMedia({ colorScheme: 'dark' });
  await page.goto('/shares/unicode-peer');
  await expect(page.locator('.share-tree-row.file')).toHaveCount(4);
  const filter = page.getByRole('textbox', { name: 'Filter user shares', exact: true });
  async function applyFilter(query: string) {
    const completed = page.waitForResponse(response => response.request().method() === 'GET'
      && new URL(response.url()).pathname.endsWith('/search')
      && new URL(response.url()).searchParams.get('query') === query);
    await filter.fill(query);
    const response = await completed;
    expect(response.ok(), await response.text()).toBe(true);
    await response.finished();
  }
  await applyFilter('აbc');
  await expect(page.locator('.shares-filter-count:visible')).toHaveText('2 files');
  await expect(page.locator('.share-tree-row.file .share-tree-name')).toHaveText(['აbc.txt', 'Აbc.txt']);
  // Down from the filter enters the tree; Up from its first row returns to the filter.
  await filter.press('ArrowDown');
  await expect(page.locator('.share-tree-row.keyboard-current')).toHaveCount(1);
  await page.keyboard.press('ArrowUp');
  await expect(filter).toBeFocused();
  const matches = page.locator('.share-tree-row.file');
  await matches.first().locator('.share-tree-name').click();
  await matches.last().locator('.share-tree-name').click();
  await expect(matches.locator('input:checked')).toHaveCount(2);
  await matches.first().locator('.share-tree-name').click();
  await expect(matches.last().getByRole('checkbox')).toBeChecked();
  await matches.last().focus();
  await matches.first().click({ modifiers: ['Shift'] });
  await expect(matches.locator('input:checked')).toHaveCount(2);
  await page.keyboard.press('Shift+ArrowDown');
  await expect(matches.first().getByRole('checkbox')).not.toBeChecked();
  await expect(matches.last().getByRole('checkbox')).toBeChecked();
  await matches.first().getByRole('checkbox').check();
  await page.keyboard.press('Shift+ArrowDown');
  await expect(matches.first().getByRole('checkbox')).not.toBeChecked();
  await expect(matches.last().getByRole('checkbox')).toBeChecked();
  await page.keyboard.press('Shift+ArrowUp');
  await expect(matches.locator('input:checked')).toHaveCount(2);
  await matches.first().getByRole('checkbox').uncheck();
  await page.keyboard.press('Shift+ArrowDown');
  await expect(matches.locator('input:checked')).toHaveCount(0);
  await page.keyboard.press('Shift+ArrowUp');
  await expect(matches.first().getByRole('checkbox')).not.toBeChecked();
  await expect(matches.last().getByRole('checkbox')).toBeChecked();
  await applyFilter('Empty');
  await expect(page.locator('.shares-filter-count:visible')).toHaveText('0 files');
  await expect(page.locator('.share-tree-row.file')).toHaveCount(0);
  const empty = page.locator('.share-tree-row.folder').filter({ has: page.getByText('Empty', { exact: true }) });
  await expect(empty).toContainText('0 files');
  await applyFilter('ſound');
  await expect(page.locator('.shares-filter-count:visible')).toHaveText('1 file');
  await expect(page.locator('.share-tree-row.file .share-tree-name')).toHaveText(['ſound.txt']);
  const tiedDirectory = page.locator('.share-tree-row.folder')
    .filter({ has: page.getByText('ſound.txt', { exact: true }) });
  await expect(tiedDirectory).toContainText('0 files');
  await expect(page.getByRole('button', { name: 'Download 1', exact: true })).toBeEnabled();
  await applyFilter('sound');
  await expect(page.locator('.shares-filter-count:visible')).toHaveText('1 file');
  await expect(page.locator('.share-tree-row.file .share-tree-name')).toHaveText(['sound.txt']);
  await expect(page.getByRole('button', { name: 'Download 1', exact: true })).toBeEnabled();
  await page.getByRole('button', { name: 'Download options', exact: true }).click();
  await page.getByRole('button', { name: 'Profiles', exact: true }).click();
  await page.getByRole('checkbox', { name: 'download-preset', exact: true }).check();
  await page.getByRole('button', { name: 'Profiles', exact: true }).click();
  await expect(page.getByRole('checkbox', { name: 'Skip existing downloads', exact: true })).not.toBeChecked();
  const submitted = page.waitForRequest(request => request.method() === 'POST'
    && /\/api\/user-browses\/[^/]+\/downloads$/.test(new URL(request.url()).pathname));
  await page.getByRole('button', { name: 'Download 1', exact: true }).click();
  expect((await submitted).postDataJSON().options.profileNames).toEqual(['download-preset']);
  await expect(page.locator('.app-notification')).toContainText('1 download requested');
  await expect(page.locator('.share-tree-row input[type=checkbox]:checked')).toHaveCount(0);
  await expect(page.locator('.floating-download-options-popover')).toHaveCount(0);
  await page.goto('/downloads');
  const file = page.locator('.folder-item-card');
  await expect(file).toHaveCount(1);
  await expect(file.getByRole('button', { name: 'Complete', exact: true })).toBeVisible();
  await expect(file).toContainText('Აbc.txt');
  const response = await page.request.get('/api/transfers?direction=Download&limit=100');
  expect(response.ok(), await response.text()).toBe(true);
  const transfers = (await response.json() as Schema<'TransferTimelinePageDto'>).items;
  expect(transfers).toHaveLength(1);
  expect(transfers[0]).toMatchObject({
    identity: { username: 'unicode-peer', filename: 'Library\\Აbc.txt' }, status: { terminalOutcome: 'Succeeded' },
  });
  expect((await stat(transfers[0]!.status.localPath!)).size).toBe(128);
});

test('excludes an unloaded subfolder and restores a deeper branch with a file exception', async ({ page }) => {
  await page.route('**/api/user-browses/*/directories/*/files?*', route => {
    const url = new URL(route.request().url());
    url.searchParams.set('limit', '1');
    return route.continue({ url: url.toString() });
  });
  await page.goto('/shares/fixture-peer');
  await expect(page.getByText('Selected.txt', { exact: true })).toBeVisible();
  await page.keyboard.press('ArrowDown');
  await expect(page.locator('.share-tree-row').first()).toBeFocused();
  await page.keyboard.press('Escape');
  await expect(page.locator('.share-tree-row.keyboard-current')).toHaveCount(0);
  await page.keyboard.press('ArrowDown');
  await expect(page.locator('.share-tree-row').first()).toBeFocused();
  // A pointer press outside the tree; the page's own padding holds nothing to activate.
  await page.locator('main').click({ position: { x: 4, y: 4 } });
  await expect(page.locator('.share-tree-row.keyboard-current')).toHaveCount(0);
  await page.keyboard.press('ArrowDown');
  await expect(page.locator('.share-tree-row').first()).toBeFocused();
  await page.keyboard.press('ArrowDown');
  await expect(page.locator('.share-tree-row.file').first()).toBeFocused();
  await page.keyboard.press('ArrowDown');
  await expect(page.locator('.share-tree-row.folder').filter({ hasText: 'Nested' })).toBeFocused();
  await page.keyboard.press('ArrowDown');
  await expect(page.locator('.share-tree-row.file').filter({ hasText: 'Unselected.txt' })).toBeFocused();
  const files = page.locator('.share-tree-row.file');
  const folderRow = page.locator('.share-tree-row.folder').last();
  await files.first().locator('.share-tree-name').click();
  await files.last().locator('.share-tree-name').click();
  await expect(files.locator('input:checked')).toHaveCount(2);
  await page.locator('.floating-deselect-action').click();
  await folderRow.getByRole('checkbox').check();
  await files.first().click({ modifiers: ['Control'] });
  await files.last().getByRole('checkbox').click({ modifiers: ['Shift'] });
  await expect(files.locator('input:checked')).toHaveCount(2);
  await expect(folderRow.getByRole('checkbox')).toBeChecked();
  await page.keyboard.press('Shift+ArrowUp');
  await expect(files.locator('input:checked')).toHaveCount(1);
  await expect(folderRow.getByRole('checkbox')).toBeChecked();
  await files.last().click({ modifiers: ['Shift'] });
  await expect(files.locator('input:checked')).toHaveCount(2);
  await expect(folderRow.getByRole('checkbox')).toBeChecked();
  await files.last().click();
  await expect(files.first().getByRole('checkbox')).toBeChecked();
  await expect(files.last().getByRole('checkbox')).not.toBeChecked();
  await expect(folderRow.getByRole('checkbox')).toBeChecked();
  await page.locator('.floating-deselect-action').click();
  await files.last().focus();
  await page.keyboard.press('ArrowUp');
  await page.keyboard.press('ArrowUp');
  await page.keyboard.press('Space');
  await expect(page.getByRole('checkbox', { name: 'Select Fixture', exact: true })).toBeChecked();
  const nested = page.locator('.share-tree-row.folder').filter({ has: page.getByText('Nested', { exact: true }) }).getByRole('checkbox');
  await nested.uncheck();
  await expect(page.getByRole('button', { name: 'Download 2', exact: true })).toBeEnabled();
  await page.locator('.share-tree-row.folder').filter({ has: page.getByText('Nested', { exact: true }) }).focus();
  await page.keyboard.press('ArrowRight');
  const deep = page.locator('.share-tree-row.folder').filter({ has: page.getByText('Deep', { exact: true }) }).getByRole('checkbox');
  await deep.check();
  await expect(page.getByRole('button', { name: 'Download 4', exact: true })).toBeEnabled();
  await expect(nested).toHaveJSProperty('indeterminate', true);
  await page.locator('.share-tree-row.file').filter({ hasText: 'Unselected.txt' }).focus();
  await page.keyboard.press('Shift+ArrowDown');
  await expect(nested).toBeChecked();
  await page.keyboard.press('Shift+ArrowUp');
  await expect(nested).toHaveJSProperty('indeterminate', true);
  await expect(deep).toBeChecked();
  await page.getByRole('button', { name: 'Expand Deep', exact: true }).click();
  await page.locator('.share-tree-row.file').filter({ has: page.getByText('DeepOne.txt', { exact: true }) }).getByRole('checkbox').uncheck();
  await page.locator('.share-tree-row.file').filter({ has: page.getByText('DeepOne.txt', { exact: true }) }).getByRole('checkbox').focus();
  await expect(page.getByRole('button', { name: 'Download 3', exact: true })).toBeEnabled();
  await page.keyboard.press('Enter');
  await expect(page.getByText('3 downloads requested', { exact: true })).toHaveCount(0);
  await page.keyboard.press('Control+Enter');
  await expect(page.getByText('3 downloads requested', { exact: true })).toBeVisible();
  await page.goto('/downloads');
  await expect(page.locator('.folder-item-card')).toHaveCount(1);
  await expect(page.locator('.folder-file-row')).toHaveCount(3);
  await expect(page.locator('.folder-subfolder-path')).toHaveText(['Nested', 'Deep']);
  await expect(page.locator('.folder-file-path')).toHaveText(['Selected.txt', 'Unselected.txt', 'DeepTwo.txt']);
  await expect(page.locator('.folder-file-row').filter({ hasText: 'Nested.txt' })).toHaveCount(0);
  await expect(page.locator('.folder-file-row').filter({ hasText: 'DeepOne.txt' })).toHaveCount(0);
});

test('retries a failed profile request and opens a conversation with that exact user', async ({ page }) => {
  const username = 'Profile Peer';
  const route = '**/api/users/*/profile?**';
  const releaseSnapshot = await deferInitialDaemonSnapshot(page);
  try {
    await page.route(route, (request) => request.fulfill(failedRead));
    await page.goto(`/users/${encodeURIComponent(username)}`);
    await expect(page.getByRole('alert')).toContainText('Profile unavailable');
    await expect(page.getByTestId('pending-username')).toHaveText(username);
    await page.unroute(route);
    await page.getByRole('button', { name: 'Retry', exact: true }).click();
    await expect(page.getByRole('heading', { name: username, exact: true })).toBeVisible();
    await expect(page.getByRole('alert')).toHaveCount(0);
    await expect(page.locator('[data-presence]')).toHaveAttribute('data-presence', 'checking');
  } finally { releaseSnapshot(); }
  await expect(page.getByLabel('Connection status')).toContainText('Logged in');
  await expect(page.locator('[data-presence]')).toHaveAttribute('data-presence', 'online');
  await page.getByRole('button', { name: 'Message', exact: true }).click();
  await expect(page.getByRole('textbox', { name: 'Message', exact: true })).toHaveAttribute('placeholder', `Message ${username}…`);
  await expect(page).toHaveURL(new RegExp(`/chat/users/${encodeURIComponent(username)}$`));
});
