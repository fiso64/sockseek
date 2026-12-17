<script lang="ts">
  import type { Snippet } from 'svelte';
  import { anchoredMenu, focusMenuItem, menuKeys } from '../lib/anchored-menu';
  import Icon from './Icon.svelte';

  // An item of a menu that opens a further menu beside it. Its children are that
  // menu's items. The owning menu still decides when the whole thing closes; the
  // panel stays inside it in the document, so its outside-click check covers both.
  let { label, testId, children }: { label: string; testId?: string; children: Snippet } = $props();
  let open = $state(false);
  // The keyboard moves into the menu it opens; a pointer that only passes over does not take the focus.
  let focused = $state(false);
  let trigger = $state<HTMLButtonElement>();
  let panel = $state<HTMLDivElement>();
  let leaving: ReturnType<typeof setTimeout> | undefined;

  function enter(): void {
    clearTimeout(leaving);
    if (!open) focused = false;
    open = true;
  }
  // The pointer crosses a gap on its way to the panel.
  function leave(): void {
    clearTimeout(leaving);
    leaving = setTimeout(() => (open = false), 200);
  }
  function triggerKeydown(event: KeyboardEvent): void {
    if (event.key !== 'ArrowRight') return;
    event.preventDefault();
    // A pointer may have opened it already, without giving it the focus.
    if (open) focusMenuItem(panel);
    else { focused = true; open = true; }
  }
  function panelKeydown(event: KeyboardEvent): void {
    if (event.key !== 'ArrowLeft') return;
    event.preventDefault();
    open = false;
    trigger?.focus();
  }
</script>

<!-- svelte-ignore a11y_no_static_element_interactions -->
<span class="submenu" onpointerenter={(event) => { if (event.pointerType === 'mouse') enter(); }}
  onpointerleave={(event) => { if (event.pointerType === 'mouse') leave(); }}>
  <button bind:this={trigger} type="button" role="menuitem" class="menu-item submenu-trigger" data-testid={testId}
    aria-haspopup="menu" aria-expanded={open} onclick={(event) => { clearTimeout(leaving); focused = event.detail === 0; open = true; }} onkeydown={triggerKeydown}>
    <span>{label}</span><Icon name="chevron-right" />
  </button>
  {#if open}
    <!-- svelte-ignore a11y_no_noninteractive_element_interactions -->
    <div bind:this={panel} class="popover-panel submenu-panel" role="menu" aria-label={label} tabindex="-1"
      use:anchoredMenu={{ anchor: trigger, side: 'beside', gap: 2 }} use:menuKeys={{ focus: focused }} onkeydown={panelKeydown}>
      {@render children()}
    </div>
  {/if}
</span>
