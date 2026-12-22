import { test, expect, jobRequest } from './fixtures';
import type { Schema } from '../src/api/types';

test.use({ uploadShares: true });

test('announces configuration problems once until resolved, using live state', async ({ page, daemon }) => {
  const statusRequests: string[] = [];
  page.on('request', request => {
    if (/\/api\/server\/(status|info)$/.test(new URL(request.url()).pathname)) statusRequests.push(request.url());
  });
  await page.goto('/jobs');
  const dialog = page.getByRole('dialog');
  await daemon.command('configuration:true:true:false');
  await expect(dialog).toBeVisible();
  await page.keyboard.press('Escape');
  await expect(dialog).toHaveCount(0);

  await page.getByRole('button', { name: 'System', exact: true }).click();
  const notices = page.locator('.system-page > [role=tabpanel] > .resource-state-notice');
  await expect(notices).toHaveCount(1);
  await page.reload();
  await expect(notices).toHaveCount(1);
  await expect(page.getByRole('region', { name: 'Daemon', exact: true }).locator('dd').first()).not.toHaveText('—');
  let initialRequests = statusRequests.length;
  await expect(dialog).toHaveCount(0);

  // An error still interrupts an already-dismissed restart notice. Both pieces
  // of information share one modal, dismissed together rather than stacked.
  await daemon.command('configuration:true:true:true');
  await expect(dialog).toBeVisible();
  await expect(dialog.getByRole('alert')).toBeVisible();
  await expect(notices).toHaveCount(2);
  // Assert transport/rendering of diagnostic data, not application wording.
  const status = await (await page.request.get('/api/server/status')).json() as Schema<'ServerStatusDto'>;
  await expect(dialog.getByRole('alert')).toContainText(status.configuration!.error!);
  await expect(dialog.getByRole('alert')).toContainText(String(status.configuration!.errorLine));
  await expect(notices.and(page.getByRole('alert'))).toContainText(status.configuration!.error!);
  await dialog.getByRole('button').click();
  await expect(dialog).toHaveCount(0);
  expect(statusRequests).toHaveLength(initialRequests);
  // Errors remain prominent on a full reload, unlike the dismissed restart.
  await page.reload();
  await expect(dialog.getByRole('alert')).toBeVisible();
  await expect(notices).toHaveCount(2);
  await page.keyboard.press('Escape');
  initialRequests = statusRequests.length;
  await daemon.command('terminal-transfer-committed');

  // Recovery clears the failure latch without repeating the pending restart,
  // which System would not interrupt with anyway.
  await daemon.command('configuration:true:true:false');
  await expect(notices).toHaveCount(1);
  await page.getByRole('button', { name: 'Downloads', exact: true }).click();
  await expect(page.locator('.system-page')).toHaveCount(0);
  await expect(dialog).toHaveCount(0);
  await page.getByRole('button', { name: 'System', exact: true }).click();
  await expect(notices).toHaveCount(1);
  // Opening System loads its status once; live state alone drives the rest.
  await expect(page.getByRole('region', { name: 'Daemon', exact: true }).locator('dd').first()).not.toHaveText('—');
  initialRequests = statusRequests.length;
  await daemon.command('configuration:true:true:true');
  await expect(dialog.getByRole('alert')).toBeVisible();
  await page.keyboard.press('Escape');
  await daemon.command('configuration:true:false:false');
  await expect(notices).toHaveCount(0);
  await daemon.command('configuration:true:true:false');
  // The System page announces a new restart in place, beside its restart button;
  // elsewhere it interrupts once.
  await expect(notices).toHaveCount(1);
  await expect(dialog).toHaveCount(0);
  expect(statusRequests).toHaveLength(initialRequests);
  await page.getByRole('button', { name: 'Downloads', exact: true }).click();
  await expect(dialog).toBeVisible();
});

