<script lang="ts">
  import type { Snippet } from 'svelte';
  import Icon from './Icon.svelte';

  /** The top of every dialog, popover and side panel: its title, its own controls and the cross that closes it. */
  let { title, heading, large = false, closeLabel = 'Close', locked = false, tools, children, onclose, titleElement = $bindable(), closeButton = $bindable() }: {
    title: string;
    /** Shown in place of the title, when it holds more than text. */
    heading?: Snippet;
    /** For a dialog; popovers and side panels keep the small one. */
    large?: boolean;
    closeLabel?: string;
    locked?: boolean;
    /** Controls between the title and the cross, all of the header's size. */
    tools?: Snippet;
    /** A second row, for the panel's tabs or filter. */
    children?: Snippet;
    onclose?: () => void;
    titleElement?: HTMLHeadingElement;
    closeButton?: HTMLButtonElement;
  } = $props();
</script>

<header class="panel-header" class:large>
  <h2 bind:this={titleElement} tabindex="-1">{#if heading}{@render heading()}{:else}{title}{/if}</h2>
  {@render tools?.()}
  {#if onclose}
    <button bind:this={closeButton} type="button" class={['button quiet icon-button', !large && 'small']} aria-label={closeLabel} title={closeLabel}
      disabled={locked} onclick={onclose}><Icon name="x" /></button>
  {/if}
  {#if children}<div class="panel-header-row">{@render children()}</div>{/if}
</header>
