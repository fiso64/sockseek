import type { Schema } from '../../api/types';

/**
 * What stands between a new installation and Soulseek: its account, then a
 * restart to log in with it. Before the first login nothing can be running,
 * so that restart interrupts nothing and needs no confirmation.
 */
export function setupStep(daemon: Schema<'DaemonStateDto'> | null | undefined): 'account' | 'restart' | null {
  const configuration = daemon?.configuration;
  const needed = configuration?.setupNeeded ?? [];
  if (needed.includes('username') || needed.includes('password')) return 'account';
  // Someone who logged out has been through setup.
  if (configuration?.restartRequired && configuration.canRestart && daemon
    && !daemon.soulseekClient.isReady && !daemon.soulseekClient.loggedOut) return 'restart';
  return null;
}