test('browses the served catalog and confirms cleanup without deleting active work', async ({ page, daemon }) => {
  const requests: string[] = [];
  page.on('request', request => requests.push(`${request.method()} ${new URL(request.url()).pathname}`));
  const status = page.waitForResponse(response => new URL(response.url()).pathname === '/api/server/status');
  await page.goto('/system');
  await expect(page.getByRole('heading', { name: 'System', exact: true })).toBeVisible();
  await expect(page.getByRole('tab', { name: 'Status', exact: true })).toHaveAttribute('aria-selected', 'true');
  expect((await status).ok()).toBe(true);
  expect(requests.filter(path => path.includes('/auth/keys'))).toEqual([]);
  // A scan publishes several unrelated daemon updates. Status must render those
  // without fetching the same connection/storage details again.
  const detailReads = () => requests.filter(path => path === 'GET /api/server/status' || path === 'GET /api/server/info').length;
  const initialReads = detailReads();
  await page.getByRole('button', { name: 'Rescan shares', exact: true }).click();
  await expect(page.locator('.system-page .resource-state-notice[role=status] .notice-dismiss')).toBeVisible();
  await expect(page.getByRole('button', { name: 'Rescan shares', exact: true })).toBeEnabled();
  expect(detailReads()).toBe(initialReads);
  expect(requests.filter(path => path.includes('/sharing/catalogs/'))).toHaveLength(0);

  // Logging out of Soulseek holds until logging in again; the daemon stays reachable.
  const session = async () => (await (await page.request.get('/api/server/status')).json() as Schema<'ServerStatusDto'>).soulseekClient;
  await page.locator('#soulseek-session').click();
  await expect(page.locator('.status-dot')).toHaveClass(/warning/);
  expect(await session()).toMatchObject({ isReady: false, loggedOut: true });
  // The sidebar's connection status offers the same from any page.
  await page.getByLabel('Connection status').click();
  await page.getByTestId('app-menu-soulseek-session').click();
  await expect(page.locator('.status-dot')).not.toHaveClass(/warning/);
  expect(await session()).toMatchObject({ isReady: true, loggedOut: false });

  await page.getByRole('tablist', { name: 'System sections' }).getByRole('tab', { name: 'Shares', exact: true }).click();
  await expect(page.getByRole('button', { name: 'Expand Album', exact: true })).toBeVisible();
  await page.getByRole('button', { name: 'Expand Album', exact: true }).click();
  await expect(page.getByText('Uploaded.txt', { exact: true })).toBeVisible();
  // Root directories, Public's children, and Album's files: no requests for
  // Public's known-empty file list or Album's known-empty child directories.
  expect(requests.filter(path => path.includes('/sharing/catalogs/'))).toHaveLength(3);
  await expect(page.locator('.share-tree input[type=checkbox]')).toHaveCount(0);
  // Your own shares have no address: viewing a folder from filtered results fills in the filter.
  const albumRow = page.locator('.share-tree-row.folder').filter({ has: page.getByText('Album', { exact: true }) });
  await albumRow.locator('[data-action="share-row-menu"]').click();
  await expect(page.locator('[data-testid="view-share-folder"]')).toHaveCount(0);
  await page.keyboard.press('Escape');
  await page.getByRole('textbox', { name: 'Filter user shares' }).fill('Album');
  await albumRow.locator('[data-action="share-row-menu"]').click();
  await page.locator('[data-testid="view-share-folder"]').click();
  await expect(page.getByRole('textbox', { name: 'Filter user shares' })).toHaveValue(/\\Album$/);
  await expect(page).toHaveURL(/\/system\/shares$/);
  await page.goBack();
  await expect(page.getByRole('textbox', { name: 'Filter user shares' })).toHaveValue('Album');
  await page.goForward();
  await expect(page.getByRole('textbox', { name: 'Filter user shares' })).toHaveValue(/\\Album$/);
  await page.getByRole('textbox', { name: 'Filter user shares' }).fill('Uploaded');
  await expect(page.locator('.share-tree-row.file')).toHaveCount(1);
  expect(requests.some(path => path.includes('/user-browses'))).toBe(false);
  const catalog = await (await page.request.get('/api/sharing')).json() as Schema<'SharingStateDto'>;
  const generation = catalog.catalog.generationId!;
  const oldPage = await page.request.get(`/api/sharing/catalogs/${generation}/directories?limit=1`);
  expect(oldPage.ok()).toBe(true);

  await page.getByRole('tab', { name: 'Cleanup', exact: true }).click();
  expect(requests.filter(path => path.includes('/auth/keys'))).toEqual([]);
  await page.getByRole('tablist', { name: 'System sections' }).getByRole('tab', { name: 'Shares', exact: true }).click();
  await expect(page.getByRole('textbox', { name: 'Filter user shares' })).toHaveValue('Uploaded');
  const scanComplete = page.waitForResponse(response => new URL(response.url()).pathname.includes('/sharing/catalogs/')
    && !new URL(response.url()).pathname.includes(generation) && response.ok());
  await page.getByRole('button', { name: 'Rescan shares', exact: true }).click();
  await scanComplete;
  await expect(page.getByRole('textbox', { name: 'Filter user shares' })).toHaveValue('Uploaded');
  await expect(page.locator('.share-tree-row.file')).toHaveCount(1);
  expect((await page.request.get(`/api/sharing/catalogs/${generation}/directories`)).status()).toBe(409);

  expect((await page.request.post('/api/jobs/delete-completed', { data: {} })).status()).toBe(400);

  const completed = await (await page.request.post('/api/jobs', { data: jobRequest('Search', { queryText: 'Fixture' }) })).json() as Schema<'JobSummaryDto'>;
  await daemon.command(`wait-job-complete:${completed.jobId}`);
  await daemon.command('staged-search');
  const active = await (await page.request.post('/api/jobs', { data: jobRequest('Search', { queryText: 'Still searching' }) })).json() as Schema<'JobSummaryDto'>;
  await daemon.command('wait-search-started');
  await page.getByRole('tab', { name: 'Cleanup', exact: true }).click();
  const dialog = page.getByRole('dialog');
  for (const id of ['searches', 'jobs', 'downloads', 'uploads']) {
    await page.getByTestId(`cleanup-${id}`).click();
    await expect(dialog).toBeVisible();
    await expect(dialog.getByTestId('cleanup-confirm')).toBeVisible();
    await dialog.getByRole('button', { name: 'Cancel', exact: true }).click();
    await expect(page.getByRole('dialog')).toHaveCount(0);
  }
  expect(requests.filter(path => path === 'POST /api/transfers/remove')).toEqual([]);
  expect(requests.filter(path => path === 'POST /api/jobs/delete-completed')).toEqual([]);
  await page.getByTestId('cleanup-searches').click();
  const deleted = page.waitForResponse(response => new URL(response.url()).pathname === '/api/jobs/delete-completed');
  await dialog.getByTestId('cleanup-confirm').click();
  expect(await (await deleted).json()).toMatchObject({ deletedSubmissions: 1, deletedJobs: 1 });
  expect((await page.request.get(`/api/jobs/${completed.jobId}`)).status()).toBe(404);
  expect((await page.request.get(`/api/jobs/${active.jobId}`)).status()).toBe(200);
  await daemon.command('finish-search');

  await page.goto('/uploads');
  await daemon.command('fail-next-upload');
  await daemon.command('request-upload');
  await expect(page.locator('.folder-item-card').filter({ hasText: 'Uploaded.txt' }).getByRole('button', { name: 'Failed', exact: true })).toBeVisible();
  await page.goto('/system/cleanup');
  await page.getByTestId('cleanup-uploads').click();
  const removed = page.waitForResponse(response => new URL(response.url()).pathname === '/api/transfers/remove');
  await page.getByRole('dialog').getByTestId('cleanup-confirm').click();
  const receipt = await removed;
  expect(receipt.request().postDataJSON()).toEqual({ direction: 'Upload' });
  expect(await receipt.json()).toMatchObject({ succeededCount: 1, failedCount: 0 });
  await page.goto('/uploads');
  await expect(page.locator('.file-item-card')).toHaveCount(0);

});


