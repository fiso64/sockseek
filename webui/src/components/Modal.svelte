<script lang="ts">
  import { onMount, tick, type Snippet } from 'svelte';
  import Icon from './Icon.svelte';

  let { title, heading: headingContent, label = title, closeLabel = 'Close dialog', wide = false, compact = false, flush = false, top = false, locked = false, focusField = true, error, actions, onclose, children }: {
    title: string;
    /** Shown in place of the title, when the heading holds more than text. */
    heading?: Snippet;
    label?: string;
    closeLabel?: string;
    wide?: boolean;
    compact?: boolean;
    /** The content reaches the dialog's edges and scrolls by itself, with what it pins below. */
    flush?: boolean;
    /** The dialog hangs from near the top of the window: as its content grows, only its lower edge moves. */
    top?: boolean;
    locked?: boolean;
    /** Opens in its first field. Off for a dialog that is not there to be typed into. */
    focusField?: boolean;
    /** Why the dialog's action failed. */
    error?: string | null;
    /** The dialog's buttons, the one that accepts it last. They stay in reach while the content scrolls. */
    actions?: Snippet;
    onclose: () => void;
    children: Snippet;
  } = $props();
  let layer: HTMLDivElement;
  let dialog: HTMLDivElement;
  let heading: HTMLHeadingElement;
  let closeButton: HTMLButtonElement;
  let pressedOutside = false;
  let restoreFocus: HTMLElement | null = null;

  // A popover in the top layer, not showModal(): a modal <dialog> makes the rest
  // of the page inert, which browsers apply as a style recalculation of every
  // element on open and again on close, so long lists made dialogs sluggish.
  // aria-modal tells assistive technology the page behind is unavailable; the
  // full-screen layer blocks pointers and the handlers below keep the keyboard inside.
  onMount(() => {
    restoreFocus = document.activeElement instanceof HTMLElement ? document.activeElement : null;
    openModals.push(dialog);
    layer.showPopover();
    void tick().then(() => {
      // Respect explicit content focus; prefer a visible field over dialog chrome.
      if (!dialog.isConnected || dialog.contains(document.activeElement) && document.activeElement !== closeButton && document.activeElement !== heading) return;
      const field = focusField && [...dialog.querySelectorAll<HTMLElement>(
        '.modal-body :is(input:not([type="hidden"], [type="checkbox"], [type="radio"]), textarea, select)',
      )].find(element => !element.matches(':disabled') && !element.closest('[inert]')
        && element.checkVisibility({ checkOpacity: true, checkVisibilityCSS: true }));
      (field || heading).focus({ preventScroll: true });
    });
    return () => openModals.splice(openModals.indexOf(dialog), 1);
  });

  function keydown(event: KeyboardEvent): void {
    if (event.defaultPrevented || openModals.at(-1) !== dialog) return;
    if (event.key === 'Escape') {
      // A menu or popover open in the dialog takes it first.
      if (dialog.querySelector(':popover-open')) return;
      event.preventDefault();
      dismiss();
    } else if (event.key === 'Tab') {
      trapTab(event);
    } else if (event.key === 'Enter' && event.ctrlKey && !event.repeat && !event.altKey && !event.metaKey && !locked) {
      // Opt in through the primary button's shortcut so its existing click handler
      // and disabled state remain the single acceptance path, including inside inputs.
      const primary = dialog.querySelector<HTMLButtonElement>('button[aria-keyshortcuts="Control+Enter"]');
      if (!primary) return;
      event.preventDefault();
      if (!primary.disabled) primary.click();
    }
  }

  function trapTab(event: KeyboardEvent): void {
    const focusable = [...dialog.querySelectorAll<HTMLElement>(
      'a[href], button, input, select, textarea, summary, [tabindex]:not([tabindex="-1"])',
    )].filter(element => !element.matches(':disabled') && !element.closest('[inert]')
      && element.checkVisibility({ checkVisibilityCSS: true }));
    if (!focusable.length) return;
    const first = focusable[0]!, last = focusable.at(-1)!;
    const current = document.activeElement;
    if (event.shiftKey ? current === first || !dialog.contains(current) : current === last || !dialog.contains(current)) {
      event.preventDefault();
      (event.shiftKey ? last : first).focus();
    }
  }

  // Focus moved behind the modal by other means (a script, assistive technology) returns to it.
  function focusin(event: FocusEvent): void {
    if (openModals.at(-1) === dialog && event.target instanceof Node && !dialog.contains(event.target)
      && !(event.target instanceof Element && event.target.closest('[popover]:popover-open')))
      heading.focus({ preventScroll: true });
  }

  function dismiss(): void {
    if (locked) return;
    layer.hidePopover();
    onclose();
    restoreFocus?.focus({ preventScroll: true });
  }
</script>

<script module lang="ts">
  /** Open modals, top-most last: only it handles keys and keeps focus. */
  const openModals: HTMLElement[] = [];
</script>

<svelte:document onkeydown={keydown} onfocusin={focusin} />

<!-- The layer covers the page: a press that starts and ends on it, outside the
     dialog, dismisses. Escape is handled for the document above. Its events
     still bubble (window listeners close nested popovers); row handlers skip
     them with insideModal(). -->
