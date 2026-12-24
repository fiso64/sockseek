<script lang="ts">
  import { onMount, untrack } from 'svelte';
  import Modal from '../../components/Modal.svelte';
  import SplitButton from '../../components/SplitButton.svelte';
  import { actionApi, daemonApi } from '../../api/client';
  import type { JobSummaryDto, Schema } from '../../api/types';
  import { editJob } from './edit-job';
  import { jobOutput } from './status';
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
  let deleteFiles = $state(false);
  let busy = $state(false);
  let error = $state<Error | null>(null);
  // What is excluded already is only here to be cleared away, so that is what the dialog accepts.
  let excluded = $derived(Boolean(item?.excluded));
  // Only an item added by itself keeps the options; for any other download they are for this once.
  let editsItem = $derived(Boolean(item && !item.parentItemId));
  // A skipped job stands for an earlier download. Only the server's record says who that came from and what
  // it left: a list's index or a music folder does not. Null until that is known.
  let recorded = $state(untrack(() => job.lifecycle.terminalOutcome === 'Skipped') ? null : true);

  onMount(async () => {
    if (recorded === null) recorded = await actionApi.getJob(job.jobId)
      .then(detail => jobOutput(detail.payload)?.existingFileSource === 'DownloadRecord', () => false);
  });

  async function act(action: () => Promise<void>): Promise<void> {
    busy = true;
    error = null;
    try { await action(); }
    catch (cause) { error = cause instanceof Error ? cause : new Error(String(cause)); }
    finally { busy = false; }
  }
  const mark = (searchAgain: boolean) => act(async () => ondone(await daemonApi.markWrongDownload(job.jobId, { deleteFiles, searchAgain })));
  const edit = () => act(async () => {
    const { start, wishlist } = await editJob(job, item, { deleteFiles });
    oncompose(start, wishlist);
  });
</script>

{#if recorded !== null}
  <Modal title="Wrong download" compact locked={busy} error={error?.message} {onclose}>
    <p><strong>{title}</strong></p>
    <p>{recorded ? 'Downloading it again searches without the peer it came from' : 'The server has no record of this download, so downloading it again can find the same files'}{excluded ? ', and includes it in the wishlist again' : ''}.{#if !item}{' '}Otherwise, a playlist it came from will skip it.{/if}</p>
    {#if recorded}<label class="config-check"><input type="checkbox" data-testid="wrong-download-delete" bind:checked={deleteFiles} /> Delete the downloaded files</label>{/if}
    {#snippet actions()}
      {#if excluded}{@render again()}{@render stop()}{:else}{@render stop()}{@render again()}{/if}
    {/snippet}
  </Modal>
{/if}

{#snippet stop()}
  <button type="button" class="button" class:primary={excluded} data-testid="wrong-download-stop" disabled={busy}
    aria-keyshortcuts={excluded ? 'Control+Enter' : undefined} onclick={() => void mark(false)}>
    {!item ? "Don't download again" : excluded ? 'Keep excluded' : item.parentItemId ? 'Exclude from wishlist' : 'Remove from wishlist'}</button>
{/snippet}

{#snippet again()}
  <SplitButton label="Download again" look={excluded ? '' : 'primary'} accepts={!excluded} testId="wrong-download-again" disabled={busy}
    menuLabel="More ways to download again" onclick={() => void mark(true)}
    items={[{ id: 'options', label: editsItem ? 'Edit options first…' : 'Download again with options…', onselect: () => void edit() }]} />
{/snippet}
