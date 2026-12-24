import { expect, test, deferInitialDaemonSnapshot, chooseSearchMode } from './fixtures';
import type { WebSocketRoute } from '@playwright/test';

// Authenticate normally, then exercise unavailable application reads/streams.
// A failed initial session check is covered by the authentication journey.

test('keeps initial loading separate from unavailable jobs, transfers and daemon status', async ({ page }) => {
  const releaseSnapshot = await deferInitialDaemonSnapshot(page);
  let releaseTransfers!: () => void;
  const transfers = new Promise<void>(resolve => { releaseTransfers = resolve; });
  await page.route('**/api/transfers/timeline', async route => {
    await transfers;
    await route.continue();
  });
  await page.addInitScript(() => {
    const notices: string[] = [];
    Object.assign(window, { initialFailureNotices: notices });
    const selector = '.resource-state-notice.unavailable, .resource-state-notice.offline';
    new MutationObserver(records => {
      for (const record of records) for (const node of record.addedNodes) {
        if (!(node instanceof Element)) continue;
        if (node.matches(selector)) notices.push(node.textContent ?? '');
        for (const notice of node.querySelectorAll(selector)) notices.push(notice.textContent ?? '');
      }
    }).observe(document, { childList: true, subtree: true });
  });
  try {
    for (const path of ['/jobs', '/jobs?tab=downloads', '/downloads', '/uploads']) {
      await page.goto(path);
      await expect(page.getByRole('status', { name: /^Loading (jobs|downloads|uploads)$/ })).toBeVisible();
      await expect(page.getByRole('alert')).toHaveCount(0);
      expect(await page.evaluate(() => (window as unknown as { initialFailureNotices: string[] }).initialFailureNotices)).toEqual([]);
    }
    await page.goto('/overview');
    await expect(page.locator('.health-badge')).toHaveText('Connecting');
    await expect(page.locator('.health-badge')).not.toHaveClass(/offline/);
    await page.goto('/system');
    await expect(page.locator('.status-card').filter({ has: page.getByRole('heading', { name: 'Soulseek', exact: true }) }).locator('dd').first()).toHaveText('Connecting');
  } finally { releaseSnapshot(); releaseTransfers(); }
});

test('keeps navigation and drafts usable while a deferred page loads', async ({ page }) => {
  const chatChunk = /\/assets\/ChatPage-[^/]+\.js$/;
  let release!: () => void;
  let requested!: () => void;
  const held = new Promise<void>(resolve => { release = resolve; });
  const started = new Promise<void>(resolve => { requested = resolve; });
  let chunkRequests = 0, chatReads = 0;
  page.on('request', request => {
    if (chatChunk.test(request.url())) chunkRequests++;
    if (new URL(request.url()).pathname.startsWith('/api/chat/')) chatReads++;
  });
  await page.route(chatChunk, async route => {
    requested();
    await held;
    await route.continue();
  });
  await page.goto('/');
  await expect(page.getByRole('heading', { name: 'Overview', exact: true })).toBeVisible();
  expect(chunkRequests).toBe(0);
  const draft = page.locator('#global-search-simple');
  await draft.fill('Keep this unfinished search');
  const navigation = page.getByRole('navigation', { name: 'Primary navigation' });
  try {
    await navigation.getByRole('button', { name: 'Chat', exact: true }).click();
    await started;
    await expect(page).toHaveURL(/\/chat$/);
    await expect(draft).toHaveValue('Keep this unfinished search');
    await expect(page.getByRole('status', { name: 'Loading view' })).toBeVisible();
    await navigation.getByRole('button', { name: 'Overview', exact: true }).click();
    await expect(page.getByRole('heading', { name: 'Overview', exact: true })).toBeVisible();
  } finally { release(); }
  // Leaving while loading must not start Chat reads.
  // Reopening uses the same request; later visits use the cached component synchronously.
  expect(chatReads).toBe(0);
  await navigation.getByRole('button', { name: 'Chat', exact: true }).click();
  await expect(page.getByRole('complementary', { name: 'Chat destinations' })).toBeVisible();
  await navigation.getByRole('button', { name: 'Overview', exact: true }).click();
  await navigation.getByRole('button', { name: 'Chat', exact: true }).click();
  await expect(page.getByRole('complementary', { name: 'Chat destinations' })).toBeVisible();
  expect(chunkRequests).toBe(1);
  await expect(draft).toHaveValue('Keep this unfinished search');
});

