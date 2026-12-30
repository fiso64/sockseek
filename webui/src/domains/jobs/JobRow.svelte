<script lang="ts">
  import type { Snippet } from 'svelte';
  import type { JobSummaryDto, TransferStateDto } from '../../api/types';
  import { formatCount } from '../../app/format';
  import Icon from '../../components/Icon.svelte';
  import RelativeTime from '../../components/RelativeTime.svelte';
  import { contextMenu, copyEntry, type MenuEntries } from '../../lib/menu.svelte';
  import { canDeleteSubmission } from './deletion';
  import { runAgainEntry, tryNextEntry } from './job-menu';
  import { jobKindLabel, jobKindMark, jobName, jobTypeLine } from './kind';
  import { automaticJobCountStats, jobRowFact, jobRowProgressPercent, searchJobStats } from './list-stats';
  import { jobOutcomeDetail, jobStatusLabel, jobStatusClass } from './status';

  /**
   * What a row shows in place of its job's own, when it stands for something that
   * runs jobs (a wishlist item) rather than for one job. Such a row may have no job yet.
   */
  export interface JobRowEntry {
    title: string;
    mark: { word: string; tone: string };
    /** Prefix of the row's test IDs, in place of "job". */
    testId: string;
    state?: string;
    /** The label to show, or null for none. Left out, the job's own status is shown. */
    status?: { label: string; tone: string } | null;
    /** Marked with a dot as not opened yet. */
    unseen?: boolean;
    /** Leave out why the job did not fully succeed. */
    hideOutcome?: boolean;
    /** A further remark on the line under the title. */
    note?: string;
    /** Whether clicking the row does anything when it has no job. */
    openable?: boolean;
    /** What clicking the row does, in place of opening its job. */
    open: () => void;
  }

  let { job, root, transfer, resultState, deleting = false, separate = false, entry, lead, actions, remove, menu, menuEnd, onopen, oncancel, ondelete }: {
    /** Null only for an entry that has not run yet. */
    job: JobSummaryDto | null;
    /** The job's own live transfer; only single-file jobs have one. */
    transfer?: TransferStateDto;
    root?: JobSummaryDto;
    resultState?: 'loading' | 'unavailable';
    deleting?: boolean;
    /** A card of its own rather than a line in a shared panel. */
    separate?: boolean;
    entry?: JobRowEntry;
    /** Starts the line under the title, in place of when the job was created. */
    lead?: Snippet;
    /** Further buttons before the cancel or remove button. */
    actions?: Snippet;
    /** The button shown when the job is not running, in place of deleting its submission. */
    remove?: Snippet;
    /** Further lines of the row's context menu, after Open. */
    menu?: () => MenuEntries;
    /** Its last lines, in place of deleting the submission. */
    menuEnd?: () => MenuEntries;
    onopen?: (job: JobSummaryDto) => void;
    oncancel?: (job: JobSummaryDto) => void;
    ondelete?: (job: JobSummaryDto) => void;
  } = $props();

  const identity = $derived(root ?? job);
  const testId = $derived(entry?.testId ?? 'job');
  const title = $derived(entry?.title ?? jobName(identity) ?? `${jobKindLabel(job?.display.kind)} #${identity?.display.displayId ?? '?'}`);
  const mark = $derived(entry?.mark ?? (job ? jobKindMark(job) : null));
  // A result shown under its import is labelled as the import; otherwise the job speaks for itself.
  const typeLabel = $derived(identity && job ? jobTypeLine(identity.display.kind === 'Extract' ? identity : job) : undefined);
  const search = $derived(job?.display.kind === 'Search');
  // Retention removed the results; the row keeps what was found.
  const resultsRemoved = $derived(search && !resultState && job?.discovery.resultsRemoved);
  const statusLabel = $derived(resultState === 'unavailable' ? 'Result unavailable'
    : resultState === 'loading' ? 'Loading result' : entry?.status ? entry.status.label : job ? jobStatusLabel(job, transfer) : '');
  // Searches keep their three aligned counts; a download shows one number, its
  // full breakdown being the hover text and the detail view.
  const searchStats = $derived(search && job ? searchJobStats(job) : []);
  const fact = $derived(search || resultState || !job ? '' : jobRowFact(job));
  const factDetail = $derived(search || resultState || !job ? undefined : automaticJobCountStats(job).map(count => count.text).join(' · ') || undefined);
  // Why it did not fully succeed leads the line under the title, coloured like the status.
  const reason = $derived(resultState || !job || entry?.hideOutcome ? '' : resultsRemoved ? 'Results removed' : jobOutcomeDetail(job));
  // Songs, albums and folder refreshes name the peer they come from; other kinds describe their source.
  const fromPeer = $derived(['Song', 'Album', 'RetrieveFolder'].includes(job?.display.kind ?? ''));
  const detail = $derived(!job || search || job.display.kind === 'Extract' || !job.display.sourceDetail ? ''
    : fromPeer ? `from ${job.display.sourceDetail}` : job.display.sourceDetail);
  const statusClass = $derived(resultState ? 'pending' : entry?.status ? entry.status.tone : job ? jobStatusClass(job, transfer) : '');
  // An entry says whether it has a label; a search shows one only while it is not complete.
  const showStatus = $derived(entry && entry.status !== undefined ? entry.status !== null
    : Boolean(job) && (!search || resultState !== undefined || statusLabel !== 'Complete'));
  const percent = $derived.by(() => {
    if (!job || resultState || job.lifecycle.lifecycleState === 'Terminal') return undefined;
    const value = jobRowProgressPercent(job, transfer);
    return value != null && Number.isFinite(value) ? Math.max(0, Math.min(100, value)) : undefined;
  });

  const openable = $derived(entry ? Boolean(job) || entry.openable !== false : Boolean(job && onopen));
  function open(): void {
    if (entry) entry.open(); else if (job) onopen?.(job);
  }
  function entries(): MenuEntries {
    const live = !resultState;
    return [
      openable && { label: 'Open', onselect: open },
      ...(menu?.() ?? []),
      job && live && !entry && onopen && runAgainEntry(job, onopen),
      '-',
      copyEntry('Copy title', title),
      '-',
      job && live && tryNextEntry(job),
      job && live && oncancel && job.lifecycle.canCancel && { label: 'Cancel', danger: true, onselect: () => oncancel(job) },
      ...(menuEnd?.() ?? []),
      !(job && live && oncancel && job.lifecycle.canCancel) && !remove && identity && live && ondelete && canDeleteSubmission(identity)
          && { label: 'Delete from history', danger: true, disabled: deleting, onselect: () => ondelete(identity) },
    ];
  }
