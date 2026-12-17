<script lang="ts">
  import type { Snippet } from 'svelte';
  import PageTabs from '../../components/PageTabs.svelte';
  import { searchesViews, type SearchesView } from '../../app/navigation';

  let { id, view, onsearchesview, class: className = '', summary, children }: {
    id: string;
    view: SearchesView;
    onsearchesview: (view: SearchesView) => void;
    class?: string;
    summary?: Snippet;
    children?: Snippet;
  } = $props();
</script>

<header class={['page-heading jobs-list-heading', className]}>
  <div class="page-heading-title">
    <h1>Searches</h1>
    <!-- Phones have no Wishlists tab; this switch is how they get there. -->
    <div class="page-heading-tabs searches-view-tabs">
      <PageTabs variant="segmented" {id} label="Searches" value={view} onchange={onsearchesview} items={searchesViews} />
    </div>
    {@render summary?.()}
  </div>
  {@render children?.()}
</header>
