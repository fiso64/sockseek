<script lang="ts">
  import Icon from './Icon.svelte';
  import type { Snippet } from 'svelte';
  interface Props { value: string; placeholder?: string; ariaLabel?: string; children?: Snippet; }
  let { value = $bindable(), placeholder = 'Filter…', ariaLabel = 'Filter items', children }: Props = $props();
  let input = $state<HTMLInputElement>();
</script>

<div class="result-filter-control field-group">
  <input bind:this={input} bind:value {placeholder} aria-label={ariaLabel} />
  {#if value}
    <button type="button" class="result-filter-clear" aria-label="Clear filter" onclick={() => { value = ''; input?.focus(); }}><Icon name="x" /></button>
  {/if}
  {@render children?.()}
</div>
