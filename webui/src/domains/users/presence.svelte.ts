import type { DaemonLiveClient, LiveConnectionStatus } from '../../api/live';
import type { Schema } from '../../api/types';

/** A view owns its stream; Svelte cleanup releases it on navigation or disconnect. */
export function userPresence(username: () => string | null, client: () => DaemonLiveClient,
  connection: () => LiveConnectionStatus) {
  let state = $state<Schema<'UserPresenceState'>>('Checking');
  $effect(() => {
    const peer = username();
    const live = client();
    const status = connection();
    const connected = status === 'connected';
    // Initial connection setup is pending, not a lost connection.
    state = connected || status === 'connecting' ? 'Checking' : 'Disconnected';
    if (!peer || !connected) return;
    let disposed = false;
    const unavailable = () => { if (!disposed) state = 'Unavailable'; };
    let release: (() => void) | undefined;
    try {
      release = live.observeUserPresence(peer, update => {
        if (!disposed) state = update.state;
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
