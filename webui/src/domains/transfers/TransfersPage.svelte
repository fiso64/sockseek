<script lang="ts">
  import { tick, untrack } from 'svelte';
  import Icon from '../../components/Icon.svelte';
  import EmptyState from '../../components/EmptyState.svelte';
  import LoadingIndicator, { RENDER_SPINNER_DELAY_MS } from '../../components/LoadingIndicator.svelte';
  import { runTransferCommands } from './commands';
  import { downloadsViews, type DownloadsView, type UserLinkActions } from '../../app/navigation';
  import PageTabs from '../../components/PageTabs.svelte';
  import { formatCountWithNoun } from '../../app/format';
  import UsernameLink from '../../components/UsernameLink.svelte';
  import type { TransferStateDto, Schema } from '../../api/types';
  import { daemonApi } from '../../api/client';
  import FolderItemCard from '../../components/items/FolderItemCard.svelte';
  import TransferItemActionButton from '../../components/items/TransferItemActionButton.svelte';
  import TransferBulkActions, { type BulkCancelMode } from '../../components/TransferBulkActions.svelte';
  import LoadMoreButton from '../../components/LoadMoreButton.svelte';
  import MutationStatus, { type MutationState } from '../../components/MutationStatus.svelte';
  import { progressiveCount } from '../../lib/progressive.svelte';
  import ResultFilterControl from '../../components/ResultFilterControl.svelte';
  import { filterPattern } from '../../components/MatchedText.svelte';
  import { basename, isTerminalTransfer, nextSourceJob, type FolderItemFile } from '../presentation/items';
  import { contextMenu, type MenuEntries } from '../../lib/menu.svelte';
  import { userEntries } from '../users/user-menu';
  import { transferFileLines, transferFolderLines, transferSubfolderLines } from './transfer-menu';
  import { transferGroupKeyId } from './history';
  import { arrangeTransferGroups, presentTransferEntry, transferEntryActions, TransferProjection, isQueuedTransfer, type TransferEntryLayout, type TransferPeerLayout, type TransferTimelineEntry } from './model';

  interface Props {
    direction: 'download' | 'upload';
    readTransfer: (id: string) => TransferStateDto | undefined;
    items: readonly TransferStateDto[];
    coverage?: Schema<'TransferRetainedCoverageDto'> | null;
    summaries?: readonly Schema<'TransferGroupSummaryDto'>[];
    summaryCoverage?: Schema<'TransferRetainedCoverageDto'> | null;
    summaryError?: Error | null;
    nextCursor?: string | null;
    loading?: boolean;
    daemonOffline?: boolean;
    error?: Error | null;
    onloadmore: () => void;
    onchanged: () => Promise<void> | void;
    onretrysummaries: () => Promise<void> | void;
    ondownloadsview?: (view: DownloadsView) => void;
    /** Show more members of a folder that has more than the extent brought. */
    onexpandgroup: (username: string | null, groupRef: string, shown: number) => void;
    expandingGroups?: readonly string[];
    userActions: UserLinkActions;
    /** Hold the cards back for a frame so the page itself paints first. */
    deferred?: boolean;
    /** The direction's whole visible history, when the daemon has reported it. */
    totals?: Schema<'TransferScopeTotalsDto'> | null;
    /** The text filter asked for, and the one the shown transfers were read with. */
    filter?: string;
    appliedFilter?: string;
    onfilter: (text: string) => void;
  }

  let {
    direction,
    readTransfer,
    items,
    coverage = null,
    summaries = [],
    summaryCoverage = null,
    summaryError = null,
    nextCursor = null,
    loading = false,
    daemonOffline = false,
    error = null,
    onloadmore,
    onchanged,
    onretrysummaries,
    ondownloadsview,
    onexpandgroup,
    expandingGroups = [],
    userActions,
    deferred = false,
    totals = null,
    filter = '',
    appliedFilter = '',
    onfilter,
  }: Props = $props();
  const wireDirection = $derived(direction === 'download' ? 'Download' : 'Upload');

  let filterText = $state(untrack(() => filter));
  // The filter is a button until it is used, and again once it is left empty.
  let filterOpen = $state(untrack(() => Boolean(filter)));
  let filterControl = $state<ResultFilterControl>();
  async function openFilter(): Promise<void> {
    filterOpen = true;
    await tick();
    filterControl?.focus();
  }
  function closeEmptyFilter(event: FocusEvent): void {
    if (!filterText.trim() && !(event.currentTarget as HTMLElement).contains(event.relatedTarget as Node | null)) filterOpen = false;
  }
  function filterKey(event: KeyboardEvent): void {
    if (event.key !== 'Escape') return;
    event.preventDefault();
    filterText = '';
    filterOpen = false;
  }
  let highlight = $derived(filterPattern(appliedFilter));
  // Bulk and folder actions cover what the filter shows.
  let shown = $derived({ filterText: appliedFilter || undefined });
  $effect(() => {
    const text = filterText.trim();
    const timer = setTimeout(() => onfilter(text), text ? 300 : 0);
    return () => clearTimeout(timer);
  });

  let summary = $derived(totals?.retainedCoverage.state === 'Available'
    ? `${formatCountWithNoun(Number(totals.fileCount), direction)} · ${formatCountWithNoun(Number(totals.userCount), 'user')}` : '');
  let mutation = $state<MutationState>({ phase: 'idle' });
  let bulkCancelMode = $state<BulkCancelMode>('all');
  let retryingSummaries = $state(false);
  let collapsedPeers = $state<Set<string>>(new Set());
  // Reuse the last verified totals while their replacement is loading. An
  // explicit unavailable/error response still drops those totals and shows
  // the degraded state above.
  const projection = new TransferProjection();
  // Only authoritative timeline membership and summary changes arrange cards.
  // Each card below reads its own transfer IDs; byte progress cannot rebuild or
  // reorder the page, and unrelated global transfers are never dependencies.
  let groups = $derived(arrangeTransferGroups(deferred ? [] : items, direction,
    !summaryError && (summaryCoverage === null || summaryCoverage.state === 'Available') ? summaries : [], projection));
  // Cards are built a few file rows per frame, so a filter's results never hold up typing.
  // The groups not built yet are counted, so the page reserves their height
  // and the scrollbar shows the whole list from the start.
  const rendered = progressiveCount(() => items.length, 16, () => appliedFilter);
  const fileRows = (entries: (typeof groups)[number]['items']) => entries.reduce((count, entry) => count + entry.rows.length, 0);
  let shownGroups = $derived.by(() => {
    let budget = rendered.count;
    const shown: typeof groups = [];
    const pending = { groups: 0, cards: 0, rows: 0 };
    for (const group of groups) {
      const fitting = budget <= 0 ? 0 : group.items.findIndex(entry => (budget -= entry.rows.length) <= 0) + 1 || group.items.length;
      if (fitting) shown.push(fitting < group.items.length ? { ...group, items: group.items.slice(0, fitting) } : group);
      else pending.groups++;
      pending.cards += group.items.length - fitting;
      pending.rows += fileRows(group.items.slice(fitting));
    }
    return { shown, pending };
  });
  let canBulkCancel = $derived.by(() => {
    for (const group of groups) for (const entry of group.items)
      for (const transfer of transferEntryActions(entry, projection, readTransfer)) {
        if (!transfer.cancellable) continue;
        if (bulkCancelMode === 'all' || (bulkCancelMode === 'queued' ? isQueuedTransfer(transfer) : transfer.tone === 'active'))
          return true;
      }
    return false;
  });
  let canRemoveCompleted = $derived.by(() => {
    if (summaries.some(group => Number(group.succeededCount) + Number(group.failedCount)
      + Number(group.cancelledCount) + Number(group.interruptedCount) > 0)) return true;
    for (const group of groups) for (const entry of group.items)
      for (const transfer of transferEntryActions(entry, projection, readTransfer))
        if (isTerminalTransfer(transfer)) return true;
    return false;
  });

  function togglePeer(key: string): void {
    const next = new Set(collapsedPeers);
    if (next.has(key)) next.delete(key); else next.add(key);
    collapsedPeers = next;
  }

  async function retryDownload(request: () => Promise<Schema<'JobSummaryDto'>>): Promise<void> {
    mutation = { phase: 'pending', label: 'Queueing download…' };
    try {
      const job = await request();
      mutation = { phase: 'succeeded', label: `Retry queued as job #${job.display.displayId}` };
      await onchanged();
    } catch (cause) {
      mutation = { phase: 'rejected', label: 'Retry failed', detail: errorMessage(cause) };
    }
  }

  async function cancelIds(ids: string[], label: string): Promise<void> {
    if (!ids.length || mutation.phase === 'pending') return;
    mutation = { phase: 'pending', label };
    const { succeeded, failed, firstError } = await runTransferCommands(ids, (id) => daemonApi.cancelTransfer(id));
    mutation = {
      phase: failed === ids.length ? 'rejected' : 'succeeded',
      label: succeeded ? `${succeeded} transfer${succeeded === 1 ? '' : 's'} cancelled` : 'Cancellation rejected',
      detail: failed ? `${failed} could not be cancelled${firstError ? `: ${firstError}` : ''}` : undefined,
    };
    await onchanged();
  }

  async function removeIds(ids: string[], label: string): Promise<void> {
    if (!ids.length || mutation.phase === 'pending') return;
    mutation = { phase: 'pending', label };
    const { succeeded, failed, firstError } = await runTransferCommands(ids, (id) => daemonApi.removeTransfer(id));
    mutation = {
      phase: failed === ids.length ? 'rejected' : 'succeeded',
      label: succeeded ? `${succeeded} transfer${succeeded === 1 ? '' : 's'} removed` : 'Remove rejected',
      detail: failed ? `${failed} could not be removed${firstError ? `: ${firstError}` : ''}` : undefined,
    };
    await onchanged();
  }

  async function cancelBulk(): Promise<void> {
    if (mutation.phase === 'pending') return;
    mutation = { phase: 'pending', label: `Cancelling ${bulkCancelMode === 'all' ? `all ${direction}s` : bulkCancelMode === 'queued' ? 'queued transfers' : 'transfers in progress'}…` };
    try {
      const scope: Schema<'TransferCancellationScope'> = bulkCancelMode === 'active' ? 'InProgress' : bulkCancelMode === 'queued' ? 'Queued' : 'All';
      const receipt = await daemonApi.cancelTransfers(wireDirection, scope, shown);
      mutation = receiptStatus(receipt, 'cancelled');
      await onchanged();
    } catch (cause) {
      mutation = { phase: 'rejected', label: 'Bulk cancellation failed', detail: errorMessage(cause) };
    }
  }

  async function removeCompleted(): Promise<void> {
    if (mutation.phase === 'pending') return;
    mutation = { phase: 'pending', label: `Removing completed ${direction}s…` };
    try {
      const receipt = await daemonApi.removeTransfers(wireDirection, shown);
      mutation = receiptStatus(receipt, 'removed');
      await onchanged();
    } catch (cause) {
      mutation = { phase: 'rejected', label: 'Remove failed', detail: errorMessage(cause) };
    }
  }

  function receiptStatus(receipt: Schema<'TransferCommandReceiptDto'>, verb: string): MutationState {
    const succeeded = Number(receipt.succeededCount);
    const rejected = Number(receipt.rejectedCount) + Number(receipt.failedCount);
    return {
      phase: succeeded || Number(receipt.noOpCount)
        ? rejected ? 'partially-succeeded' : 'succeeded'
        : 'rejected',
      label: succeeded ? `${succeeded} transfer${succeeded === 1 ? '' : 's'} ${verb}` : `No transfers ${verb}`,
      detail: rejected ? `${rejected} rejected or failed` : undefined,
    };
  }

  async function tryNext(jobId: string, path: string): Promise<void> {
    if (mutation.phase === 'pending') return;
    mutation = { phase: 'pending', label: `Trying the next source for ${basename(path)}…` };
    try {
      await daemonApi.tryNextSource(jobId);
      mutation = { phase: 'succeeded', label: `Trying the next source for ${basename(path)}` };
      await onchanged();
    } catch (cause) {
      mutation = { phase: 'rejected', label: 'Could not try the next source', detail: errorMessage(cause) };
    }
  }

  // A folder's files share one source, so it is the whole album that goes to the next one.
  function albumWithNextSource(entry: TransferTimelineEntry): string | undefined {
    if (entry.transfer.cancellable) for (const file of entry.files) {
      const jobId = nextSourceJob(file.transfer, 'album');
      if (jobId) return jobId;
    }
  }

  function cancelEntry(entry: TransferTimelineEntry): void {
    if (entry.groupRef) void cancelFolder(entry, entry.groupRef);
    else void cancelIds(entry.transfer.cancellable ? entry.sourceTransferIds : [], `Cancelling ${basename(entry.path)}…`);
  }

  function removeEntry(entry: TransferTimelineEntry): void {
    if (entry.groupRef) void removeFolder(entry, entry.groupRef);
    else void removeIds(isTerminalTransfer(entry.transfer) ? entry.sourceTransferIds : [], `Removing ${basename(entry.path)}…`);
  }

  async function cancelFolder(entry: TransferTimelineEntry, groupRef: string): Promise<void> {
    if (mutation.phase === 'pending') return;
    mutation = { phase: 'pending', label: `Cancelling ${basename(entry.path)}…` };
    try {
      const receipt = await daemonApi.cancelTransfers(wireDirection, 'All', { username: entry.username, groupRef, ...shown });
      mutation = receiptStatus(receipt, 'cancelled');
      await onchanged();
    } catch (cause) {
      mutation = { phase: 'rejected', label: 'Folder cancellation failed', detail: errorMessage(cause) };
    }
  }

  async function removeFolder(entry: TransferTimelineEntry, groupRef: string): Promise<void> {
    if (mutation.phase === 'pending') return;
    mutation = { phase: 'pending', label: `Removing ${basename(entry.path)}…` };
    try {
      const receipt = await daemonApi.removeTransfers(wireDirection, { username: entry.username, groupRef, ...shown });
      mutation = receiptStatus(receipt, 'removed');
      await onchanged();
    } catch (cause) {
      mutation = { phase: 'rejected', label: 'Folder removal failed', detail: errorMessage(cause) };
    }
  }

  function cancelFile(file: FolderItemFile): void {
    if (file.transfer?.cancellable) void cancelIds([file.id], `Cancelling ${file.relativePath}…`);
  }

  function removeFile(file: FolderItemFile): void {
    if (isTerminalTransfer(file.transfer)) void removeIds([file.id], `Removing ${file.relativePath}…`);
  }

  // Context menus. The buttons on a row stay the quick way; these add what has no button.
  function retryMissingFiles(entry: TransferTimelineEntry, layout: TransferEntryLayout): (() => void) | undefined {
    const retryable = direction === 'download' && layout.rows[0]?.groupKind === 'Directory' && isTerminalTransfer(entry.transfer)
      && entry.transfer.tone !== 'complete' && Number(layout.summary?.folderRetry?.missingFiles) > 0;
    return retryable ? () => void retryDownload(() => daemonApi.retryDirectory(entry.groupRef!, layout.rows[0]?.transfer.record?.identity.jobId ?? undefined)) : undefined;
  }

  function entryMenu(entry: TransferTimelineEntry, retryMissing: (() => void) | undefined): MenuEntries {
    const disabled = mutation.phase === 'pending';
    const nextSource = albumWithNextSource(entry);
    return [
      retryMissing && { label: 'Retry missing files', disabled, onselect: retryMissing },
      '-',
      ...transferFolderLines(entry, { username: entry.username, userActions, peer: direction === 'download' }),
      '-',
      !!nextSource && { label: 'Try next source', testId: 'menu-try-next', disabled, onselect: () => void tryNext(nextSource, entry.path) },
      entry.transfer.cancellable ? { label: 'Cancel', danger: true, disabled, onselect: () => cancelEntry(entry) }
        : isTerminalTransfer(entry.transfer) && { label: 'Remove', danger: true, disabled, onselect: () => removeEntry(entry) },
    ];
  }

  function fileMenu(entry: TransferTimelineEntry, file: FolderItemFile): MenuEntries {
    const disabled = mutation.phase === 'pending';
    const record = file.transfer?.record;
    const nextSource = nextSourceJob(file.transfer, 'song');
    return [
      record?.status.canRetry && { label: 'Retry', disabled, onselect: () => void retryDownload(() => daemonApi.retryTransfer(record.transferId!)) },
      '-',
      ...transferFileLines(file, { username: entry.username, userActions, peer: direction === 'download' }),
      '-',
      !!nextSource && { label: 'Try next source', testId: 'menu-try-next', disabled, onselect: () => void tryNext(nextSource, file.relativePath) },
      file.transfer?.cancellable ? { label: 'Cancel', danger: true, disabled, onselect: () => cancelFile(file) }
        : isTerminalTransfer(file.transfer) && { label: 'Remove', danger: true, disabled, onselect: () => removeFile(file) },
    ];
  }

  async function peerCommand(username: string, label: string, verb: string, command: () => Promise<Schema<'TransferCommandReceiptDto'>>): Promise<void> {
    if (mutation.phase === 'pending') return;
    mutation = { phase: 'pending', label };
    try {
      mutation = receiptStatus(await command(), verb);
      await onchanged();
    } catch (cause) {
      mutation = { phase: 'rejected', label: `Could not change ${username}'s transfers`, detail: errorMessage(cause) };
    }
  }

  function peerMenu(group: TransferPeerLayout): MenuEntries {
    const disabled = mutation.phase === 'pending';
    const { username } = group;
    return [
      { label: collapsedPeers.has(group.key) ? 'Expand' : 'Collapse', onselect: () => togglePeer(group.key) },
      '-',
      ...(username ? userEntries(username, userActions) : []),
      '-',
      username != null && { label: 'Cancel all from this user', danger: true, disabled, onselect: () => void peerCommand(username, `Cancelling ${username}'s ${direction}s…`, 'cancelled',
        () => daemonApi.cancelTransfers(wireDirection, 'All', { username, ...shown })) },
      username != null && { label: 'Remove finished from this user', danger: true, disabled, onselect: () => void peerCommand(username, `Removing ${username}'s finished ${direction}s…`, 'removed',
        () => daemonApi.removeTransfers(wireDirection, { username, ...shown })) },
    ];
  }

  function errorMessage(cause: unknown): string {
    return cause instanceof Error ? cause.message : String(cause);
  }

  async function retrySummaries(): Promise<void> {
    if (retryingSummaries) return;
    retryingSummaries = true;
    try { await onretrysummaries(); }
    finally { retryingSummaries = false; }
  }
