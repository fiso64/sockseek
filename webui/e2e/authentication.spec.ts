import { test, expect } from './fixtures';
import type { WebSocketRoute } from '@playwright/test';

test.use({ authenticated: false });

test('signs in, manages a CLI key in Settings, and revokes the browser session on logout', async ({ page, daemon }) => {
  const applicationChunk = /\/assets\/App-[^/]+\.js$/;
  let applicationRequests = 0;
  let documentRequests = 0;
  page.on('request', request => {
    if (applicationChunk.test(request.url())) applicationRequests++;
    if (request.isNavigationRequest()) documentRequests++;
  });
  await page.route('**/api/auth/session', route => route.abort('failed'));
  await page.goto('/');
  await expect(page.getByRole('button', { name: 'Retry connection' })).toBeVisible();
  await expect(page.getByRole('navigation')).toHaveCount(0);
  await page.unroute('**/api/auth/session');
  await page.getByRole('button', { name: 'Retry connection' }).click();
  await expect(page.getByRole('form', { name: 'Log in to Sockseek' })).toBeVisible();
  // Installing the app fetches its manifest and icons without the session cookie.
  for (const path of ['/manifest.webmanifest', '/icon-192.png']) {
    const response = await page.request.get(path);
    expect(response.status(), path).toBe(200);
  }
  const manifest = await (await page.request.get('/manifest.webmanifest')).json() as { icons: { src: string }[] };
  for (const icon of manifest.icons) expect((await page.request.get(`/${icon.src}`)).status(), icon.src).toBe(200);
  await page.getByLabel('Username').fill('admin');
  await page.getByLabel('Password').fill('wrong');
  await page.getByRole('button', { name: 'Log in', exact: true }).click();
  await expect(page.getByRole('alert')).toBeVisible();
  expect(applicationRequests).toBe(0);
  // Keep the chunk missing for both module preload and import requests; Chromium
  // can fetch it again after a failed preload. Restore it only before reload.
  await page.route(applicationChunk, route => route.fulfill({ status: 404, body: '' }));
  await page.getByLabel('Password').fill('test-only-password');
  await page.getByRole('button', { name: 'Log in', exact: true }).click();
  // A missing chunk must leave the authenticated session intact. Reloading is
  // explicit because doing so automatically could discard unsaved work.
  await expect(page.getByRole('alert').getByRole('button', { name: 'Reload page' })).toBeVisible();
  await expect(page.getByRole('form', { name: 'Log in to Sockseek' })).toHaveCount(0);
  expect(documentRequests).toBe(1);
  await page.unroute(applicationChunk);
  await page.getByRole('button', { name: 'Reload page' }).click();
  await page.getByRole('navigation', { name: 'Secondary navigation' }).getByRole('button', { name: 'Settings' }).click();
  await page.locator('[data-category="api-keys"]').click();
  await page.getByRole('button', { name: 'Create API key', exact: true }).click();
  const dialog = page.getByRole('dialog');
  await dialog.getByLabel('Name').fill('Laptop CLI');
  await expect(dialog.getByRole('button', { name: 'Create key', exact: true })).toBeDisabled();
  await dialog.getByTestId('api-key-scope-full').click();
  await dialog.getByRole('button', { name: 'Create key', exact: true }).click();
  const secret = await dialog.getByLabel('API key', { exact: true }).inputValue();
  expect(secret).toMatch(/^ssk_[A-Za-z0-9_-]{22}\.[A-Za-z0-9_-]{43}$/);
  const remote = await page.request.get(`${daemon.url}/api/server/info`, { headers: { 'X-API-Key': secret } });
  expect(remote.status()).toBe(200);
  // A daemon reached over plain HTTP has no async clipboard. Copying must still
  // work from inside the dialog, where the rest of the page is inert.
  await page.evaluate(() => Object.defineProperty(navigator, 'clipboard', { value: undefined, configurable: true }));
  await dialog.getByRole('button', { name: 'Copy key', exact: true }).click();
  await expect(dialog.getByRole('status')).toHaveText('Copied');
  const pasteTarget = await dialog.evaluateHandle(element => {
    const input = document.createElement('input');
    element.append(input);
    input.focus();
    return input;
  });
  await page.keyboard.press('ControlOrMeta+V');
  expect(await pasteTarget.evaluate(input => { const value = input.value; input.remove(); return value; })).toBe(secret);
  await page.keyboard.press('Escape');
  await expect(dialog).toHaveCount(0);
  await page.getByRole('button', { name: 'Revoke Laptop CLI' }).click();
  await dialog.getByRole('button', { name: 'Revoke key' }).click();
  await expect(dialog).toHaveCount(0);
  expect((await page.request.get(`${daemon.url}/api/server/info`, { headers: { 'X-API-Key': secret } })).status()).toBe(401);
  await page.getByRole('button', { name: 'Create API key', exact: true }).click();
  await dialog.getByLabel('Name').fill('Script');
  await dialog.getByTestId('api-key-scope-downloads').click();
  await expect(dialog.getByTestId('api-key-scope-manual')).toBeChecked();
  await dialog.getByRole('button', { name: 'Create key', exact: true }).click();
  const limited = { 'X-API-Key': await dialog.getByLabel('API key', { exact: true }).inputValue() };
  expect((await page.request.get(`${daemon.url}/api/server/info`, { headers: limited })).status()).toBe(200);
  expect((await page.request.get(`${daemon.url}/api/jobs`, { headers: limited })).status()).toBe(200);
  expect((await page.request.get(`${daemon.url}/api/settings`, { headers: limited })).status()).toBe(403);
  await page.keyboard.press('Escape');
  await page.reload();
  await expect(page).toHaveURL(/\/settings\/api-keys$/);
  await page.goto('/system');
  await page.getByRole('button', { name: 'Sign out' }).click();
  await expect(page.getByRole('form', { name: 'Log in to Sockseek' })).toBeVisible();
  expect((await page.request.get(`${daemon.url}/api/server/info`)).status()).toBe(401);
});

