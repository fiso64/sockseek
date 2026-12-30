<script lang="ts">
  import type { SearchConfigFieldDefinition, SearchConfigTab } from '../domains/search/config-schema';
  import IntegerInput from './IntegerInput.svelte';
  import Icon from './Icon.svelte';

  interface Props {
    min: number | null;
    max: number | null;
    /** The setting as one field, and its two ends. */
    whole: SearchConfigFieldDefinition;
    ends: readonly [SearchConfigFieldDefinition, SearchConfigFieldDefinition];
    tab: SearchConfigTab;
    unit?: string;
    /** What counts while neither end is set. */
    unset?: number | null;
  }

  /** A minimum and maximum. One field sets both until it is split; ends that differ always show split,
   *  and stay so once edited, though they may be equal while typing. */
  let { min = $bindable(), max = $bindable(), whole, ends, tab, unit, unset }: Props = $props();

  const id = $props.id();
  let split = $state(false);
  let label = $derived(whole[tab]!.label);
  const placeholder = (otherwise: string) => !min && !max && unset != null ? String(unset) : otherwise;
  function setBoth(value: number | null): void {
    min = value;
    max = value;
  }
  function merge(): void {
    split = false;
    setBoth(min ?? max);
  }
</script>

{#snippet mode(action: 'split' | 'merge', title: string, onclick: () => void)}
  <button type="button" class="button quiet icon-button small range-mode" data-action={`${action}-range`} aria-label={title} {title} {onclick}><Icon name={`search-${action}`} /></button>
{/snippet}

{#if split || min !== max}
  <div class="search-config-field" role="group" aria-label={label} onfocusin={() => (split = true)}>
    <span>{label}{#if unit}<small>, {unit}</small>{/if}</span>
    <div class="field-group range-field">
      <div data-config-field={ends[0].id}><IntegerInput bind:value={min} aria-label={ends[0][tab]!.label} placeholder={placeholder('Min')} /></div>
      <div data-config-field={ends[1].id}><IntegerInput bind:value={max} aria-label={ends[1][tab]!.label} placeholder={placeholder('Max')} /></div>
      {@render mode('merge', `Use one ${label.toLowerCase()}`, merge)}
    </div>
  </div>
{:else}
  <div class="search-config-field" data-config-field={whole.id}>
    <label for={id}>{label}{#if unit}<small>, {unit}</small>{/if}</label>
    <div class="field-group range-field">
      <div><IntegerInput {id} placeholder={placeholder('Any')} bind:value={() => min, setBoth} /></div>
      {@render mode('split', `Set min and max ${label.toLowerCase()}`, () => (split = true))}
    </div>
  </div>
{/if}