</script>

<section class={`page ${direction}s-page`}>
  <header class="page-heading transfers-heading quiet-buttons">
    <div class="page-heading-title">
      <h1>{direction === 'download' ? 'Downloads' : 'Uploads'}</h1>
      {#if direction === 'download' && ondownloadsview}
        <div class="page-heading-tabs">
          <PageTabs variant="segmented" id="downloads-view" label="Downloads" value="files" onchange={ondownloadsview} items={downloadsViews} />
        </div>
      {/if}
      {#if summary}<span class="page-summary" data-testid="page-summary">{summary}</span>{/if}
    </div>
    <div class="transfers-heading-actions">
    {#if filterOpen}
      <span class="transfers-filter" onfocusout={closeEmptyFilter}>
        <ResultFilterControl bind:this={filterControl} bind:value={filterText} id={`${direction}s-filter`} placeholder={`Filter ${direction}s…`} ariaLabel={`Filter ${direction}s`} onkeydown={filterKey} onclose={() => (filterOpen = false)} />
      </span>
    {:else}
      <button type="button" class="button action-button" data-testid="transfers-filter-open" data-filter-shortcut aria-label={`Filter ${direction}s`} onclick={() => void openFilter()}>
        <Icon name="search" />
        <span>Filter</span>
      </button>
    {/if}
    <TransferBulkActions
      mode={bulkCancelMode}
      canCancel={canBulkCancel}
      {canRemoveCompleted}
      busy={mutation.phase === 'pending'}
      onmodechange={(mode) => (bulkCancelMode = mode)}
      oncancel={() => void cancelBulk()}
      onremovecompleted={() => void removeCompleted()}
    />
    </div>
  </header>

  <div class="transfer-resource-state">
    {#if !loading && !error && coverage && coverage.state !== 'Available'}
      <div class="resource-state-notice unavailable" role="status"><span class="resource-state-dot"></span><span class="resource-state-copy"><strong>History {coverage?.state?.toLowerCase() ?? 'unavailable'}</strong><small>{coverage?.reason ?? 'Current transfers are still shown.'}</small></span></div>
    {/if}
    {#if error && groups.length}<div class="resource-state-notice unavailable" role="alert"><span class="resource-state-dot"></span><span class="resource-state-copy"><strong>Transfers unavailable</strong><small>{error.message}</small></span><button class="button" type="button" disabled={loading} onclick={() => void onchanged()}>Retry</button></div>{/if}
    {#if summaryError}<div class="resource-state-notice unavailable" role="status"><span class="resource-state-dot"></span><span class="resource-state-copy"><strong>Folder totals unavailable</strong><small>Totals cover loaded files only. {summaryError.message}</small></span><button class="button" type="button" disabled={retryingSummaries} onclick={() => void retrySummaries()}>Retry</button></div>{/if}
    <MutationStatus state={mutation} />
  </div>

  {#if deferred}
    <!-- The cards mount in the next frame. On a slow phone that takes a while. -->
    <LoadingIndicator label={`Loading ${direction}s`} blocking delayMs={RENDER_SPINNER_DELAY_MS} />
  {:else if (loading || !coverage && !error) && !groups.length}
    <LoadingIndicator label={`Loading ${direction}s`} blocking />
  {:else if error && !groups.length}
    <div class={`resource-state-notice ${daemonOffline ? 'offline' : 'unavailable'} blocking`} role="alert"><span class="resource-state-dot"></span><span class="resource-state-copy"><strong>{daemonOffline ? 'Daemon unavailable' : 'Transfers unavailable'}</strong><small>{daemonOffline ? direction === 'download' ? 'Downloads can’t be loaded while the daemon is offline.' : 'Uploads can’t be loaded while the daemon is offline.' : error.message}</small></span>{#if !daemonOffline}<button class="button" type="button" onclick={() => void onchanged()}>Retry</button>{/if}</div>
  {:else if !groups.length && !error && coverage?.state === 'Available'}
    <EmptyState title={appliedFilter ? `No ${direction}s match the filter` : `No ${direction}s`} />
  {:else if groups.length}
    <div class="transfer-peer-list" class:refreshing={filter !== appliedFilter} aria-busy={filter !== appliedFilter}>
      {#each shownGroups.shown as group (group.key)}
        <section class="result-peer-group peer-item-group skip-offscreen" style:--cards={group.items.length} style:--rows={fileRows(group.items)}>
          <div class="result-peer-header compact" use:contextMenu={() => peerMenu(group)}>
            <button type="button" class="peer-header-toggle" aria-label={`${collapsedPeers.has(group.key) ? 'Expand' : 'Collapse'} ${group.peer} transfers`} aria-expanded={!collapsedPeers.has(group.key)} onclick={() => togglePeer(group.key)}></button>
            <svg class:collapsed={collapsedPeers.has(group.key)} class="peer-chevron" viewBox="0 0 20 20" aria-hidden="true"><path d="M7 5l6 5-6 5" /></svg>
            <span class="peer-identity">{#if group.username}<UsernameLink {highlight} username={group.username} actions={userActions}/>{:else}{group.peer}{/if}</span>
            <span class="peer-metadata"><span class="peer-result-count">{group.transferCount} {group.transferCount === 1 ? direction : `${direction}s`}</span></span>
          </div>
          {#if !collapsedPeers.has(group.key)}
            <div class="result-peer-items">
              {#each group.items as layout (layout.id)}
                {@const entry = presentTransferEntry(layout, projection, readTransfer)}
                {@const expanding = entry.groupRef != null && expandingGroups.includes(transferGroupKeyId({ direction: wireDirection, username: entry.username, groupRef: entry.groupRef }))}
                <FolderItemCard {highlight} path={entry.path} sizeBytes={entry.sizeBytes} files={entry.files} totalFileCount={entry.totalsKnown ? entry.totalFileCount : null} filesComplete={entry.filesComplete} transfer={entry.transfer} onloadmorefiles={entry.groupRef && entry.totalsKnown && !entry.filesComplete ? () => onexpandgroup(entry.username, entry.groupRef!, entry.files.length) : undefined} loadingMoreFiles={expanding || summaryCoverage === null}
                  menu={() => entryMenu(entry, retryMissingFiles(entry, layout))} fileMenu={(file) => fileMenu(entry, file)}
                  folderMenu={(path) => transferSubfolderLines(path, { username: entry.username, userActions, peer: direction === 'download', files: entry.files })}
                  actionsDisabled={mutation.phase === 'pending'} onretryfile={(file) => void retryDownload(() => daemonApi.retryTransfer(file.transfer!.record!.transferId!))}>
                  {#snippet actions()}
                    {@const retryMissing = retryMissingFiles(entry, layout)}
                    {@const nextSource = albumWithNextSource(entry)}
                    {#if retryMissing}
                      <TransferItemActionButton kind="retry-folder" missingFiles={Number(layout.summary?.folderRetry?.missingFiles)}
                        disabled={mutation.phase === 'pending'} onclick={retryMissing} />
                    {/if}
                    {#if nextSource}<TransferItemActionButton kind="next" label={`Try next source for ${basename(entry.path)}`} disabled={mutation.phase === 'pending'} onclick={() => void tryNext(nextSource, entry.path)} />{/if}
                    {#if entry.transfer.cancellable}<TransferItemActionButton label={`Cancel ${basename(entry.path)}`} disabled={mutation.phase === 'pending'} onclick={() => cancelEntry(entry)} />
                    {:else if isTerminalTransfer(entry.transfer)}<TransferItemActionButton kind="remove" label={`Remove ${basename(entry.path)}`} disabled={mutation.phase === 'pending'} onclick={() => removeEntry(entry)} />{/if}
                  {/snippet}
                  {#snippet fileActions(file)}
                    {@const nextSource = nextSourceJob(file.transfer, 'song')}
                    {#if nextSource}<TransferItemActionButton kind="next" label={`Try next source for ${file.relativePath}`} disabled={mutation.phase === 'pending'} onclick={() => void tryNext(nextSource, file.relativePath)} />{/if}
                    {#if file.transfer?.cancellable}<TransferItemActionButton label={`Cancel ${file.relativePath}`} disabled={mutation.phase === 'pending'} onclick={() => cancelFile(file)} />
                    {:else if isTerminalTransfer(file.transfer)}<TransferItemActionButton kind="remove" label={`Remove ${file.relativePath}`} disabled={mutation.phase === 'pending'} onclick={() => removeFile(file)} />{/if}
                  {/snippet}
                </FolderItemCard>
              {/each}
            </div>
          {/if}
        </section>
      {/each}
    </div>
    {#if shownGroups.pending.cards}<div class="transfer-list-reserve" style:--groups={shownGroups.pending.groups} style:--cards={shownGroups.pending.cards} style:--rows={shownGroups.pending.rows} aria-hidden="true"></div>{/if}
    {#if nextCursor}<LoadMoreButton loading={loading} onclick={onloadmore} />{/if}
  {/if}
</section>
