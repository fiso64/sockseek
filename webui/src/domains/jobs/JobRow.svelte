<script lang="ts">
  import type { JobSummaryDto, TransferStateDto } from '../../api/types';
  import { formatCount } from '../../app/format';
  import Icon from '../../components/Icon.svelte';
  import RelativeTime from '../../components/RelativeTime.svelte';
  import { canDeleteSubmission } from './deletion';
  import { jobKindLabel, jobKindMark, jobName, jobTypeLine } from './kind';
  import { automaticJobCountStats, automaticJobProgressPercent, jobRowFact, searchJobStats } from './list-stats';
  import { jobOutcomeDetail, jobStatusLabel, jobStatusClass } from './status';

  let { job, root, transfer, resultState, progressPercent, deleting = false, separate = false, onopen, oncancel, ondelete }: {
    job: JobSummaryDto;
    /** The job's own live transfer; only single-file jobs have one. */
    transfer?: TransferStateDto;
    root?: JobSummaryDto;
    resultState?: 'loading' | 'unavailable';
    progressPercent?: number;
    deleting?: boolean;
    /** A card of its own rather than a line in a shared panel. */
    separate?: boolean;
    onopen: (job: JobSummaryDto) => void;
    oncancel?: (job: JobSummaryDto) => void;
    ondelete?: (job: JobSummaryDto) => void;
  } = $props();

  const identity = $derived(root ?? job);
  const title = $derived(jobName(identity) ?? `${jobKindLabel(job.display.kind)} #${identity.display.displayId ?? '?'}`);
  const mark = $derived(jobKindMark(job));
  // A result shown under its import is labelled as the import; otherwise the job speaks for itself.
  const typeLabel = $derived(jobTypeLine(identity.display.kind === 'Extract' ? identity : job));
  const search = $derived(job.display.kind === 'Search');
  // Retention removed the results; the row keeps what was found.
  const resultsRemoved = $derived(search && !resultState && job.discovery.resultsRemoved);
  const statusLabel = $derived(resultState === 'unavailable' ? 'Result unavailable'
    : resultState === 'loading' ? 'Loading result' : jobStatusLabel(job, transfer));
  // Searches keep their three aligned counts; a download shows one number, its
  // full breakdown being the hover text and the detail view.
  const searchStats = $derived(search ? searchJobStats(job) : []);
  const fact = $derived(search || resultState ? '' : jobRowFact(job));
  const factDetail = $derived(search || resultState ? undefined : automaticJobCountStats(job).join(' · ') || undefined);
  // Why it did not fully succeed leads the line under the title, coloured like the status.
  const reason = $derived(resultState ? '' : resultsRemoved ? 'Results removed' : jobOutcomeDetail(job));
  // Songs, albums and folder refreshes name the peer they come from; other kinds describe their source.
  const fromPeer = $derived(['Song', 'Album', 'RetrieveFolder'].includes(job.display.kind));
  const detail = $derived(search || job.display.kind === 'Extract' || !job.display.sourceDetail ? ''
    : fromPeer ? `from ${job.display.sourceDetail}` : job.display.sourceDetail);
  const statusClass = $derived(resultState ? 'pending' : jobStatusClass(job, transfer));
  const showStatus = $derived(!search || resultState !== undefined || statusLabel !== 'Complete');
  const percent = $derived.by(() => {
    if (resultState || job.lifecycle.lifecycleState === 'Terminal') return undefined;
    const value = progressPercent ?? automaticJobProgressPercent(job);
    return value != null && Number.isFinite(value) ? Math.max(0, Math.min(100, value)) : undefined;
  });
</script>

<div data-testid="job-row" data-job-kind={job.display.kind} data-keyboard-item={identity.jobId} tabindex="-1"
  class="search-history-row" class:panel={separate} class:inset={separate} class:automatic-history-row={!search}>
  <button type="button" data-testid="job-open" data-keyboard-focus class="search-history-open"
    class:automatic-history-open={!search} class:unmarked={!mark} onclick={() => onopen(job)}>
    {#if mark}<span class="file-type-mark job-kind-mark" data-kind={mark.tone} role="img" aria-label={typeLabel} title={typeLabel}>{mark.word}</span>{/if}
    <span class="search-history-copy">
      <span class="search-history-query">{title}</span>
      <!-- No whitespace between parts: the separators supply the spacing. -->
      <small class="job-row-detail">{#if identity.display.createdAtUtc}<span><RelativeTime timestamp={identity.display.createdAtUtc} lowercase /></span>{/if}{#if reason}<span class={`job-row-reason ${resultsRemoved ? 'failed' : statusClass}`} class:results-removed={resultsRemoved}>{reason}</span>{/if}{#if detail}<span>{detail}</span>{/if}</small>
    </span>
    {#if search}
      <span data-testid="job-stats" class="search-history-counts">
        {#each searchStats as stat}
          <span class:files-count={stat.label === 'file' || stat.label === 'files'} class:locked-count={stat.label === 'locked'} class:peers-count={stat.label === 'peer' || stat.label === 'peers'}><strong>{formatCount(stat.count)}</strong> {stat.label}</span>
        {/each}
      </span>
    {:else}
      <!-- While it runs, the number column carries the progress, so the row keeps its height. -->
      <span data-testid="job-stats" class="search-history-stats" class:quiet={['pending', 'complete'].includes(statusClass)}
        class:job-row-meter={percent !== undefined} title={factDetail}>
        {#if percent !== undefined}
          <span class="job-row-meter-label">{Math.round(percent)}%{#if fact}<span class="job-row-meter-fact">{fact}</span>{/if}</span>
          <span data-testid="job-progress" class="progress-track job-row-progress" role="progressbar" aria-label="Job progress"
            aria-valuenow={Math.round(percent)} aria-valuemin="0" aria-valuemax="100"><i style={`width:${percent}%`}></i></span>
        {:else}{fact}{/if}
      </span>
    {/if}
    <!-- Download statuses share one column; a search shows one only while it is not complete. -->
    {#if showStatus}
      <span class="job-row-status">
        {#if !search}<span class="status-label job-row-status-minimum" aria-hidden="true">Downloading</span>{/if}
        <span class={`status-label search-status-badge ${statusClass}`}>{statusLabel}</span>
      </span>
    {/if}
  </button>
  {#if !resultState && oncancel && job.lifecycle.canCancel}
    <button type="button" data-testid="job-cancel" class="button quiet danger search-history-remove" aria-label={`Cancel ${title}`} title="Cancel" onclick={() => oncancel?.(job)}><Icon name="x" /></button>
  {:else if !resultState && ondelete && canDeleteSubmission(identity)}
    <button type="button" data-testid="job-remove" class="button quiet danger search-history-remove" disabled={deleting} aria-label={`Delete ${title} submission from history`} title="Delete submission from history" onclick={() => ondelete?.(identity)}><Icon name="trash" /></button>
  {:else}
    <span class="automatic-history-action-space" aria-hidden="true"></span>
  {/if}
</div>