<!-- svelte-ignore a11y_click_events_have_key_events, a11y_no_static_element_interactions -->
<div popover="manual" class="modal-layer" bind:this={layer}
  onpointerdown={(event) => { pressedOutside = event.target === layer; }}
  onclick={(event) => { if (pressedOutside && event.target === layer) dismiss(); }}>
  <div role="dialog" aria-modal="true" tabindex="-1" class="popover-panel modal" bind:this={dialog} class:wide class:compact class:flush class:top aria-label={label}>
    <header class="panel-header">
      <h2 bind:this={heading} tabindex="-1">{#if headingContent}{@render headingContent()}{:else}{title}{/if}</h2>
      <button bind:this={closeButton} type="button" class="button quiet modal-close" aria-label={closeLabel} disabled={locked} onclick={dismiss}><Icon name="x" /></button>
    </header>
    <div class="modal-body">{@render children()}</div>
    {#if error}<p class="modal-error" role="alert">{error}</p>{/if}
    {#if actions}<footer class="modal-actions">{@render actions()}</footer>{/if}
  </div>
</div>

<style>
  /* Dialogs can live inside rows: nothing of the row (type, cursor) may carry over. */
  .modal-layer { position: fixed; inset: 0; width: 100%; height: 100%; max-width: none; max-height: none; margin: 0; padding: 0;
    border: 0; overflow: hidden; background: color-mix(in srgb, var(--bg) 74%, transparent); backdrop-filter: blur(3px);
    color: var(--text); cursor: auto; }
  .modal-layer:popover-open { display: grid; place-items: center; }
  .modal { display: flex; flex-direction: column; width: min(40rem, calc(100vw - 48px)); max-height: calc(100dvh - 48px); padding: 0; border-radius: var(--radius-lg); font-size: var(--font-base); font-weight: 400; line-height: 1.5; overflow: hidden; }
  .modal.wide { width: min(1000px, calc(100vw - 48px)); height: min(920px, calc(100dvh - 48px)); }
  .modal.compact { width: min(28rem, calc(100vw - 32px)); }
  header { display: flex; flex-shrink: 0; align-items: center; justify-content: space-between; gap: 16px; padding: 16px 20px; }
  h2 { min-width: 0; margin: 0; font-size: var(--font-xl); font-weight: 600; }
  h2:focus { outline: none; }
  /* The cross itself, not the space around it, ends where the content does. */
  .modal-close { width: 32px; height: 32px; margin-right: -8px; display: grid; place-items: center; padding: 0; border-radius: var(--radius-md); }
  .modal-close :global(.app-icon) { --app-icon-size: 16px; }
  .modal-body { min-height: 0; overflow: auto; overscroll-behavior: contain; padding: 16px; }
  .modal-error { flex: none; margin: 0; padding: 0 16px 16px; color: var(--danger); font-size: var(--font-md); overflow-wrap: anywhere; }
  .modal-actions { flex: none; display: flex; align-items: center; justify-content: flex-end; flex-wrap: wrap; gap: 8px; padding: 0 16px 16px; }
  /* A short dialog is a few lines of text, perhaps with a field. They line up with the title. */
  .compact .modal-body { display: grid; gap: 12px; padding: 16px 20px 20px; }
  .compact .modal-error { padding: 0 20px 16px; }
  .compact .modal-actions { padding: 0 20px 20px; }
  .compact .modal-body > :global(p) { margin: 0; color: var(--muted); font-size: var(--font-md); overflow-wrap: anywhere; }
  .compact .modal-body > :global(.config-check) { margin-top: 0; font-size: var(--font-md); }
  .compact .modal-body > :global(p > strong) { color: var(--text); font-weight: 600; }
  .wide .modal-body { flex: 1; padding: 0; overflow: hidden; }
  .modal.flush { height: auto; }
  .modal.top { align-self: start; margin-top: min(18dvh, 160px); max-height: calc(100dvh - min(18dvh, 160px) - 24px); }
  /* Room for the automatic download's longest setting on one line. */
  @media (min-width: 641px) { .modal.top:not(.wide) { width: min(42.5rem, calc(100vw - 48px)); } }
  .flush .modal-error { padding: 12px 16px 0; }
  .flush .modal-actions { padding: 12px 16px; border-top: 1px solid var(--panel-border); }
  .flush .modal-body { flex: 0 1 auto; display: flex; flex-direction: column; padding: 0; overflow: hidden; }
  @media (max-width: 980px) { .modal, .modal.wide { width: calc(100vw - 32px); max-height: calc(100dvh - 32px); } .modal.wide:not(.flush) { height: min(920px, calc(100dvh - 32px)); } }
  /* Phones: wide dialogs fill the screen; short ones stay centred cards. */
  @media (max-width: 640px) { .compact .modal-actions > :global(:is(.button, .split-button)), .compact .modal-actions :global(.split-button-main) { flex: 1 0 auto; } .modal:is(.wide, .flush) { width: 100vw; max-width: 100vw; height: 100dvh; max-height: 100dvh; margin-top: 0; border: 0; border-radius: 0; } .flush .modal-body { flex: 1; } }
</style>
