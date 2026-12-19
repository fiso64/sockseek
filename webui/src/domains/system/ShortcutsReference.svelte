<script lang="ts">
  import { shortcutGroups, shortcuts } from '../../lib/shortcuts';
  import { desktop } from '../desktop/shell.svelte';
</script>

{#each shortcutGroups.filter(group => !group.desktop || desktop) as group (group.title)}
  <section class="panel dim shortcuts-group" aria-label={group.title}>
    <h2>{group.title}</h2>
    <dl>
      {#each group.ids as id (id)}
        {@const shortcut = shortcuts[id]}
        <div data-shortcut={id}>
          <dt>{#each shortcut.keys as key, index (key)}{#if index}<span class="shortcut-or">or</span>{/if}<kbd>{key}</kbd>{/each}</dt>
          <dd>{shortcut.description}</dd>
        </div>
      {/each}
    </dl>
  </section>
{/each}

<style>
  section { border-radius: var(--radius-lg); padding: 4px 16px 8px; }
  h2 { margin: 12px 0 8px; font-size: var(--font-base); font-weight: 600; }
  dl { margin: 0; }
  dl > div { display: grid; grid-template-columns: 200px minmax(0, 1fr); gap: 4px 24px; align-items: baseline;
    padding: 10px 0; border-top: 1px solid var(--border); font-size: var(--font-md); }
  dt { display: flex; flex-wrap: wrap; align-items: center; gap: 4px 6px; }
  dd { margin: 0; color: var(--muted); line-height: 1.5; }
  kbd { padding: 1px 6px; border: 1px solid var(--border-strong); border-radius: var(--radius-sm); background: var(--surface-subtle);
    color: var(--text); font: inherit; font-size: var(--font-sm); font-weight: 600; white-space: nowrap; }
  .shortcut-or { color: var(--faint); font-size: var(--font-sm); }
  @media (max-width: 640px) {
    dl > div { grid-template-columns: minmax(0, 1fr); }
  }
</style>
