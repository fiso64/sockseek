<script lang="ts">
  import Icon from './Icon.svelte';
  import { anchoredMenu } from '../lib/anchored-menu';

  export type ModeIconOption = {
    value: string;
    label: string;
  };

  interface Props {
    value: string;
    options: ModeIconOption[];
    ariaLabel: string;
    onchange: (value: string) => void;
    onfocussearch: () => void;
    onhelp?: () => void;
    /** Shown on the button when the chosen mode is a variant of a listed option. */
    current?: ModeIconOption;
    toggle?: { label: string; checked: boolean; disabled: boolean; onchange: (checked: boolean) => void };
    open: boolean;
  }

  let { value, options, ariaLabel, onchange, onfocussearch, onhelp, current: shown, toggle, open = $bindable() }: Props = $props();
  let root = $state<HTMLDivElement | null>(null);

  let current = $derived(shown ?? options.find((option) => option.value === value) ?? options[0]);

  /** "Album Search" reads as "Album" on the pill; group modes keep both words. */
  const modeWord = (label: string) => label.replace(/ Search$/, '').replace(/ Groups$/, ' groups');

  function choose(nextValue: string): void {
    onchange(nextValue);
    onfocussearch();
  }

  function toggleMenu(): void {
    open = !open;
    onfocussearch();
  }

  function handleWindowPointerDown(event: PointerEvent): void {
    if (!open) return;
    const target = event.target as Node | null;
    if (target && root?.contains(target)) return;
    open = false;
  }
</script>

<svelte:window onpointerdown={handleWindowPointerDown} />

<div class="mode-icon-toggle" bind:this={root}>
  <button
    type="button"
    class="button mode-icon-button"
    aria-label={`${ariaLabel}: ${current?.label ?? value}. Choose mode.`}
    aria-haspopup="menu"
    aria-expanded={open}
    title={`${current?.label ?? value} · choose mode`}
    onpointerdown={(event) => event.preventDefault()}
    onclick={toggleMenu}
  >
    {current ? modeWord(current.label) : value}<Icon name="chevron-down" />
  </button>

  {#if open}
    <div class="popover-panel mode-icon-menu" use:anchoredMenu={{ anchor: root, align: 'start', gap: 7 }}>
      <div class="mode-menu-choices" role="menu" aria-label={ariaLabel}>
        {#each options as option}
          <button class="menu-item"
            type="button"
            role="menuitemradio"
            aria-checked={option.value === value}
            class:active={option.value === value}
            data-action={`mode-${option.value}`}
            onpointerdown={(event) => event.preventDefault()}
            onclick={() => choose(option.value)}
          >
            <span>{option.label}</span>
            <span class="mode-menu-check" aria-hidden="true">{option.value === value ? '✓' : ''}</span>
          </button>
        {/each}
        {#if toggle}
          <div class="mode-menu-divider" role="separator"></div>
          <button class="menu-item mode-menu-toggle"
            type="button"
            role="menuitemcheckbox"
            aria-checked={toggle.checked}
            disabled={toggle.disabled}
            onpointerdown={(event) => event.preventDefault()}
            onclick={() => { toggle.onchange(!toggle.checked); onfocussearch(); }}
          >
            <span>{toggle.label}</span>
            <span class="switch" class:on={toggle.checked} aria-hidden="true"></span>
          </button>
        {/if}
      </div>
      {#if onhelp}
        <div class="mode-menu-footer">
          <ul class="mode-menu-shortcuts" aria-label="Search bar shortcuts">
            <li><kbd>↑↓</kbd> Mode</li>
            <li><kbd>Ctrl+↵</kbd> Automatic download</li>
          </ul>
          <button type="button" class="button quiet mode-menu-help" aria-label="About search modes" title="About search modes" onclick={() => { open = false; onhelp?.(); }}>
            <Icon name="help" />
          </button>
        </div>
      {/if}
    </div>
  {/if}
</div>
