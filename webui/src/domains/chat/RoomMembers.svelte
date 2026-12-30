<script lang="ts">
  import type { UserLinkActions } from '../../app/navigation';
  import { formatCount, formatSpeed } from '../../app/format';
  import { filterPattern } from '../../components/MatchedText.svelte';
  import PanelHeader from '../../components/PanelHeader.svelte';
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
    const speed = formatSpeed(member.uploadSpeed);
    const files = `${formatCount(member.fileCount)} ${member.fileCount === 1 ? 'file' : 'files'}`;
    return speed ? `${speed} · ${files}` : files;
  }
</script>

<aside class="room-members" class:popover-panel={over} aria-label="Room members" data-testid="room-members"
  use:keyboardList={{ scope: 'room-members', revision: shown, field: 'room-members-filter', contained: true }}>
  <PanelHeader title="Members" closeLabel="Close members" {onclose}>
    {#snippet heading()}Members <small>{formatCount(roster.members.length)}</small>{/snippet}
    <input class="field small" id="room-members-filter" type="text" autocomplete="off" spellcheck="false" aria-label="Filter members"
      placeholder="Filter members…" bind:value={filter}/>
  </PanelHeader>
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
  .room-members-rows { min-height: 0; flex: 1; overflow-y: auto; overscroll-behavior: contain; padding: 8px 8px 12px; }
  /* The name takes the room it needs first; the details shorten to what is left. */
  .room-member { min-width: 0; display: flex; align-items: center; gap: 8px; overflow: hidden;
    padding: 4px 8px; border-radius: var(--radius-md); font-size: var(--font-sm); }
  .room-member:hover { background: var(--surface-subtle); }
  .room-member .presence-dot, .room-member .badge { flex: none; }
  .room-member :global(.username-link-control) { flex: none; max-width: calc(100% - 16px); overflow: hidden; }
  .room-member :global(.username-link) { display: block; overflow: hidden; text-overflow: ellipsis; white-space: nowrap; }
  .room-member small { flex: 1 1 0; min-width: 0; overflow: hidden; text-overflow: ellipsis; text-align: right; color: var(--faint); font-size: var(--font-xs);
    font-variant-numeric: tabular-nums; white-space: nowrap; }
  .room-members-note { margin: 0; padding: 8px 16px 0; color: var(--faint); font-size: var(--font-xs); }
  .room-members-note.mutation-status { color: var(--danger); }
</style>
