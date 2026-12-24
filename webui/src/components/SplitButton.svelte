<script lang="ts">
  import type { AppIconName } from '../app/icons';
  import { anchoredMenu, menuDismiss, menuKeys } from '../lib/anchored-menu';
  import Icon from './Icon.svelte';

  /** A default action with further ways to do the same thing behind an arrow.
   * Without alternatives it is an ordinary button. */
  let { label, icon, disabled = false, menuDisabled = disabled, onclick, menuLabel, items = [], look = '', accepts = false, menuAlign = 'end', testId, class: extraClass = '' }: {
    label: string;
    icon?: AppIconName;
    disabled?: boolean;
    /** The alternatives can stay reachable while the default action is unavailable. */
    menuDisabled?: boolean;
    onclick: () => void;
    menuLabel: string;
    /** Items that carry `checked` form a single choice; the current one is ticked. */
    items?: readonly { id: string; label: string; checked?: boolean; onselect: () => void }[];
    /** Paints both halves as the page's main way in, or as the button that accepts a dialog. */
    look?: 'tinted' | 'primary' | '';
    /** The dialog's Ctrl+Enter presses it. */
    accepts?: boolean;
    /** The side of the button the menu lines up with: a button at the left of its row opens to the right. */
    menuAlign?: 'start' | 'end';
    testId?: string;
    class?: string;
  } = $props();
  let root = $state<HTMLSpanElement | null>(null);
  let toggle = $state<HTMLButtonElement | null>(null);
  let open = $state(false);
  // An action listed after a choice lines up with the choice's labels.
  let choices = $derived(items.some(item => item.checked !== undefined));

  function close(refocus: boolean): void {
    open = false;
    if (refocus) toggle?.focus();
  }
  function choose(select: () => void): void {
    close(true);
    select();
  }
</script>

<span class="split-button" bind:this={root}>
  <button type="button" class={`button ${items.length ? 'split-button-main' : ''} ${look} ${extraClass}`} data-testid={testId}
    aria-label={label} title={label} aria-keyshortcuts={accepts ? 'Control+Enter' : undefined} {disabled} {onclick}>
    {#if icon}<Icon name={icon} />{/if}<span>{label}</span>
  </button>
  {#if items.length}
    <button bind:this={toggle} type="button" class={`button split-button-toggle ${look}`} data-testid={testId ? `${testId}-menu` : undefined}
      aria-label={menuLabel} aria-haspopup="menu" aria-expanded={open} disabled={menuDisabled} onclick={() => (open = !open)}>
      <svg viewBox="0 0 16 16" aria-hidden="true"><path d="m4 6 4 4 4-4" /></svg>
    </button>
    {#if open}
      <div class="popover-panel split-button-menu" role="menu" aria-label={menuLabel} 
        use:anchoredMenu={{ anchor: root, align: menuAlign }} use:menuKeys use:menuDismiss={{ root, close }}>
        {#each items as item (item.id)}
          <button class="menu-item" class:active={item.checked} type="button" role={item.checked === undefined ? 'menuitem' : 'menuitemradio'}
            aria-checked={item.checked} data-testid={testId ? `${testId}-${item.id}` : undefined} onclick={() => choose(item.onselect)}>
            {#if choices}<span class="split-button-check">{item.checked ? '✓' : ''}</span>{/if}
            <span>{item.label}</span>
          </button>
        {/each}
      </div>
    {/if}
  {/if}
</span>
