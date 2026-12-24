<script lang="ts">
  import type { Snippet } from 'svelte';
  import Modal from '../../components/Modal.svelte';
  import { daemonRestart, restartDaemon } from './restart.svelte';

  let { title, interrupts, offered = true, onaccepted, onclose, children }: {
    title: string;
    /** Whether the restart interrupts searches or transfers. */
    interrupts: boolean;
    /** Off when the dialog can only say why the daemon needs attention. */
    offered?: boolean;
    onaccepted?: () => void;
    onclose: () => void;
    children?: Snippet;
  } = $props();

  async function restart(): Promise<void> {
    await restartDaemon();
    if (!daemonRestart.error) onaccepted?.();
  }
  function close(): void {
    daemonRestart.error = null;
    onclose();
  }
</script>

<Modal {title} compact error={offered ? daemonRestart.error : null} actions={offered ? restartAction : undefined} onclose={close}>
  {@render children?.()}
  {#if offered && interrupts}<p>Searches and transfers in progress are interrupted and resume or requeue as after any restart. This page reconnects by itself.</p>{/if}
</Modal>

{#snippet restartAction()}
  <button class="button primary" id="restart-daemon-confirm" type="button" aria-keyshortcuts="Control+Enter" disabled={daemonRestart.active} onclick={() => void restart()}>{daemonRestart.active ? 'Restarting…' : 'Restart'}</button>
{/snippet}
