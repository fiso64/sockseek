<script lang="ts">
  import { menuLines, type MenuEntries } from '../lib/menu.svelte';
  import MenuItems from './MenuItems.svelte';
  import Submenu from './Submenu.svelte';

  /** The lines of a menu given as data. `close` runs before a line acts. */
  let { entries, close }: { entries: MenuEntries; close: () => void } = $props();
</script>

{#each menuLines(entries) as entry}
  {#if entry === '-'}
    <div class="menu-separator" role="separator"></div>
  {:else if 'items' in entry}
    <Submenu label={entry.label} testId={entry.testId}><MenuItems entries={entry.items} {close} /></Submenu>
  {:else}
    <button type="button" class="menu-item" class:danger={entry.danger} role={entry.checked === undefined ? 'menuitem' : 'menuitemcheckbox'}
      aria-checked={entry.checked} disabled={entry.disabled} data-testid={entry.testId}
      onclick={() => { close(); entry.onselect(); }}><span>{entry.label}</span></button>
  {/if}
{/each}
