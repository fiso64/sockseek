<script lang="ts">
  import type { Schema } from '../../api/types';
  import Modal from '../../components/Modal.svelte';
  import Notice from '../../components/Notice.svelte';
  import { daemonRestart, restartDaemon } from './restart.svelte';
  import { setupStep } from './setup';

  // What the System and Settings pages say in place about the configuration; other pages use ConfigurationDialog.
  let { daemon, workActive }: {
    daemon: Schema<'DaemonStateDto'> | null;
    /** Whether searches or transfers are running, which a restart interrupts. */
    workActive: boolean;
  } = $props();
  const configuration = $derived(daemon?.configuration);
  let confirming = $state(false);
  let busy = $state(false);
  let error = $state<string | null>(null);

  async function restart(): Promise<void> {
    busy = true;
    error = null;
    try {
      await restartDaemon();
      confirming = false;
    } catch (cause) { error = cause instanceof Error ? cause.message : 'Request failed.'; }
    finally { busy = false; }
  }
  // Only a restart that would interrupt something asks first.
  function requestRestart(): void {
    error = null;
    if (workActive) confirming = true;
    else void restart();
  }
</script>

{#if error && !confirming}<Notice variant="unavailable" ondismiss={() => error = null}>{error}</Notice>{/if}
{#if configuration?.reloadFailed}
  <Notice variant="unavailable">
    <span>{#if configuration.error}{configuration.errorLine ? `Line ${configuration.errorLine}: ` : ''}{configuration.error}{' '}{/if}{configuration.watching
      ? 'Configuration could not be reloaded. Check the daemon log and configuration file.'
      : 'Configuration watching stopped. Check the daemon log and restart to resume automatic reloading.'}</span>
  </Notice>
{/if}
<!-- Before the first login, the notice above every page asks for the account, then the restart. -->
{#if configuration?.restartRequired && setupStep(daemon) === null}
  <Notice variant={daemonRestart.active ? 'loading' : 'degraded'}>
    <span class="notice-action"><span>{daemonRestart.active ? 'Restarting Sockseek…' : 'Some changes take effect after the daemon restarts.'}</span>
      {#if configuration.canRestart}<button class="button" id="restart-daemon" type="button" disabled={daemonRestart.active} onclick={requestRestart}>Restart now</button>{/if}</span>
  </Notice>
{/if}
{#if confirming}
  <Modal title="Restart the daemon" compact locked={busy} onclose={() => { confirming = false; error = null; }}>
    <div class="restart-confirm">
      <p>Searches and transfers in progress are interrupted and resume or requeue as after any restart. This page reconnects by itself.</p>
      {#if error}<p class="restart-error" role="alert">{error}</p>{/if}
      <button class="button primary" id="restart-daemon-confirm" type="button" disabled={busy} onclick={() => void restart()}>Restart</button>
    </div>
  </Modal>
{/if}

<style>
  .restart-confirm { display: grid; gap: 12px; }
  .restart-confirm p { margin: 0; color: var(--muted); font-size: var(--font-md); line-height: 1.5; }
  .restart-confirm .restart-error { color: var(--danger); }
  .restart-confirm button { justify-self: end; }
</style>
