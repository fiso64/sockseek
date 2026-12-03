import type { DaemonLiveClient, LiveConnectionStatus } from '../../api/live';
import type { Schema } from '../../api/types';
import { untrack } from 'svelte';

type PresenceState = Schema<'UserPresenceState'>;
const settled: ReadonlySet<PresenceState> = new Set(['Online', 'Away', 'Offline']);
// The last status seen per peer: a view opening again shows it while the server
// confirms, instead of flashing "Checking" on every visit.
const lastKnown = new Map<string, PresenceState>();

/** A view owns its stream; Svelte cleanup releases it on navigation or disconnect. */
export function userPresence(username: () => string | null, client: () => DaemonLiveClient,
  connection: () => LiveConnectionStatus) {
  // Set before the first render, not only once the effect runs.
  let state = $state<PresenceState>(untrack(() => { const peer = username(); return (peer && lastKnown.get(peer)) || 'Checking'; }));
  $effect(() => {
    const peer = username();
    const live = client();
    const status = connection();
    const connected = status === 'connected';
    // Initial connection setup is pending, not a lost connection.
    state = !(connected || status === 'connecting') ? 'Disconnected'
      : (peer && lastKnown.get(peer)) || 'Checking';
    if (!peer || !connected) return;
    let disposed = false;
    const unavailable = () => { if (!disposed) state = 'Unavailable'; };
    let release: (() => void) | undefined;
    try {
      release = live.observeUserPresence(peer, update => {
        if (disposed) return;
        // A new observation starts as Checking; the remembered status stands until it settles.
        if (update.state === 'Checking' && lastKnown.has(peer)) return;
        state = update.state;
        if (settled.has(update.state)) lastKnown.set(peer, update.state);
        else lastKnown.delete(peer);
      }, unavailable);
    } catch { unavailable(); }
    return () => { disposed = true; release?.(); };
  });
  return {
    get state() { return state; },
    get label() {
      switch (state) {
        case 'Online': return 'Online';
        case 'Away': return 'Away';
        case 'Offline': return 'Offline';
        case 'Checking': return 'Checking status…';
        case 'Disconnected': return 'Disconnected';
        default: return 'Status unavailable';
      }
    },
  };
}
