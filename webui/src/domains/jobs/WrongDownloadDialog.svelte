<script lang="ts">
  import Modal from '../../components/Modal.svelte';
  import { daemonApi } from '../../api/client';
  import type { JobSummaryDto, Schema } from '../../api/types';
  import { editJob } from './edit-job';
  import type { NewJobStart, WishlistTarget } from './submission';

  let { job, title, item = null, onclose, ondone, oncompose }: {
    job: JobSummaryDto;
    title: string;
    /** The wishlist item the download belongs to, which follows what is chosen here. */
    item?: Schema<'JobWishlistItemDto'> | null;
    onclose: () => void;
    ondone: (response: Schema<'WrongDownloadResponseDto'>) => void;
    /** Opens the options, to rule out other wrong matches before it is downloaded again. */
    oncompose: (start: NewJobStart, wishlist?: WishlistTarget) => void;
  } = $props();
  // What is excluded already is only here to be cleared away.
  // svelte-ignore state_referenced_locally
  let again = $state(!item?.excluded);
  let deleteFiles = $state(false);
  let busy = $state(false);
  let error = $state<Error | null>(null);
  let outcome = $derived(again
    ? `It is searched for and downloaded again without the peer it came from.${item?.excluded ? ' The wishlist wants it again.' : ''}`
    : !item ? 'Nothing is searched for. If it came from a playlist, running the playlist again skips it.'
    : !item.parentItemId ? 'It is removed from the wishlist.'
    : item.excluded ? 'It stays excluded from the wishlist.' : 'It is excluded from the wishlist.');

  async function act(action: () => Promise<void>): Promise<void> {
    busy = true;
    error = null;
    try { await action(); }
    catch (cause) { error = cause instanceof Error ? cause : new Error(String(cause)); }
    finally { busy = false; }
  }
  const confirm = () => act(async () => ondone(await daemonApi.markWrongDownload(job.jobId, { deleteFiles, searchAgain: again })));
  const edit = () => act(async () => {
    const { start, wishlist } = await editJob(job, item, { deleteFiles });
    oncompose(start, wishlist);
  });
</script>

<Modal title="Wrong download" compact locked={busy} error={error?.message} {onclose}>
  <p><strong>{title}</strong></p>
  <div class="segmented-control new-job-segmented" role="group" aria-label="What to do">
    <button type="button" data-testid="wrong-download-again" class:active={again} aria-pressed={again} onclick={() => (again = true)}>Download again</button>
    <button type="button" data-testid="wrong-download-stop" class:active={!again} aria-pressed={!again} onclick={() => (again = false)}>Don't download again</button>
  </div>
  <p>{outcome}</p>
  <label class="config-check"><input type="checkbox" data-testid="wrong-download-delete" bind:checked={deleteFiles} /> Also delete the downloaded files</label>
  {#snippet actions()}
    <button type="button" class="button" disabled={busy} onclick={onclose}>Cancel</button>
    {#if again}<button type="button" class="button" data-testid="wrong-download-edit" disabled={busy} onclick={() => void edit()}>Edit options first…</button>{/if}
    <button type="button" class="button primary" data-testid="wrong-download-confirm" aria-keyshortcuts="Control+Enter" disabled={busy} onclick={() => void confirm()}>{again ? 'Download again' : 'Confirm'}</button>
  {/snippet}
</Modal>
