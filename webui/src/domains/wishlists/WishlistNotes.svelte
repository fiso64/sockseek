<script lang="ts">
  import { onDestroy } from 'svelte';
  import LinkifiedText from '../../components/LinkifiedText.svelte';

  /** A wishlist's free text: shown when there is any, and edited in place. */
  let { notes, disabled, editing = $bindable(false), onsave }: {
    notes: string;
    disabled: boolean;
    editing?: boolean;
    /** Resolves to whether the notes were saved. */
    onsave: (notes: string) => Promise<boolean>;
  } = $props();

  let draft = $state('');
  /** The notes the field was opened on. They can change elsewhere while it is open. */
  let opened = '';
  /** What is being saved, shown until the daemon has answered. */
  let saving = $state<string | null>(null);
  let shown = $derived(saving ?? notes);
  let expanded = $state(false);
  let clamped = $state(false);
  let textElement = $state<HTMLDivElement>();

  $effect(() => {
    const element = textElement;
    void shown;
    if (!element || expanded) return;
    const measure = () => { clamped = element.scrollHeight > element.clientHeight + 1; };
    measure();
    const observer = new ResizeObserver(measure);
    observer.observe(element);
    return () => observer.disconnect();
  });

  /** Opens the field, or saves and closes it. */
  export function toggle(): void {
    if (editing) void save();
    else editing = true;
  }

  function start(field: HTMLTextAreaElement): void {
    opened = shown;
    // A save that failed left its text to go on from.
    if (!draft) draft = shown;
    field.value = draft;
    field.focus();
    field.setSelectionRange(field.value.length, field.value.length);
  }

  async function save(): Promise<void> {
    if (!editing) return;
    editing = expanded = false;
    const next = draft.trim();
    draft = '';
    if (next === opened) return;
    saving = next;
    const saved = await onsave(next);
    // A later save has taken over from this one.
    if (saving !== next) return;
    saving = null;
    if (saved || left) return;
    // Opened again meanwhile, the field has its own text, which leaving it must still save.
    if (editing) opened = notes;
    else { draft = next; editing = true; }
  }
  // Leaving the wishlist leaves the field too.
  let left = false;
  onDestroy(() => { left = true; void save(); });

  function keydown(event: KeyboardEvent): void {
    if (event.key === 'Escape') {
      event.preventDefault();
      event.stopPropagation();
      draft = '';
      editing = false;
    } else if (event.key === 'Enter' && (event.ctrlKey || event.metaKey)) {
      event.preventDefault();
      void save();
    }
  }
</script>

{#if editing}
  <textarea class="field wishlist-notes-field" class:empty={!shown} data-testid="wishlist-notes-field" aria-label="Wishlist notes" placeholder="Notes…" rows="4"
    bind:value={draft} use:start onblur={() => void save()} onkeydown={keydown}></textarea>
{:else if shown}
  <div class="well wishlist-notes">
    <!-- The heading's notes button is the keyboard control; the text is a larger target for the pointer. -->
    <!-- svelte-ignore a11y_click_events_have_key_events, a11y_no_static_element_interactions -->
    <div class="wishlist-notes-text user-profile-description" class:clamped={!expanded} data-testid="wishlist-notes" bind:this={textElement}
      onclick={(event) => { if (!disabled && !(event.target as Element).closest('a')) editing = true; }}><LinkifiedText text={shown} /></div>
    {#if clamped}
      <button type="button" class="text-button" aria-expanded={expanded} onclick={() => (expanded = !expanded)}>{expanded ? 'Show less' : 'Show more'}</button>
    {/if}
  </div>
{/if}

<style>
  /* The text and its field are one box: editing changes neither the size nor the place of a line. */
  .wishlist-notes, .wishlist-notes-field { display: block; width: 100%; margin: 0 0 16px; padding: 8px 12px; font-size: var(--font-md); line-height: 1.5; }
  .wishlist-notes-text { color: var(--muted); cursor: text; }
  .clamped { display: -webkit-box; -webkit-box-orient: vertical; -webkit-line-clamp: 12; line-clamp: 12; overflow: hidden; }
  .text-button { margin: 2px 0 -2px -8px; }
  .wishlist-notes-field { max-height: 50vh; resize: none; field-sizing: content; }
  .wishlist-notes-field.empty { min-height: calc(3lh + 18px); }
</style>
