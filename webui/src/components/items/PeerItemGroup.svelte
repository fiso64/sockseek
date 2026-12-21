<script lang="ts">
  import type { Snippet } from 'svelte';
  import type { Schema } from '../../api/types';
  import type { UserLinkActions } from '../../app/navigation';
  import UsernameLink from '../UsernameLink.svelte';
  import PeerStats from './PeerStats.svelte';

  interface Props {
    highlight?: RegExp;
    username: string;
    peer: Schema<'PeerInfoDto'>;
    itemNoun?: string;
    itemNounPlural?: string;
    userActions: UserLinkActions;
    children?: Snippet;
    /** Only the header's text, invisible, so a peer not yet rendered already sizes the shared columns. */
    sizer?: boolean;
    /** The cards and their file rows, to estimate the height of the cards while they are off screen. */
    cardCount?: number;
    fileCount?: number;
  }

  let {
    highlight,
    username,
    peer,
    itemNoun = 'result',
    itemNounPlural = `${itemNoun}s`,
    userActions,
    children,
    sizer = false,
    cardCount = 1,
    fileCount = 1,
  }: Props = $props();

  let collapsed = $state(false);
  let hasPeerStats = $derived(
    peer.hasFreeUploadSlot != null || peer.uploadSpeed != null || peer.queueLength != null,
  );
</script>

{#if sizer}
  <div class:compact={!hasPeerStats} class="result-peer-header">
    <span class="peer-identity"><span class="username-link">{username}</span></span>
    {#if hasPeerStats}<PeerStats {peer} />{/if}
  </div>
{:else}
<section class="result-peer-group peer-item-group">
  <div class:compact={!hasPeerStats} class="result-peer-header">
    <button
      type="button"
      class="peer-header-toggle"
      aria-label={`${collapsed ? 'Expand' : 'Collapse'} ${username} ${itemNounPlural}`}
      aria-expanded={!collapsed}
      onclick={() => { collapsed = !collapsed; }}
    ></button>
    <svg class:collapsed class="peer-chevron" viewBox="0 0 20 20" aria-hidden="true"><path d="M7 5l6 5-6 5" /></svg>
    <span class="peer-identity">
      <UsernameLink {highlight} {username} actions={userActions} />
    </span>
    {#if hasPeerStats}
    <span class="peer-metadata" aria-label={`${username} result metadata`}>
      <PeerStats {peer} />
    </span>
    {/if}
  </div>

  {#if !collapsed}
    <div class="result-peer-items skip-offscreen" style:--cards={cardCount} style:--files={fileCount}>
      {@render children?.()}
    </div>
  {/if}
</section>
{/if}
