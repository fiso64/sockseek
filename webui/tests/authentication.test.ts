import { afterEach, expect, it, vi } from 'vitest';
import { browserSession } from '../src/api/session.svelte';
import { DaemonHttpClient, daemonHttp } from '../src/api/http';

afterEach(() => {
  browserSession.invalidate(null);
  browserSession.data = null;
  vi.unstubAllGlobals();
  vi.useRealTimers();
});

const session = () => ({ authenticationEnabled: true, authenticated: true, username: 'admin',
  expiresAtUtc: new Date(Date.now() + 60_000).toISOString(), antiforgeryToken: 'csrf' });
const json = (body: unknown) => new Response(JSON.stringify(body), { headers: { 'Content-Type': 'application/json' } });

it('does not restore a session from a bootstrap response that arrives after logout', async () => {
  let finish!: (response: Response) => void;
  vi.stubGlobal('fetch', vi.fn(() => new Promise<Response>(resolve => { finish = resolve; })));
  const loading = browserSession.refresh();
  browserSession.invalidate(null);
  finish(json(session()));
  await loading;
  expect(browserSession.data?.authenticated).not.toBe(true);
});

it('expires locally, aborts private reads, and ignores an old request after signing in again', async () => {
  vi.useFakeTimers();
  vi.stubGlobal('fetch', vi.fn(async () => json(session())));
  await browserSession.refresh();
  const oldReads = browserSession.requests.signal;
  let finish!: (response: Response) => void;
  vi.stubGlobal('fetch', vi.fn(() => new Promise<Response>(resolve => { finish = resolve; })));
  const request = new DaemonHttpClient().get('/server/info');
  const rejected = expect(request).rejects.toMatchObject({ status: 401 });
  await vi.advanceTimersByTimeAsync(60_000);
  expect(oldReads.aborted).toBe(true);
  expect(browserSession.data?.authenticated).toBe(false);
  vi.stubGlobal('fetch', vi.fn(async () => json(session())));
  await browserSession.refresh();
  finish(new Response(null, { status: 401 }));
  await rejected;
  expect(browserSession.data?.authenticated).toBe(true);
  expect(browserSession.headers(undefined, 'POST').get('X-CSRF-Token')).toBe('csrf');
});

it('waits for an unreachable daemon with reads only, and reports what the daemon itself answers', async () => {
  vi.useFakeTimers();
  const answers: (() => Response)[] = [];
  const fetch = vi.fn(async () => answers.shift()!());
  vi.stubGlobal('fetch', fetch);
  const disconnected = () => { throw new TypeError('Failed to fetch'); };
  const proxyError = () => new Response('Bad gateway', { status: 502 });

  answers.push(disconnected, proxyError, () => json({ value: 1 }));
  const read = daemonHttp.get('/settings');
  await vi.advanceTimersByTimeAsync(1_500);
  expect(await read).toEqual({ value: 1 });

  answers.push(() => new Response(JSON.stringify({ error: 'No session', code: 'unavailable' }),
    { status: 503, headers: { 'Content-Type': 'application/json' } }));
  await expect(daemonHttp.get('/settings')).rejects.toMatchObject({ status: 503, code: 'unavailable' });
  answers.push(disconnected);
  await expect(daemonHttp.post('/jobs')).rejects.toBeInstanceOf(TypeError);
  answers.push(disconnected);
  await expect(new DaemonHttpClient().get('/server/info')).rejects.toBeInstanceOf(TypeError);
  expect(fetch).toHaveBeenCalledTimes(6);
});
