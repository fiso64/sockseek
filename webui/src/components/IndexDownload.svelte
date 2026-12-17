<script lang="ts">
  import { daemonApi } from '../api/client';
  import type { Schema } from '../api/types';
  import { formatBytes } from '../app/format';

  /** The download of the daemon's index, or of a part of it: its progress, or why it failed and a way to try again. */
  let { download, subject }: {
    download: Schema<'SearchIndexDownloadDto'>;
    /** What is downloaded, as the sentences name it: "search suggestions". */
    subject: string;
  } = $props();
</script>

{#if download.error}
  <p>Downloading {subject} failed: {download.error}</p>
  <button type="button" class="button" data-action="search-index-retry"
    onpointerdown={(event) => event.preventDefault()} onclick={() => { void daemonApi.retrySearchIndex().catch(() => {}); }}>Retry</button>
{:else}
  <p>{download.unpacking ? `Unpacking ${subject}…` : !download.totalBytes ? `Starting the download of ${subject}…` : `Downloading ${subject}: ${formatBytes(download.receivedBytes)} of ${formatBytes(download.totalBytes)}`}</p>
  <span class="progress-track search-index-progress" role="progressbar" aria-label={`Downloaded ${subject}`}
    aria-valuemin={0} aria-valuemax={download.totalBytes} aria-valuenow={download.receivedBytes}>
    <span style:width={`${download.totalBytes ? 100 * download.receivedBytes / download.totalBytes : 0}%`}></span>
  </span>
{/if}
