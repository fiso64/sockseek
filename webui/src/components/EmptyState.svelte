<script lang="ts">
  import type { AppIconName } from '../app/icons';
  import type { Snippet } from 'svelte';
  import Icon from './Icon.svelte';

  // Detail with a link in it comes as children.
  let { icon, title, detail, class: layout = 'resource-state-notice empty blocking', children }: {
    icon: AppIconName;
    title: string;
    detail?: string;
    class?: string;
    children?: Snippet;
  } = $props();
</script>

<div class={layout} role="status">
  <span class="empty-state-icon" aria-hidden="true"><Icon name={icon} /></span>
  <span class="empty-state-copy"><strong>{title}</strong>{#if detail}<small>{detail}</small>{:else if children}<small>{@render children()}</small>{/if}</span>
</div>

<style>
  .empty-state-icon {
    width: 40px;
    height: 40px;
    display: grid;
    place-items: center;
    justify-self: center;
    border: 1px solid var(--border-strong);
    border-radius: var(--radius-lg);
    background: var(--surface-raised);
    color: var(--accent-text);
    box-shadow: var(--surface-shadow);
    --app-icon-size: 20px;
  }
  .empty-state-copy { display: grid; gap: 4px; }
  strong { color: var(--text); font-size: var(--font-base); font-weight: 600; }
  small { color: var(--muted); font-size: var(--font-md); line-height: 1.5; }
</style>
