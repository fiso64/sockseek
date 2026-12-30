<script lang="ts">
  import { keyboardShortcutsBlocked } from '../lib/keyboard';
  import Icon from './Icon.svelte';
  interface Props {
    selectedCount: number;
    visible?: boolean;
    floatingLabel?: string;
    countPending?: boolean;
    detail?: string;
    actionDisabled?: boolean;
    optionsLabel?: string;
    optionsOpen?: boolean;
    optionsCustomized?: boolean;
    onclear: () => void;
    onselectall?: () => void;
    onoptions?: () => void;
    onaction?: () => void;
  }

  let {
    selectedCount,
    visible = selectedCount > 0,
    floatingLabel = `Download ${selectedCount}`,
    countPending = false,
    detail,
    actionDisabled = false,
    optionsLabel = 'Download options',
    optionsOpen = false,
    optionsCustomized = false,
    onclear,
    onselectall,
    onoptions,
    onaction = () => {},
  }: Props = $props();

  let toolbarHeight = $state(0);
  // Popovers that open from the bar sit above it, however many rows it wraps to.
  $effect(() => {
    const root = document.documentElement.style;
    root.setProperty('--selection-toolbar-height', `${toolbarHeight}px`);
    return () => root.removeProperty('--selection-toolbar-height');
  });
  let canSelectAll = $derived(Boolean(onselectall));
  let display = $state.raw({ visible: false, label: '', selectAll: false, counting: false });
  $effect(() => {
    const next = { visible, label: floatingLabel, selectAll: canSelectAll, counting: countPending };
    // Keep the last settled layout during a quick recount. Actions use the live state.
    if (visible && countPending) {
      const timer = setTimeout(() => display = next, 300);
      return () => clearTimeout(timer);
    }
    display = next;
  });

  let downloadDisabled = $derived(actionDisabled || countPending);
  function downloadByKey(event: KeyboardEvent): void {
    if (event.key !== 'Enter' || !event.ctrlKey || event.repeat || !visible || downloadDisabled
      || keyboardShortcutsBlocked(event, true)) return;
    event.preventDefault();
    onaction();
  }
  // An open popover, menu or dialog, or a row the keyboard is on, takes Escape first; this listener runs before or after theirs.
  function clearByKey(event: KeyboardEvent): void {
    if (event.key !== 'Escape' || event.repeat || !selectedCount || keyboardShortcutsBlocked(event)
      || document.querySelector('[role="menu"], .keyboard-current')) return;
    onclear();
  }
</script>

<svelte:window onkeydown={(event) => { downloadByKey(event); clearByKey(event); }} />

{#if display.visible}
  <div class="selection-space" style:height={`${toolbarHeight}px`} aria-hidden="true"></div>
  <div class="popover-panel floating-selection-actions quiet-buttons" aria-label="Selection actions" bind:clientHeight={toolbarHeight}>
    {#if detail}<span class="floating-selection-detail"><span>{detail}</span></span>{/if}
    {#if display.selectAll}<button type="button" class="button large floating-select-action" onclick={onselectall}>Select all</button>{/if}
    <button type="button" class="button large floating-deselect-action" onclick={onclear}>Deselect all</button>
    {#if onoptions}
      <button
        type="button"
        class:customized={optionsCustomized}
        class="button icon-button large floating-options-action"
        aria-label={optionsLabel}
        title={optionsLabel}
        aria-expanded={optionsOpen}
        onclick={onoptions}
      >
        <Icon name="sliders" />
        {#if optionsCustomized}<i aria-hidden="true"></i>{/if}
      </button>
    {/if}
    <button type="button" class="button primary large floating-download-action" class:recounting={countPending && !display.counting && !actionDisabled}
      aria-keyshortcuts="Control+Enter" aria-busy={countPending || undefined} disabled={downloadDisabled} onclick={onaction}>
      <span>{display.label}</span><kbd class="button-shortcut" aria-hidden="true">Ctrl+Enter</kbd>
    </button>
  </div>
{/if}

<style>
  .selection-space { display: none; }
  @media (max-width: 640px) { .selection-space { display: block; } }
  .floating-download-action { font-variant-numeric: tabular-nums; }
  .floating-download-action.recounting:disabled { opacity: 1; }
</style>
