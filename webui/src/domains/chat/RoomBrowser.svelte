<script lang="ts">
  import { onMount } from 'svelte';
  import { daemonApi } from '../../api/client';
  import type { Schema } from '../../api/types';
  import { formatCount } from '../../app/format';
  import Icon from '../../components/Icon.svelte';
  import LoadingIndicator from '../../components/LoadingIndicator.svelte';
  import Modal from '../../components/Modal.svelte';
  import { keyboardList, resultList } from '../../lib/keyboard';

  type AvailableRoom = Schema<'AvailableRoomDto'>;

  /** The rooms on the Soulseek server, busiest first, as Nicotine+ lists them. */
  let { joined, onjoin, onclose }: {
    /** Names of the rooms already joined: choosing one opens it. */
    joined: ReadonlySet<string>;
    /** Joins or opens the room; resolves to why it could not. */
    onjoin: (name: string) => Promise<Error | null>;
    onclose: () => void;
  } = $props();

  let rooms = $state<AvailableRoom[]>([]);
  let truncated = $state(false);
  let loading = $state(true);
  let error = $state<Error | null>(null);
  let filter = $state('');
  let joining = $state<string | null>(null);
  let joinError = $state<Error | null>(null);
  let request = 0;

  let shown = $derived.by(() => {
    const needle = filter.trim().toLocaleLowerCase();
    if (!needle) return rooms;
    // The room named exactly as typed first, so Enter opens it.
    const typed = filter.trim();
    return rooms.filter(room => room.name.toLocaleLowerCase().includes(needle))
      .sort((left, right) => Number(right.name === typed) - Number(left.name === typed));
  });
  let typedRoom = $derived(filter.trim());
  // Any name can be joined, or created, whether or not the list has it or could be read.
  let typedIsNew = $derived(Boolean(typedRoom) && !rooms.some(room => room.name === typedRoom));

  onMount(() => { void load(false); });

  async function join(name: string): Promise<void> {
    if (joining) return;
    joining = name;
    joinError = null;
    try { joinError = await onjoin(name); }
    finally { joining = null; }
  }

  async function load(refresh: boolean): Promise<void> {
    const current = ++request;
    loading = true;
    error = null;
    try {
      const page = await daemonApi.getAvailableRooms(refresh);
      if (current !== request) return;
      rooms = page.items.sort((left, right) => right.userCount - left.userCount || left.name.localeCompare(right.name));
      truncated = page.truncated;
    } catch (cause) {
      if (current === request) error = cause instanceof Error ? cause : new Error(String(cause));
    } finally {
      if (current === request) loading = false;
    }
  }
</script>

<Modal title="Rooms" closeLabel="Close rooms" top flush {onclose}>
  <div class="room-browser" data-testid="room-browser"
    use:keyboardList={{ scope: 'room-browser', revision: [shown, typedIsNew], contained: true }}
    use:resultList={{ field: 'room-browser-filter', revision: [shown, typedIsNew] }}>
    <div class="room-browser-toolbar">
      <input class="field" id="room-browser-filter" type="text" autocomplete="off" spellcheck="false" aria-label="Filter rooms" placeholder="Find, join or create a room…" bind:value={filter}/>
      <button type="button" class="button quiet icon-button" data-action="refresh-rooms" aria-label="Refresh rooms" title="Refresh"
        disabled={loading} onclick={() => void load(true)}><Icon name="refresh" spin={loading}/></button>
    </div>
    {#if joinError}<p class="mutation-status rejected room-browser-error" role="alert">Join failed: {joinError.message}</p>{/if}
    {#if error}
      <p class="mutation-status rejected room-browser-error" role="alert">Room list unavailable: {error.message}</p>
    {:else if loading && !rooms.length}
      <LoadingIndicator label="Loading rooms" />
    {:else}
      <div class="room-browser-rows">
        {#each shown as room (room.name)}
          {@const isJoined = joined.has(room.name)}
          <button type="button" class="choice room-browser-row" data-room={room.name} data-keyboard-item={room.name} data-result disabled={!!joining}
            onclick={() => void join(room.name)}>
            <span class="room-browser-name"><span class="room-mark" aria-hidden="true">#</span>{room.name}</span>
            <span class="room-browser-tags">
              {#if joining === room.name}<span>Joining…</span>
              {:else if isJoined}<span>Joined</span>{/if}
              {#if room.kind === 'Private'}<span class="badge">Private</span>{/if}
              {#if room.owned}<span class="badge">Owner</span>{:else if room.moderated}<span class="badge">Operator</span>{/if}
            </span>
            <span class="room-browser-users">{formatCount(room.userCount)}</span>
          </button>
        {:else}
          {#if !typedRoom}<p class="room-browser-note">No rooms</p>{/if}
        {/each}
      </div>
      {#if truncated}<p class="room-browser-note">Only part of the server's room list is shown.</p>{/if}
    {/if}
    <!-- Below the rooms that match, so Enter opens a listed room before it makes a new one. -->
    {#if typedIsNew}
      <div class="room-browser-rows typed">
        <button type="button" class="choice room-browser-row" data-action="join-typed-room" data-keyboard-item="typed" data-result disabled={!!joining}
          onclick={() => void join(typedRoom)}>
          <span class="room-browser-name">{joining === typedRoom ? 'Joining' : 'Join or create'} <span class="room-mark" aria-hidden="true">#</span>{typedRoom}</span>
        </button>
      </div>
    {/if}
  </div>
</Modal>

<style>
  .room-browser { display: flex; flex-direction: column; min-height: 0; flex: 1; }
  .room-browser-toolbar { display: grid; grid-template-columns: minmax(0, 1fr) auto; gap: 8px; padding: 12px 16px; }
  .room-browser-toolbar input { width: 100%; min-width: 0; height: 36px; padding: 0 10px; border-radius: var(--radius-md); }
  .room-browser-rows { min-height: 0; overflow-y: auto; overscroll-behavior: contain; padding: 0 8px 12px;
    max-height: min(60dvh, 640px); }
  .room-browser-row { width: 100%; display: grid; grid-template-columns: minmax(0, 1fr) auto 4.5rem; gap: 10px; align-items: center;
    padding: 7px 10px; border-radius: var(--radius-md); text-align: left; }
  .room-browser-name { min-width: 0; overflow: hidden; text-overflow: ellipsis; white-space: nowrap; color: var(--text); }
  .room-browser-tags { display: flex; gap: 6px; align-items: center; color: var(--faint); font-size: var(--font-xs); }
  .room-browser-tags .badge { padding: 0 6px; border-radius: var(--radius-sm); }
  .room-browser-users { color: var(--muted); font-size: var(--font-sm); font-variant-numeric: tabular-nums; text-align: right; }
  .room-browser-rows.typed { flex: none; }
  .room-browser-error { margin: 0 16px 10px; }
  .room-browser-note { margin: 0; padding: 4px 16px 12px; color: var(--faint); font-size: var(--font-sm); }
  @media (max-width: 640px) { .room-browser-rows { max-height: none; flex: 1; } }
</style>
