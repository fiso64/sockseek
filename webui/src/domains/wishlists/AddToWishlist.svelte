<script lang="ts">
  import MenuButton from '../../components/MenuButton.svelte';
  import { daemonApi } from '../../api/client';
  import type { Schema } from '../../api/types';

  /** Puts a searched-for song or album on one of the wishlists, chosen from a menu. */
  let { item, disabled = false, onerror }: {
    /** What to add, read when a wishlist is chosen. */
    item: () => Schema<'WishlistItemRequestDto'>;
    disabled?: boolean;
    onerror: (error: Error | null) => void;
  } = $props();
  let wishlists = $state.raw<Schema<'WishlistDto'>[] | null>(null);
  // The wishlist the item went to, named on the button until the menu is opened again.
  let added = $state<string | null>(null);

  let loadFailed = $state(false);

  // Runs on every opening, so reopening the menu retries a failed load.
  function load(): void {
    added = null;
    loadFailed = false;
    onerror(null);
    daemonApi.getWishlists().then(next => (wishlists = next), cause => { loadFailed = true; onerror(failed(cause)); });
  }

  async function add(wishlist: Schema<'WishlistDto'>, close: () => void): Promise<void> {
    close();
    try {
      // The search being looked at is the item's first check.
      await daemonApi.addWishlistItem(wishlist.wishlistId, item(), { search: false });
      added = wishlist.settings.name;
    } catch (cause) { onerror(failed(cause)); }
  }

  const failed = (cause: unknown) => cause instanceof Error ? cause : new Error(String(cause));
</script>

<MenuButton label={added ? `Added to ${added}` : 'Add to a wishlist'} text={added ? 'Added' : 'Wishlist'} icon={added ? 'check' : 'bookmark'} class="button action-button collapse-narrow"
  menuClass="add-to-wishlist-menu" testId="add-to-wishlist" {disabled} onopen={load}>
  {#snippet children(close)}
    {#if !wishlists}
      <span class="menu-note" data-testid="add-to-wishlist-note">{loadFailed ? 'Could not load wishlists. Reopen to try again.' : 'Loading wishlists…'}</span>
    {:else}
      {#each wishlists as wishlist (wishlist.wishlistId)}
        <button type="button" role="menuitem" class="menu-item" data-testid="add-to-wishlist-choice" onclick={() => void add(wishlist, close)}>{wishlist.settings.name}</button>
      {:else}
        <span class="menu-note">No wishlists yet. Create one under Wishlists.</span>
      {/each}
    {/if}
  {/snippet}
</MenuButton>