test('shows offline states and recovers history after daemon startup returns', async ({ page }) => {
  await page.clock.install();
  let unavailable = true;
  await page.route('**/api/**', (route) => unavailable && new URL(route.request().url()).pathname !== '/api/auth/session'
    ? route.abort('failed') : route.continue());
  await page.goto('/downloads');

  const daemonStatus = page.getByLabel('Connection status').locator('strong');
  const offline = page.locator('.resource-state-notice.offline.blocking');
  await expect(daemonStatus).toHaveText('Daemon disconnected');
  await expect(offline).toContainText('Daemon unavailable');
  await expect(offline).toContainText('Downloads can’t be loaded while the daemon is offline.');
  await expect(offline.getByRole('button', { name: 'Retry' })).toHaveCount(0);
  await expect(page.getByText('No downloads', { exact: true })).toHaveCount(0);

  await page.getByRole('button', { name: 'Searches', exact: true }).click();
  await expect(offline).toContainText('This can’t be loaded while the daemon is offline.');
  await expect(page.getByText('No searches yet', { exact: true })).toHaveCount(0);

  await page.getByRole('button', { name: 'Uploads', exact: true }).click();
  await expect(offline).toContainText('Uploads can’t be loaded while the daemon is offline.');
  unavailable = false;
  await page.clock.fastForward(2_000);

  await expect(daemonStatus).toContainText('Logged in', { timeout: 20_000 });
  await expect(offline).toHaveCount(0);
  await expect(page.getByText('No uploads', { exact: true })).toBeVisible();
});

test('reloads an open Jobs page when the daemon first becomes reachable', async ({ page }) => {
  await page.clock.install();
  let unavailable = true;
  let socket: WebSocketRoute | undefined;
  let outage = false;
  let release!: () => void;
  const restored = new Promise<void>(resolve => { release = resolve; });
  let historyReads = 0;
  let observations = 0;
  page.on('websocket', socket => socket.on('framesent', ({ payload }) => {
    for (const frame of payload.toString().split('\u001e').filter(Boolean)) {
      if (JSON.parse(frame).target === 'ObserveJobList') observations++;
    }
  }));
  page.on('request', request => {
    if (request.method() === 'GET' && new URL(request.url()).pathname === '/api/jobs') historyReads++;
  });
  await page.route('**/api/**', (route) => unavailable && new URL(route.request().url()).pathname !== '/api/auth/session'
    ? route.abort('failed') : route.continue());
  await page.route('**/api/events/negotiate?**', async route => {
    if (outage) await restored;
    await route.fallback();
  });
  await page.routeWebSocket('**/api/events?**', route => {
    if (outage) void route.close({ code: 1012, reason: 'E2E connection unavailable' });
    else { socket = route; route.connectToServer(); }
  });
  await page.goto('/jobs');
  const offline = page.locator('.resource-state-notice.offline.blocking');
  await expect(offline).toContainText('Daemon unavailable');
  unavailable = false;
  await page.clock.fastForward(2_000);

  await expect(page.getByLabel('Connection status').locator('strong'))
    .toContainText('Logged in', { timeout: 20_000 });
  await expect(offline).toHaveCount(0);
  await expect(page.getByText('No searches yet', { exact: true })).toBeVisible();
  historyReads = 0;
  observations = 0;
  try {
    outage = true;
    await socket!.close({ code: 1012, reason: 'E2E reconnect history check' });
    await expect(page.getByLabel('Connection status').locator('strong')).toHaveText('Daemon reconnecting');
    await expect(page.getByRole('status', { name: 'Loading jobs', exact: true })).toBeVisible();
    await expect(page.getByRole('alert')).toHaveCount(0);
    outage = false;
    release();
    await expect(page.getByLabel('Connection status').locator('strong')).toContainText('Logged in');
    await expect(page.getByText('No searches yet', { exact: true })).toBeVisible();
    expect(historyReads).toBe(0);
    expect(observations).toBe(1);
  } finally { outage = false; release(); }
});

