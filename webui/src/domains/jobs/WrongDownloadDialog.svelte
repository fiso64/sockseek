<script lang="ts">
  import Modal from '../../components/Modal.svelte';
  import { daemonApi } from '../../api/client';
  import type { Schema } from '../../api/types';

  let { jobId, title, wishlistItem = false, onclose, ondone, onedit }: {
    jobId: string;
    title: string;
    /** The download belongs to a wishlist item, which keeps the ban and is wanted again. */
    wishlistItem?: boolean;
    onclose: () => void;
    ondone: (response: Schema<'WrongDownloadResponseDto'>) => void;
    /** Opens the conditions of the item or job, to rule out other wrong matches. */
    onedit?: () => void;
  } = $props();
  let deleteFiles = $state(false);
  let busy = $state(false);
  let error = $state<Error | null>(null);

  async function searchAgain(): Promise<void> {
    busy = true;
    error = null;
    try { ondone(await daemonApi.markWrongDownload(jobId, deleteFiles)); }
    catch (cause) { error = cause instanceof Error ? cause : new Error(String(cause)); }
    finally { busy = false; }
  }
</script>

<Modal title="Wrong download" compact locked={busy} {onclose}>
  <div class="wrong-download" data-testid="wrong-download">
    <p><strong>{title}</strong> {wishlistItem ? 'goes back on the wishlist and is searched for and downloaded again.' : 'is searched for and downloaded again.'}</p>
    <p class="wrong-download-note">The peer it came from is banned for this {wishlistItem ? 'item' : 'download'}.
      {#if onedit}<button type="button" class="text-link" onclick={onedit}>{wishlistItem ? 'Edit this item’s filtering' : 'Run again with other options'}</button> to rule out other wrong matches.{/if}</p>
    <label class="config-check"><input type="checkbox" data-testid="wrong-download-delete" bind:checked={deleteFiles} /> Also delete the downloaded files</label>
    {#if error}<p class="mutation-status rejected" role="alert">{error.message}</p>{/if}
    <div class="wrong-download-actions">
      <button type="button" class="button action-button" disabled={busy} onclick={onclose}>Cancel</button>
      <button type="button" class="button primary action-button" data-testid="wrong-download-confirm" aria-keyshortcuts="Control+Enter" disabled={busy} onclick={() => void searchAgain()}>Download again</button>
    </div>
  </div>
</Modal>
