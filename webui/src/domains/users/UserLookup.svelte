<script lang="ts" module>
  // Opening a user replaces the page and this field with it: the next field reads the history once the user is in it.
  let recording: Promise<unknown> = Promise.resolve();
</script>

<script lang="ts">
  import ResultFilterControl from '../../components/ResultFilterControl.svelte';
  import Icon from '../../components/Icon.svelte';
  import { daemonApi } from '../../api/client';
  import type { Schema } from '../../api/types';
  import { isSoulseekLink, parseSoulseekLink } from './soulseek-link';
  import type { UserBrowseView } from './session';

  interface Props {
    value: string;
    /** What Enter opens for a username: the view the page shows. A slsk:// link opens what it links to. */
    view: UserBrowseView;
    /** Asks for focus, as when a link typed into the search bar continues here. */
    focus?: boolean;
    onfocused?: () => void;
    onsubmit: (text: string) => void;
  }
  let { value = $bindable(), view, focus = false, onfocused, onsubmit }: Props = $props();
  let control = $state<ResultFilterControl>();
  $effect(() => {
    if (!focus || !control) return;
    control.focus();
    onfocused?.();
  });
  const label = $derived(view === 'shares' ? 'Browse user files' : 'Search users');

  // The users opened before, read again each time the field is entered.
  let history = $state<Schema<'UserHistoryEntryDto'>[]>([]);
  let open = $state(false);
  // No suggestion is chosen until the arrows choose one: Enter opens what was typed.
  let index = $state(-1);
  const prefix = $derived(value.trim().toLowerCase());
  const suggestions = $derived(isSoulseekLink(value) ? []
    : history.filter(entry => entry.username.toLowerCase().startsWith(prefix) && entry.username !== value.trim()));
  const showing = $derived(open && suggestions.length > 0);
  // Typing starts over; the history arriving or shrinking keeps what the arrows chose, when it still exists.
  $effect(() => { prefix; index = -1; });
  $effect(() => { if (index >= suggestions.length) index = -1; });

  function entered(): void {
    open = true;
    void recording.then(() => daemonApi.getUserHistory()).then(entries => history = entries).catch(() => {});
  }

  function choose(username: string): void {
    value = username;
    submit(username);
  }

  function submit(text: string): void {
    open = false;
    // A lost write only loses a suggestion.
    const username = isSoulseekLink(text) ? parseSoulseekLink(text.trim())?.username : text.trim();
    if (username) recording = daemonApi.recordUserHistory(username).catch(() => {});
    onsubmit(text);
  }

  function remove(username: string): void {
    history = history.filter(entry => entry.username !== username);
    daemonApi.removeUserHistory(username).catch(() => {});
  }

  function keydown(event: KeyboardEvent): void {
    if (event.isComposing) return;
    if ((event.key === 'ArrowDown' || event.key === 'ArrowUp') && suggestions.length) {
      event.preventDefault();
      if (!open) { open = true; return; }
      const count = suggestions.length;
      index = event.key === 'ArrowDown' ? (index + 1) % count : (index <= 0 ? count : index) - 1;
      return;
    }
    if (event.key === 'Escape' && showing) {
      event.preventDefault();
      event.stopPropagation();
      open = false;
      return;
    }
    if (event.key !== 'Enter') return;
    const chosen = showing ? suggestions[index] : undefined;
    if (!chosen && !value.trim()) return;
    event.preventDefault();
    if (chosen) choose(chosen.username);
    else submit(value);
  }
</script>

<div class="user-lookup" onfocusin={entered}
  onfocusout={(event) => { if (!(event.relatedTarget instanceof Node && event.currentTarget.contains(event.relatedTarget))) open = false; }}
  oninput={() => (open = true)}>
  <ResultFilterControl bind:this={control} id="user-lookup" bind:value placeholder={`${label}…`} ariaLabel={label} clearLabel="Clear" onkeydown={keydown} />
  {#if showing}
    <ul class="popover-panel form user-lookup-history" role="listbox" aria-label="Users opened before" data-testid="user-lookup-history">
      {#each suggestions as entry, position (entry.username)}
        <li role="option" aria-selected={position === index}>
          <button type="button" tabindex="-1" class="menu-item" class:active={position === index}
            onpointerdown={(event) => event.preventDefault()} onclick={() => choose(entry.username)}>{entry.username}</button>
          <button type="button" tabindex="-1" class="button quiet icon-button small user-lookup-remove" data-action="user-history-remove"
            aria-label={`Remove ${entry.username} from the history`} title="Remove from history"
            onpointerdown={(event) => event.preventDefault()} onclick={() => remove(entry.username)}><Icon name="x" /></button>
        </li>
      {/each}
    </ul>
  {/if}
</div>
