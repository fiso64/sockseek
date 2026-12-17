<script lang="ts">
  import Icon from './Icon.svelte';
  import type { Snippet } from 'svelte';
  interface Props { value: string; id?: string; placeholder?: string; ariaLabel?: string; clearLabel?: string; children?: Snippet; onkeydown?: (event: KeyboardEvent) => void; }
  let { value = $bindable(), id, placeholder = 'Filter…', ariaLabel = 'Filter items', clearLabel = 'Clear filter', children, onkeydown }: Props = $props();
  let input = $state<HTMLInputElement>();
  export function focus(): void { input?.focus(); }
</script>

<div class="result-filter-control field-group">
  <input bind:this={input} {id} bind:value {placeholder} aria-label={ariaLabel} autocomplete="off" spellcheck="false" {onkeydown} />
  {#if value}
    <button type="button" class="result-filter-clear" aria-label={clearLabel} onclick={() => { value = ''; input?.focus(); }}><Icon name="x" /></button>
  {/if}
  {@render children?.()}
</div>