</script>

{#snippet unseen(place: string)}
  <span class={`job-row-new ${place}`} role="img" aria-label="New" title="Not opened yet"></span>
{/snippet}

{#snippet ending()}
  {#if job && !resultState && oncancel && job.lifecycle.canCancel}
    <button type="button" data-testid={`${testId}-cancel`} class="button quiet danger icon-button small search-history-remove" aria-label={`Cancel ${title}`} title="Cancel" onclick={() => oncancel?.(job)}><Icon name="x" /></button>
  {:else if remove}
    {@render remove()}
  {:else if identity && !resultState && ondelete && canDeleteSubmission(identity)}
    <button type="button" data-testid={`${testId}-remove`} class="button quiet danger icon-button small search-history-remove" disabled={deleting} aria-label={`Delete ${title} submission from history`} title="Delete submission from history" onclick={() => ondelete?.(identity)}><Icon name="trash" /></button>
  {:else}
    <span class="automatic-history-action-space" aria-hidden="true"></span>
  {/if}
{/snippet}

<div data-testid={`${testId}-row`} data-job-kind={job?.display.kind} data-state={entry?.state} data-keyboard-item={identity?.jobId} tabindex="-1"
  class="search-history-row" class:panel={separate} class:inset={separate} class:automatic-history-row={!search} use:contextMenu={entries}>
  <button type="button" data-testid={`${testId}-open`} data-keyboard-focus class="search-history-open"
    class:automatic-history-open={!search} class:unmarked={!mark} aria-disabled={!job && entry?.openable === false} onclick={open}>
    {#if mark}<span class="file-type-mark job-kind-mark" data-kind={mark.tone} role="img" aria-label={typeLabel ?? mark.word} title={typeLabel}>{mark.word}</span>{/if}
    <span class="search-history-copy">
      <span class="search-history-query">{title}</span>
      <!-- No whitespace between parts: the separators supply the spacing. -->
      <small class="job-row-detail">{#if lead}{@render lead()}{:else if identity?.display.createdAtUtc}<span><RelativeTime timestamp={identity.display.createdAtUtc} lowercase /></span>{/if}{#if reason}<span class={`job-row-reason ${resultsRemoved ? 'failed' : statusClass}`} class:results-removed={resultsRemoved}>{reason}</span>{/if}{#if detail}<span>{detail}</span>{/if}{#if entry?.note}<span>{entry.note}</span>{/if}</small>
    </span>
    {#if search}
      <!-- The dot sits left of what it marks, as beside a label; the counts keep their columns. -->
      <span data-testid={`${testId}-stats`} class="search-history-counts">
        {#each searchStats as stat, index}
          <span class:files-count={stat.label === 'file' || stat.label === 'files'} class:locked-count={stat.label === 'locked'} class:peers-count={stat.label === 'peer' || stat.label === 'peers'}>{#if index === 0 && entry?.unseen && !showStatus}{@render unseen('before-counts')}{/if}<strong>{formatCount(stat.count)}</strong> {stat.label}</span>
        {/each}
      </span>
    {:else if job}
      <!-- While it runs, the number column carries the progress, so the row keeps its height. -->
      <span data-testid={`${testId}-stats`} class="search-history-stats"
        class:job-row-meter={percent !== undefined} title={factDetail}>
        {#if percent !== undefined}
          <span class="job-row-meter-label">{Math.round(percent)}%{#if fact}<span class="job-row-meter-fact">{fact}</span>{/if}</span>
          <span data-testid={`${testId}-progress`} class="progress-track job-row-progress" role="progressbar" aria-label="Job progress"
            aria-valuenow={Math.round(percent)} aria-valuemin="0" aria-valuemax="100"><i style={`width:${percent}%`}></i></span>
        {:else}{fact}{/if}
      </span>
    {/if}
    <!-- Download statuses share one column, as wide as the longest label, so the progress
         beside it stays put as the label changes. -->
    {#if showStatus}
      <span class="job-row-status">
        {#if !search}<span class="status-label job-row-status-minimum" aria-hidden="true">Downloading</span>{/if}
        <span class={`status-label search-status-badge ${statusClass}`}>{#if entry?.unseen}{@render unseen('before-label')}{/if}{statusLabel}</span>
      </span>
    {/if}
  </button>
  {#if actions}
    <span class="job-row-actions">{@render actions()}{@render ending()}</span>
  {:else}
    {@render ending()}
  {/if}
</div>
