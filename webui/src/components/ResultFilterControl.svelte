<script lang="ts">
  import Icon from './Icon.svelte';
  import type { Snippet } from 'svelte';
  interface Props { value: string; id?: string; placeholder?: string; ariaLabel?: string; clearLabel?: string; children?: Snippet; onkeydown?: (event: KeyboardEvent) => void;
    /** Makes the clear button close the control once it is empty. */
    onclose?: () => void; }
  let { value = $bindable(), id, placeholder = 'Filter…', ariaLabel = 'Filter items', clearLabel = 'Clear filter', children, onkeydown, onclose }: Props = $props();
  let input = $state<HTMLInputElement>();
  export function focus(): void { input?.focus(); }
  // Escape leaves the field, unless the page used it, as to close suggestions.
  function keydown(event: KeyboardEvent): void {
    onkeydown?.(event);
    if (event.key === 'Escape' && !event.defaultPrevented && !event.isComposing) input?.blur();
  }
</script>

<div class="result-filter-control field-group">
  <input bind:this={input} {id} data-filter-shortcut bind:value {placeholder} aria-label={ariaLabel} autocomplete="off" spellcheck="false" onkeydown={keydown} />
  {#if value || onclose}
    <button type="button" class="button quiet icon-button small result-filter-clear" aria-label={value ? clearLabel : 'Close filter'} onclick={() => { if (value) { value = ''; input?.focus(); } else onclose?.(); }}><Icon name="x" /></button>
  {/if}
  {@render children?.()}
</div>