test('applies configured search defaults and theme before JavaScript, including automatic theme changes', async ({ page, daemon, browser }) => {
  await page.emulateMedia({ colorScheme: 'light' });
  await page.goto('/');
  const darkBackground = await page.locator('body').evaluate(element => getComputedStyle(element).backgroundColor);
  await expect(page.locator('html')).toHaveAttribute('data-theme', 'flat');
  await expect(page.locator('body')).toHaveCSS('background-color', 'rgb(14, 15, 16)');
  await expect(page.getByRole('button', { name: /^Search result mode:/ })).toHaveAttribute('aria-label', /Album Search/);

  await expect(page.locator('.sidebar-nav .nav-icon').first()).toBeHidden();
  await daemon.command('webui-settings:flat:light:track:upload-speed:false:true');
  // Even the unauthenticated shell renders the configured theme without JS.
  const context = await browser.newContext({ javaScriptEnabled: false, colorScheme: 'dark' });
  let lightBackground: string;
  try {
    const shell = await context.newPage();
    await shell.goto(new URL('/index.html', page.url()).href);
    lightBackground = await shell.locator('body').evaluate(element => getComputedStyle(element).backgroundColor);
    expect(lightBackground).not.toBe(darkBackground);
    await expect(shell.locator('html')).toHaveAttribute('data-search-sort', 'upload-speed');
    await expect(shell.locator('html')).toHaveAttribute('data-file-type-labels', 'off');
  } finally { await context.close(); }
  await page.reload();
  await expect(page.getByRole('button', { name: /^Search result mode:/ })).toHaveAttribute('aria-label', /Track Search/);
  await expect(page.locator('body')).toHaveCSS('background-color', lightBackground);
  await expect(page.locator('.sidebar-nav .nav-icon').first()).toBeVisible();

  await daemon.command('webui-settings:flat:auto:album-groups:relevance');
  await page.goto('/system');
  await expect(page.getByRole('button', { name: /^Search result mode:/ })).toHaveAttribute('aria-label', /Album Groups/);
  await expect(page.locator('body')).toHaveCSS('background-color', lightBackground);
  await page.emulateMedia({ colorScheme: 'dark' });
  await expect(page.locator('body')).toHaveCSS('background-color', darkBackground);
});
