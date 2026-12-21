<script lang="ts">
  import type { UserLinkActions } from '../../app/navigation';
  import { formatCount, formatSpeed } from '../../app/format';
  import Icon from '../../components/Icon.svelte';
  import { filterPattern } from '../../components/MatchedText.svelte';
  import UsernameLink from '../../components/UsernameLink.svelte';
  import { keyboardList } from '../../lib/keyboard';
  import type { RoomMember, RoomRoster } from './room-roster.svelte';

  /** Who is in a joined room, with their status and shares, as the server keeps the daemon told. */
  let { roster, over = false, userActions, onclose }: {
    roster: RoomRoster;
    /** Lies over the messages rather than beside them. */
    over?: boolean;
    userActions: UserLinkActions;
    onclose: () => void;
  } = $props();

  let filter = $state('');
  let pattern = $derived(filterPattern(filter));
  let shown = $derived.by(() => {
    const needle = filter.trim().toLocaleLowerCase();
    return needle ? roster.members.filter(member => member.username.toLocaleLowerCase().includes(needle)) : roster.members;
  });

  function shares(member: RoomMember): string {
    return `${formatCount(member.fileCount)} files in ${formatCount(member.directoryCount)} folders`;
  }
  function details(member: RoomMember): string {
    const speed = formatSpeed(member.averageSpeed);
    const files = `${formatCount(member.fileCount)} ${member.fileCount === 1 ? 'file' : 'files'}`;
    return speed ? `${speed} · ${files}` : files;
  }
</script>

<aside class="room-members" class:popover-panel={over} aria-label="Room members" data-testid="room-members"
  use:keyboardList={{ scope: 'room-members', revision: shown, field: 'room-members-filter', contained: true }}>
  <header class="room-members-heading">
    <strong>Members <small>{formatCount(roster.members.length)}</small></strong>
    <button type="button" class="button quiet icon-button" data-action="close-members" aria-label="Close members" title="Close"
      onclick={onclose}><Icon name="x"/></button>
  </header>
  <input class="field room-members-filter" id="room-members-filter" type="text" autocomplete="off" spellcheck="false" aria-label="Filter members"
    placeholder="Filter members…" bind:value={filter}/>
  {#if roster.error}<p class="mutation-status rejected room-members-note" role="alert">{roster.error.message}</p>{/if}
  {#if !roster.complete}<p class="room-members-note">The member list may be incomplete.</p>{/if}
  <div class="room-members-rows">
    {#each shown as member (member.username)}
      {@const presence = member.presence.toLowerCase()}
      <div class="room-member" data-username={member.username} data-keyboard-item={member.username}>
        <span class={`presence-dot ${presence}`} title={member.presence} aria-label={member.presence}></span>
        <UsernameLink username={member.username} highlight={pattern} actions={userActions}/>
        {#if member.isOwner}<span class="badge">Owner</span>{:else if member.isOperator}<span class="badge">Operator</span>{/if}
        <small title={shares(member)}>{details(member)}</small>
      </div>
    {:else}
      <p class="room-members-note">{roster.members.length ? 'No members match' : 'No members'}</p>
    {/each}
  </div>
</aside>

<style>
  .room-members { min-width: 0; min-height: 0; display: flex; flex-direction: column; border-left: 1px solid var(--border); }
  .room-members-heading { display: flex; align-items: center; justify-content: space-between; gap: 8px; padding: 8px 6px 4px 14px; }
  .room-members-heading strong { font-size: var(--font-sm); font-weight: 600; }
  .room-members-heading small { margin-left: 4px; color: var(--faint); font-weight: 500; }
  .room-members-heading .icon-button { width: 28px; height: 28px; --app-icon-size: 14px; }
  .room-members-filter { margin: 0 10px 6px; height: 30px; padding: 0 8px; border-radius: var(--radius-md); font-size: var(--font-sm); }
  .room-members-rows { min-height: 0; flex: 1; overflow-y: auto; overscroll-behavior: contain; padding: 0 6px 10px; }
  /* The name takes the room it needs first; the details shorten to what is left. */
  .room-member { min-width: 0; display: flex; align-items: center; gap: 8px; overflow: hidden;
    padding: 4px 8px; border-radius: var(--radius-md); font-size: var(--font-sm); }
  .room-member:hover { background: var(--surface-subtle); }
  .room-member .presence-dot, .room-member .badge { flex: none; }
  .room-member :global(.username-link-control) { flex: none; max-width: calc(100% - 16px); overflow: hidden; }
  .room-member :global(.username-link) { display: block; overflow: hidden; text-overflow: ellipsis; white-space: nowrap; }
  .room-member .badge { padding: 0 5px; border-radius: var(--radius-sm); color: var(--muted); font-size: var(--font-2xs); }
  .room-member small { flex: 1 1 0; min-width: 0; overflow: hidden; text-overflow: ellipsis; text-align: right; color: var(--faint); font-size: var(--font-xs);
    font-variant-numeric: tabular-nums; white-space: nowrap; }
  .room-members-note { margin: 0; padding: 4px 14px 8px; color: var(--faint); font-size: var(--font-xs); }
  .room-members-note.mutation-status { color: var(--danger); }
</style>