test.describe('authenticated startup', () => {
  test.use({ authenticated: true });

  test('asks for a login when the daemon comes back from a restart without the session', async ({ page }) => {
    let socket: WebSocketRoute | undefined;
    await page.routeWebSocket('**/api/events?**', route => { socket = route; route.connectToServer(); });
    await page.goto('/system');
    await expect(page.getByLabel('Connection status')).toContainText('Logged in');
    // The first check still finds the daemon down.
    let checks = 0;
    await page.route('**/api/auth/session', route => ++checks === 1 ? route.abort('failed') : route.fulfill({ json: {
      authenticationEnabled: true, authenticated: false, username: null, expiresAtUtc: null, antiforgeryToken: 'token',
    } }));
    await page.route('**/api/events/negotiate?**', route => route.fulfill({ status: 401, body: '' }));
    await socket!.close({ code: 1012, reason: 'E2E restart' });
    await expect(page.getByRole('form', { name: 'Log in to Sockseek' })).toBeVisible();
  });

  test('keeps login hidden throughout a delayed session check on reload', async ({ page }) => {
    await page.goto('/system');
    await expect(page.getByRole('heading', { name: 'System', exact: true })).toBeVisible();
    await page.addInitScript(() => {
      const state = { loginFlashed: false };
      Object.assign(window, { authViewCheck: state });
      new MutationObserver(() => {
        if (document.querySelector('.login-screen')) state.loginFlashed = true;
      }).observe(document, { childList: true, subtree: true });
    });
    let release!: () => void;
    let requested!: () => void;
    const held = new Promise<void>(resolve => { release = resolve; });
    const started = new Promise<void>(resolve => { requested = resolve; });
    await page.route('**/api/auth/session', async route => {
      requested();
      await held;
      await route.continue();
    });
    try {
      await page.reload();
      await started;
      await expect(page.getByRole('status', { name: 'Checking session' })).toBeVisible();
      await expect(page.getByRole('form', { name: 'Log in to Sockseek' })).toHaveCount(0);
      await expect(page.getByRole('navigation')).toHaveCount(0);
    } finally { release(); }
    await expect(page.getByRole('heading', { name: 'System', exact: true })).toBeVisible();
    expect(await page.evaluate(() => (window as unknown as { authViewCheck: { loginFlashed: boolean } }).authViewCheck.loginFlashed)).toBe(false);
    await expect(page).toHaveURL(/\/system$/);
  });
});
