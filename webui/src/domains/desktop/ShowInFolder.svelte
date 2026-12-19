<script lang="ts">
  import Icon from '../../components/Icon.svelte';
  import { desktop, desktopLocal } from './shell.svelte';

  // A button of the desktop app, for a path on this computer: nothing in a browser, or
  // when Sockseek runs elsewhere.
  let { path, class: extraClass = '' }: { path?: string | null; class?: string } = $props();
  let error = $state<string | null>(null);
  const show = () => { error = null; desktop!.showInFolder(path!).catch(cause => { error = cause instanceof Error ? cause.message : String(cause); }); };
</script>

{#if desktop && desktopLocal.yes && path}
  <button type="button" class="button quiet {extraClass}" data-testid="show-in-folder" aria-label="Show in folder"
    title={error ?? 'Show in the file manager'} onclick={show}><Icon name="folder" /><span>Show in folder</span></button>
  {#if error}<span class="show-in-folder-error" role="alert">{error}</span>{/if}
{/if}

<style>
  .show-in-folder-error { color: var(--danger); font-size: var(--font-md); align-self: center; }
</style>
