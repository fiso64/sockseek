<script lang="ts">
  import { tick } from 'svelte';
  import Icon from '../../components/Icon.svelte';
  import { anchoredPopover } from '../../lib/anchored-menu';
  import SearchConfiguration from './SearchConfiguration.svelte';
  import type { SearchDraft } from './model';

  /**
   * The settings of a search typed into a bar: a button at the bar's end and the
   * popover it opens. Submitting goes through `submit`, which waits while the
   * settings are still being worked out and refuses while they are invalid.
   */
  let { draft, busy = false, anchored = false, open = $bindable(false), error = $bindable(null), onchange }: {
    draft: SearchDraft;
    busy?: boolean;
    /** Placed under the button rather than under the top bar's search. */
    anchored?: boolean;
    open?: boolean;
    /** Why the settings cannot be used, while they cannot. */
    error?: string | null;
    onchange: (value: SearchDraft) => void;
  } = $props();

  let button = $state<HTMLButtonElement>();
  let popover = $state<HTMLElement>();
  let mounted = $state(false);
  let pending = $state(false);
  let resolved = $state(false);
  let configured = $state(false);
  let queued = $state<{ key: string; run: () => void } | null>(null);
  // The panel judges this against resolved defaults once opened; until
  // then any setting the draft carries, such as a chosen suggestion's, counts.
  let customized = $derived(mounted ? configured
    : Boolean(draft.expectedLength || draft.profileNames?.length
      || (draft.searchSettings && Object.keys(draft.searchSettings).length)));
  let key = $derived(JSON.stringify([draft.resultMode, draft.mode, draft.query, draft.artist, draft.title]));

  $effect(() => {
    const waiting = queued;
    if (!waiting) return;
    if (waiting.key !== key || (error && !pending)) {
      queued = null;
      return;
    }
    if (pending || !resolved || error) return;
    // SearchConfiguration publishes its sparse settings patch in the same
    // update cycle as readiness. Run with the settled draft, not stale defaults.
    void tick().then(() => {
      if (queued !== waiting || waiting.key !== key || pending || error || busy) return;
      queued = null;
      waiting.run();
    });
  });

  /** Runs `run` once the settings are ready, or never if they turn out invalid. */
  export function submit(run: () => void): void {
    if (busy) return;
    if (pending) {
      queued = { key, run };
      return;
    }
    if (queued) return;
    if (!error) run();
  }

  /** Closes the popover and drops a waiting submission. */
  export function dismiss(): void {
    queued = null;
    if (pending) error = null;
    pending = false;
    open = false;
  }

  // Anchored, Escape or a press anywhere else closes the popover; the top bar's search dismisses itself.
  function windowKeydown(event: KeyboardEvent): void {
    if (anchored && open && event.key === 'Escape' && event.target instanceof Node && (popover?.contains(event.target) || button?.contains(event.target))) {
      event.preventDefault();
      open = false;
      button?.focus();
    }
  }

  function windowPointerdown(event: PointerEvent): void {
    if (anchored && open && event.target instanceof Node && !popover?.contains(event.target) && !button?.contains(event.target)) open = false;
  }
</script>

<svelte:window onkeydown={windowKeydown} onpointerdown={windowPointerdown} />

<button type="button" bind:this={button} data-testid="search-config-toggle" class="button search-settings-button" aria-label="New search settings" title="Search settings" aria-expanded={open}
  onclick={() => { mounted = true; open = !open; }}><Icon name="sliders" />{#if customized}<i class="settings-disclosure-customized" aria-hidden="true"></i>{/if}</button>
{#if mounted}
  <!-- Anchored, it is placed as it opens: a hidden popover has nothing to measure. -->
  <section bind:this={popover} data-shortcuts-blocked={open} class:anchored class="popover-panel form search-config-popover" aria-label="New search settings" style:display={open ? undefined : 'none'}
    use:anchoredPopover={{ anchor: anchored && open ? button : undefined, align: 'end', gap: 8, viewportMargin: 16, minHeight: 240 }}>
    <SearchConfiguration {draft} active={open} bind:resolved bind:customized={configured} {onchange}
      onvalidation={(message, waiting) => { error = message; pending = waiting; }} onclose={() => open = false} />
  </section>
{/if}
