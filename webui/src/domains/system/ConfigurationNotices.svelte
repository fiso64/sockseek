<script lang="ts">
  import { onDestroy } from 'svelte';
  import type { Schema } from '../../api/types';
  import Notice from '../../components/Notice.svelte';
  import RestartDialog from './RestartDialog.svelte';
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
  const setup = $derived(setupStep(daemon));

  onDestroy(() => { daemonRestart.error = null; });

  // Only a restart that would interrupt something asks first.
  function requestRestart(): void {
    daemonRestart.error = null;
    if (workActive) confirming = true;
    else void restartDaemon();
  }
</script>

{#if daemonRestart.error && !confirming && setup === null}<Notice variant="unavailable" ondismiss={() => daemonRestart.error = null}>{daemonRestart.error}</Notice>{/if}
{#if configuration?.reloadFailed}
  <Notice variant="unavailable">
    <span>{#if configuration.error}{configuration.errorLine ? `Line ${configuration.errorLine}: ` : ''}{configuration.error}{' '}{/if}{configuration.watching
      ? 'Configuration could not be reloaded. Check the daemon log and configuration file.'
      : 'Configuration watching stopped. Check the daemon log and restart to resume automatic reloading.'}</span>
  </Notice>
{/if}
<!-- Before the first login, the notice above every page asks for the account, then the restart. -->
{#if configuration?.restartRequired && setup === null}
  <Notice variant={daemonRestart.active ? 'loading' : 'degraded'}>
    <span class="notice-action"><span>{daemonRestart.active ? 'Restarting Sockseek…' : 'Some changes take effect after the daemon restarts.'}</span>
      {#if configuration.canRestart}<button class="button" id="restart-daemon" type="button" disabled={daemonRestart.active} onclick={requestRestart}>Restart now</button>{/if}</span>
  </Notice>
{/if}
{#if confirming}
  <RestartDialog title="Restart the daemon" interrupts onaccepted={() => confirming = false} onclose={() => confirming = false} />
{/if}
