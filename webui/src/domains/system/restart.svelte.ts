// A restart of the daemon, asked for from whichever notice offers it. It lasts until the
// daemon has gone and is back, which the live connection shows: accepting the request
// is only its beginning.
import { DaemonHttpClient } from '../../api/http';

export const daemonRestart = $state({ active: false });
let wentAway = false;

/** Rejects when the daemon refuses the restart. */
export async function restartDaemon(): Promise<void> {
  daemonRestart.active = true;
  wentAway = false;
  try { await new DaemonHttpClient().post('/server/restart'); }
  catch (cause) {
    daemonRestart.active = false;
    throw cause;
  }
}

/** Told whether the live connection is up, as that changes. */
export function followRestart(connected: boolean): void {
  if (!daemonRestart.active) return;
  if (!connected) wentAway = true;
  else if (wentAway) daemonRestart.active = false;
}
