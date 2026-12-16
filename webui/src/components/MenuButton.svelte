<script lang="ts">
  import type { Snippet } from 'svelte';
  import type { AppIconName } from '../app/icons';
  import { anchoredMenu, menuKeys } from '../lib/anchored-menu';
  import Icon from './Icon.svelte';

  /** A button that opens a menu of actions below it. The menu's items are its children;
   *  each calls `close` when it acts, which returns the keyboard to the button. */
  let { label, text, icon, class: buttonClass = 'button', menuClass = '', align = 'end', disabled = false, testId, onopen, children }: {
    /** Names the button for assistive technology and as its tooltip. */
    label: string;
    /** Shown beside the icon; without it the button is the icon alone. */
    text?: string;
    icon?: AppIconName;
    class?: string;
    menuClass?: string;
    align?: 'start' | 'end';
    disabled?: boolean;
    testId?: string;
    onopen?: () => void;
    children: Snippet<[close: () => void]>;
  } = $props();
  let root = $state<HTMLSpanElement>();
  let button = $state<HTMLButtonElement>();
  let open = $state(false);

  function toggle(): void {
    open = !open;
    if (open) onopen?.();
  }
  function close(): void {
    if (!open) return;
    open = false;
    button?.focus();
  }
</script>

<svelte:window
  onpointerdown={(event) => { if (open && !root?.contains(event.target as Node)) open = false; }}
  onkeydown={(event) => { if (open && event.key === 'Escape') { event.preventDefault(); close(); } }} />

<span class="menu-button" bind:this={root}>
  <button bind:this={button} type="button" class={buttonClass} data-testid={testId} aria-haspopup="menu" aria-expanded={open}
    aria-label={label} title={label} {disabled} onclick={toggle}>
    {#if icon}<Icon name={icon} />{/if}{#if text}<span>{text}</span>{/if}
  </button>
  {#if open}
    <div class={`popover-panel row-menu ${menuClass}`} role="menu" aria-label={label} use:anchoredMenu={{ anchor: button, align }} use:menuKeys>
      {@render children(close)}
    </div>
  {/if}
</span>
