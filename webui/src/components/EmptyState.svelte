<script lang="ts">
  import type { Snippet } from 'svelte';

  // Detail with a link in it comes as children.
  let { title, detail, class: layout = 'page-empty-state', children }: {
    title: string;
    detail?: string;
    class?: string;
    children?: Snippet;
  } = $props();
</script>

<div class={['empty-state', layout]} role="status">
  <strong>{title}</strong>{#if detail}<small>{detail}</small>{:else if children}<small>{@render children()}</small>{/if}
</div>
