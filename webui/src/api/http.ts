import { appPath } from '../app/paths';
import type { ApiErrorDto } from './types';
import { browserSession } from './session.svelte';

export class DaemonApiError extends Error {
  constructor(
    message: string,
    readonly status: number,
    readonly code: string | null = null,
  ) {
    super(message);
    this.name = 'DaemonApiError';
  }
}

/** Nothing came from the daemon itself: the connection failed, or a proxy answered in its place. */
function unreachable(cause: unknown): boolean {
  return cause instanceof TypeError
    || cause instanceof DaemonApiError && cause.code === null && [502, 503, 504].includes(cause.status);
}

function isJson(response: Response): boolean {
  return response.headers.get('content-type')?.toLowerCase().includes('json') ?? false;
}

export function queryString(values: Record<string, string | number | boolean | null | undefined>): string {
  const query = new URLSearchParams();
  for (const [name, value] of Object.entries(values)) {
    if (value !== null && value !== undefined) query.set(name, String(value));
  }
  const serialized = query.toString();
  return serialized ? `?${serialized}` : '';
}

export class DaemonHttpClient {
  private readonly basePath = appPath('/api');

  /** `waits`: a read keeps trying while the daemon cannot be reached. Anything else fails at once. */
  constructor(private readonly waits = false) {}

  async get<T>(path: string, signal?: AbortSignal): Promise<T> {
    for (let delay = 500; ; delay = Math.min(delay * 2, 4_000)) {
      try { return await this.request<T>(path, { method: 'GET', signal }); }
      catch (cause) { if (!this.waits || !unreachable(cause)) throw cause; }
      await new Promise(resolve => setTimeout(resolve, delay));
    }
  }

  post<T>(path: string, body?: unknown, signal?: AbortSignal): Promise<T> {
    return this.request<T>(path, {
      method: 'POST',
      body: body === undefined ? undefined : JSON.stringify(body),
      headers: body === undefined ? undefined : { 'content-type': 'application/json' },
      signal,
    });
  }

  put<T>(path: string, body: unknown, signal?: AbortSignal): Promise<T> {
    return this.request<T>(path, {
      method: 'PUT',
      body: JSON.stringify(body),
      headers: { 'content-type': 'application/json' },
      signal,
    });
  }

  patch<T>(path: string, body: unknown, signal?: AbortSignal): Promise<T> {
    return this.request<T>(path, {
      method: 'PATCH',
      body: JSON.stringify(body),
      headers: { 'content-type': 'application/json' },
      signal,
    });
  }

  postBlob<T>(path: string, body: Blob, signal?: AbortSignal): Promise<T> {
    return this.request<T>(path, {
      method: 'POST',
      body,
      headers: { 'content-type': 'application/octet-stream' },
      signal,
    });
  }

  delete<T>(path: string, signal?: AbortSignal): Promise<T> {
    return this.request<T>(path, { method: 'DELETE', signal });
  }

  private async request<T>(path: string, init: RequestInit): Promise<T> {
    const response = await this.send(path, init);
    return this.read<T>(response);
  }

  private async send(path: string, init: RequestInit): Promise<Response> {
    const sessionSignal = browserSession.requests.signal;
    const response = await fetch(`${this.basePath}${path}`, {
      ...init, credentials: 'same-origin',
      headers: browserSession.headers(init.headers, init.method),
      signal: init.signal ? AbortSignal.any([init.signal, sessionSignal]) : sessionSignal,
    });
    if (response.status === 401 && !sessionSignal.aborted && browserSession.data?.authenticated) browserSession.invalidate();
    if (!response.ok) {
      let error: Partial<ApiErrorDto> | null = null;
      if (isJson(response)) {
        try {
          error = await response.json() as Partial<ApiErrorDto>;
        } catch {
          // A malformed error response is still reported with HTTP context.
        }
      }
      throw new DaemonApiError(
        error?.error || `${response.status} ${response.statusText}`,
        response.status,
        error?.code ?? null,
      );
    }
    return response;
  }

  private async read<T>(response: Response): Promise<T> {
    if (response.status === 204 || response.headers.get('content-length') === '0') {
      return undefined as T;
    }
    if (!isJson(response)) {
      throw new DaemonApiError('The daemon returned a non-JSON response.', response.status);
    }
    return await response.json() as T;
  }
}

/** The client of every view. A restart, or a device waking before its network, only delays what a view loads. */
export const daemonHttp = new DaemonHttpClient(true);
