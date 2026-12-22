// What the user can ask of the daemon both on the System page and from the app menu.
import { DaemonHttpClient } from '../../api/http';
import type { LiveConnectionStatus } from '../../api/live';
import type { Schema } from '../../api/types';
import { setupStep } from './setup';

type Daemon = Schema<'DaemonStateDto'> | null | undefined;

/** The share scan last asked for in this browser. The System page reports its outcome, or why it could not start. */
export const shareScan = $state<{ pending: boolean; requestedId: string | null; error: string | null }>({ pending: false, requestedId: null, error: null });

export function scanningShares(daemon: Daemon): boolean {
  return shareScan.pending || Boolean(daemon?.sharing?.activeScan);
}

export function canRescanShares(daemon: Daemon, liveStatus: LiveConnectionStatus): boolean {
  return liveStatus === 'connected' && Boolean(daemon?.sharing) && daemon?.sharing?.state !== 'Disabled' && !scanningShares(daemon);
}

/** Rejects when the daemon refuses the scan. */
export async function rescanShares(): Promise<void> {
  shareScan.pending = true;
  shareScan.requestedId = null;
  shareScan.error = null;
  try {
    const started = await new DaemonHttpClient().post<Schema<'StartShareScanResponseDto'>>('/sharing/scans');
    shareScan.requestedId = started.scan.scanId;
  } finally { shareScan.pending = false; }
}

/** How the daemon's Soulseek session can be changed now, if at all. */
export function soulseekSessionAction(daemon: Daemon, liveStatus: LiveConnectionStatus): 'login' | 'logout' | null {
  const client = daemon?.soulseekClient;
  if (liveStatus !== 'connected' || !client || client.loginFailed || setupStep(daemon) !== null) return null;
  return client.loggedOut ? 'login' : 'logout';
}

/** Rejects when the daemon refuses the change. */
export async function changeSoulseekSession(action: 'login' | 'logout'): Promise<void> {
  await new DaemonHttpClient().post(`/soulseek/${action}`);
}