test('opens a search deep link once an unreachable daemon returns', async ({ page, daemon }) => {
  await daemon.command('directory-selection-search');
  await page.goto('/jobs');
  await chooseSearchMode(page, 'File Search');
  await page.locator('#global-search-simple').fill('Fixture');
  await page.locator('#global-search-simple').press('Enter');
  await expect(page.locator('.folder-item-card')).toHaveCount(1);
  await expect(page).toHaveURL(/\/jobs\/[^/]+\?results=generic$/);

  await page.clock.install();
  let unavailable = true;
  await page.route('**/api/**', (route) => unavailable && new URL(route.request().url()).pathname !== '/api/auth/session'
    ? route.abort('failed') : route.continue());
  await page.reload();
  await expect(page.getByLabel('Connection status').locator('strong')).toHaveText('Daemon disconnected');
  await expect(page.getByRole('status', { name: 'Opening job', exact: true })).toBeVisible();
  await expect(page.getByRole('alert')).toHaveCount(0);
  await expect(page.locator('.search-results-empty')).toHaveCount(0);
  unavailable = false;
  await page.clock.fastForward(2_000);

  await expect(page.getByLabel('Connection status').locator('strong'))
    .toContainText('Logged in', { timeout: 20_000 });
  await expect(page.locator('.folder-item-card')).toHaveCount(1);
  await expect(page).toHaveURL(/\?results=generic$/);

  // A deep link may show the same search in another family's mode.
  await page.goto(page.url().replace('results=generic', 'results=album'));
  await expect(page.getByText('Album Search', { exact: true })).toBeVisible();
  await expect(page).toHaveURL(/\?results=album$/);

  // One that cannot be opened says so at its own address, where it can be tried again.
  await page.goto('/jobs');
  const views = '**/api/jobs/*/search-views';
  await page.route(views, route => route.fulfill({ status: 500, body: '{}' }));
  await page.locator('.search-history-open').click();
  await expect(page.getByTestId('job-unavailable')).toBeVisible();
  await expect(page).toHaveURL(/\/jobs\/[^/?]+$/);
  await page.unroute(views);
  await page.getByTestId('job-unavailable').getByRole('button').first().click();
  await expect(page.locator('.search-results-heading')).toBeVisible();
  await page.goBack();
  await expect(page).toHaveURL(/\/jobs$/);
});

test('recovers an open Chat list and disables sending during a fresh offline start', async ({ page }) => {
  const seeded = await page.request.post('/api/chat/private-messages', {
    data: { username: 'Offline Chat Peer', text: 'Retained hello', messageId: crypto.randomUUID() },
  });
  expect(seeded.ok()).toBeTruthy();
  await page.clock.install();
  let unavailable = true;
  await page.route('**/api/**', (route) => unavailable && new URL(route.request().url()).pathname !== '/api/auth/session'
    ? route.abort('failed') : route.continue());
  // A browser can remember that the page's code failed to load, so it must not be asked for yet.
  await page.route(/\/assets\/ChatPage-[^/]+\.js$/, route => unavailable ? route.abort('failed') : route.continue());
  await page.goto('/chat');
  await expect(page.getByLabel('Connection status').locator('strong')).toHaveText('Daemon disconnected');
  await expect(page.getByRole('status', { name: 'Loading view', exact: true })).toBeVisible();
  await expect(page.getByRole('alert')).toHaveCount(0);
  await expect(page.getByRole('textbox', { name: 'Message', exact: true })).toHaveCount(0);
  unavailable = false;
  await page.clock.fastForward(2_000);

  await expect(page.getByLabel('Connection status').locator('strong'))
    .toContainText('Logged in', { timeout: 20_000 });
  await expect(page.locator('.chat-messages')).toContainText('Retained hello');
  await expect(page.getByRole('textbox', { name: 'Message', exact: true })).toBeEnabled();
});
