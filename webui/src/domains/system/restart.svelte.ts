// A restart of the daemon, asked for from whichever notice offers it. It lasts until the
// daemon has gone and is back, which the live connection shows: accepting the request
// is only its beginning.
import { daemonHttp } from '../../api/http';

export const daemonRestart = $state<{ active: boolean; error: string | null }>({ active: false, error: null });
let wentAway = false;

/** Leaves an error when the daemon refuses the restart. */
export async function restartDaemon(): Promise<void> {
  daemonRestart.active = true;
  daemonRestart.error = null;
  wentAway = false;
  try { await daemonHttp.post('/server/restart'); }
  catch (cause) {
    daemonRestart.active = false;
    daemonRestart.error = cause instanceof Error ? cause.message : 'Request failed.';
  }
}

/** Told whether the live connection is up, as that changes. */
export function followRestart(connected: boolean): void {
  if (!daemonRestart.active) return;
  if (!connected) wentAway = true;
  else if (wentAway) daemonRestart.active = false;
}
