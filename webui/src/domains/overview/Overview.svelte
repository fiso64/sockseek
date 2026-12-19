<script lang="ts">
  import { contextMenu, copyEntry } from '../../lib/menu.svelte';
  import { onMount, untrack } from 'svelte';
  import type { TransferAnalyticsDto } from '../../api/types';
  import type { LiveActivitySummary } from '../../api/state.svelte';
  import type { LiveConnectionStatus } from '../../api/live';
  import type { UserLinkActions } from '../../app/navigation';
  import { daemonApi } from '../../api/client';
  import { formatBytes as formatKnownBytes, formatCount as formatKnownCount, formatCountWithNoun, humanizeStateValue } from '../../app/format';
  import UsernameLink from '../../components/UsernameLink.svelte';
  import LoadingIndicator from '../../components/LoadingIndicator.svelte';
  import { folderNameStart } from '../presentation/items';
  import { availableOverviewSummary, overviewChartLabels, overviewChartTickIndexes, overviewChartValueLabel, overviewChartValueTicks, overviewTransferRate, shareRatioDelta } from './presentation';

  const rangeIds = ['24h', '7d', '30d', '90d', '1y', 'all'] as const;
  type RangeId = (typeof rangeIds)[number];
  const rangeLabels: Record<RangeId, string> = { '24h': '24h', '7d': '7d', '30d': '30d', '90d': '90d', '1y': '1y', all: 'All' };
  const rangeContext: Record<RangeId, string> = {
    '24h': 'Last 24 hours', '7d': 'Last 7 days', '30d': 'Last 30 days',
    '90d': 'Last 90 days', '1y': 'Last 1 year', all: 'All history',
  };

  interface Props {
    liveStatus: LiveConnectionStatus;
    /** Null until the daemon state has loaded. */
    terminalTransferCommitRevision: number | null;
    activity: Readonly<LiveActivitySummary>;
    userActions: UserLinkActions;
  }

  let { liveStatus, terminalTransferCommitRevision, activity, userActions }: Props = $props();
  const chartId = $props.id();
  let range = $state<RangeId>('30d');
  let data = $state<TransferAnalyticsDto | null>(null);
  let loading = $state(true);
  let error = $state<Error | null>(null);
  let retryRevision = $state(0);
  let refreshRevision = $state(0);
  let fetchedRange: RangeId | null = null;
  let summary = $derived(availableOverviewSummary(data));
  let hadLiveConnection = false;
  let wasConnected = false;
  let seenTransferCommitRevision: number | null = null;

  onMount(() => {
    const timer = setInterval(() => refreshRevision++, 60_000);
    return () => clearInterval(timer);
  });

  $effect(() => {
    const connected = liveStatus === 'connected';
    if (connected && !wasConnected && (hadLiveConnection || untrack(() => error !== null))) {
      // A live reconnection may reveal completed accounting that was not in
      // the last retained read. Do not refetch merely because the socket drops.
      untrack(() => refreshRevision++);
    }
    if (connected) hadLiveConnection = true;
    wasConnected = connected;
  });

  // A finished transfer changes the figures. Learning the revision for the
  // first time does not: the request made on load already includes it.
  $effect(() => {
    const revision = terminalTransferCommitRevision;
    if (revision === null) return;
    if (seenTransferCommitRevision !== null && revision !== seenTransferCommitRevision) untrack(() => refreshRevision++);
    seenTransferCommitRevision = revision;
  });

  $effect(() => {
    const selected = range;
    void retryRevision;
    void refreshRevision;
    const request = new AbortController();
    if (fetchedRange !== selected) data = null;
    loading = true;
    error = null;
    void daemonApi.getTransferAnalytics(selected, request.signal).then((value) => {
      if (!request.signal.aborted && selected === range) {
        data = value;
        fetchedRange = selected;
      }
    }).catch((cause: unknown) => {
      if (!request.signal.aborted) {
        error = cause instanceof Error ? cause : new Error(String(cause));
      }
    }).finally(() => {
      if (!request.signal.aborted && selected === range) loading = false;
    });
    return () => request.abort();
  });

  let downloadBytes = $derived(data?.bandwidth.map((bucket) => Number(bucket.downloadBytes)) ?? []);
  let uploadBytes = $derived(data?.bandwidth.map((bucket) => Number(bucket.uploadBytes)) ?? []);
  // The busiest interval in either direction fills its half of the chart.
  let chartMax = $derived(Math.max(1, ...downloadBytes, ...uploadBytes));
  let hasDownloadHistory = $derived(downloadBytes.some((value) => value > 0) || Number(summary?.downloadedFiles ?? 0) > 0);
  let hasUploadHistory = $derived(uploadBytes.some((value) => value > 0) || Number(summary?.uploadedFiles ?? 0) > 0);
  let hasHistory = $derived(hasDownloadHistory || hasUploadHistory);
  let daemonReachable = $derived(liveStatus === 'connected');
  const connectionPending = $derived(liveStatus === 'connecting' || liveStatus === 'reconnecting');

  function formatBytes(value: number | null | undefined): string {
    return value == null ? '—' : formatKnownBytes(value);
  }

  function formatCount(value: number | null | undefined): string {
    return value == null ? '—' : formatKnownCount(value);
  }

  function formatFiles(value: number | null | undefined): string {
    return value == null ? '— files' : formatCountWithNoun(value, 'file');
  }

  // Uploads rise above the middle line and downloads fall below it. A
  // direction with nothing in the range gives its half to the other.
  let chartMiddle = $derived(!downloadBytes.some((value) => value > 0) ? 192 : !uploadBytes.some((value) => value > 0) ? 8 : 100);
  function chartY(value: number, direction: 'download' | 'upload'): number {
    const room = direction === 'upload' ? chartMiddle - 8 : 192 - chartMiddle;
    const offset = value / chartMax * room;
    return direction === 'upload' ? chartMiddle - offset : chartMiddle + offset;
  }

  /** A curve through every point that never crosses to the other direction's side of the middle line. */
  function chartPath(values: number[], direction: 'download' | 'upload', width = 760): string {
    const step = width / Math.max(1, values.length - 1);
    const points = values.map((value, index) => ({ x: index * step, y: chartY(value, direction) }));
    const first = points[0];
    if (!first) return '';
    const side = (y: number) => direction === 'upload' ? Math.min(y, chartMiddle) : Math.max(y, chartMiddle);
    const at = (index: number) => points[Math.max(0, Math.min(points.length - 1, index))]!;
    let path = `M ${first.x.toFixed(1)} ${first.y.toFixed(1)}`;
    for (let index = 1; index < points.length; index++) {
      // Catmull-Rom: each control point follows the line through the neighbours.
      const [before, from, to, after] = [at(index - 2), at(index - 1), at(index), at(index + 1)];
      const c1 = { x: from.x + (to.x - before.x) / 6, y: side(from.y + (to.y - before.y) / 6) };
      const c2 = { x: to.x - (after.x - from.x) / 6, y: side(to.y - (after.y - from.y) / 6) };
      path += ` C ${c1.x.toFixed(1)} ${c1.y.toFixed(1)}, ${c2.x.toFixed(1)} ${c2.y.toFixed(1)}, ${to.x.toFixed(1)} ${to.y.toFixed(1)}`;
    }
    return path;
  }

  let downloadPath = $derived(chartPath(downloadBytes, 'download'));
  let uploadPath = $derived(chartPath(uploadBytes, 'upload'));
  let labels = $derived(data ? overviewChartLabels(data.bandwidth, range, data.range.endUtc, Number(data.range.bucketSeconds)) : []);
  // Each time label sits at its bucket; a themed grid draws lines there and at round amounts.
  let labelPositions = $derived(overviewChartTickIndexes(downloadBytes.length).map((index) => index / Math.max(1, downloadBytes.length - 1)));
  let valueTicks = $derived(overviewChartValueTicks(chartMax).flatMap((value) => [
    ...(downloadBytes.some((bytes) => bytes > 0) ? [{ value, direction: 'download', y: chartY(value, 'download') }] : []),
    ...(uploadBytes.some((bytes) => bytes > 0) ? [{ value, direction: 'upload', y: chartY(value, 'upload') }] : []),
  ]));
  let chartGrid = $derived([
    ...labelPositions.slice(1, -1).map((x) => `M ${x * 760} 0 V 200`),
    ...valueTicks.map((tick) => `M 0 ${tick.y} H 760`),
  ].join(' '));
  let hoveredIndex = $state<number | null>(null);
  let tooltipWidth = $state(0);
  let hoveredBucket = $derived(hoveredIndex == null ? null : data?.bandwidth[hoveredIndex]);
  let hoveredX = $derived(hoveredIndex == null ? 0 : hoveredIndex / Math.max(1, (data?.bandwidth.length ?? 0) - 1));
  $effect(() => { data; hoveredIndex = null; });

  function hoverActivity(event: PointerEvent): void {
    const count = data?.bandwidth.length ?? 0;
    if (!count) return;
    const bounds = (event.currentTarget as SVGSVGElement).getBoundingClientRect();
    const fraction = Math.max(0, Math.min(1, (event.clientX - bounds.left) / bounds.width));
    hoveredIndex = Math.round(fraction * (count - 1));
  }

  const intervalDateFormat = new Intl.DateTimeFormat(undefined, { dateStyle: 'short', timeStyle: 'short' });

  function ratioDelta(): string {
    return shareRatioDelta(data);
  }

  function ratioContext(): string {
    if (!hasHistory) return '—';
    const peers = formatCountWithNoun(summary?.distinctPeers ?? 0, 'peer');
    const delta = range === 'all' ? '—' : ratioDelta();
    return delta === '—' ? peers : `${peers} · ${delta} vs previous range`;
  }

  /** A share of the largest value in a list, for its bar. */
  function barShare(value: number, max: number): string {
    return `${Math.max(2, value / Math.max(1, max) * 100)}%`;
  }

</script>

{#snippet peerCard(direction: 'download' | 'upload')}
  {@const rows = direction === 'download' ? data?.downloadPeers ?? [] : data?.uploadPeers ?? []}
  {@const title = direction === 'download' ? 'Downloaded from' : 'Uploaded to'}
  {@const largest = Math.max(0, ...rows.map((row) => Number(row.transferredBytes)))}
  <section class={`panel dim summary-card ${direction}`} aria-label={title} data-testid={`overview-${direction}-peers`}>
    <h2 class="summary-card-heading">{title}</h2>
    {#each rows as peer}
      <div class="overview-list-row peer-row">
        <span class="overview-peer-name"><UsernameLink username={peer.username} actions={userActions}/></span>
        <span class="overview-bar"><i style:width={barShare(Number(peer.transferredBytes), largest)}></i></span>
        <span>{formatBytes(peer.transferredBytes)}</span>
        <small>{formatFiles(peer.successfulFileCount)}</small>
      </div>
    {:else}
      <p class="overview-list-empty">{direction === 'download' ? 'No downloads' : 'No uploads'} in this range</p>
    {/each}
  </section>
{/snippet}

<section class="page overview-page">
  <header class="page-heading overview-heading">
    <h1>Overview</h1>
    <span class="page-summary">{rangeContext[range]}</span>
    <div class="overview-range-control" aria-label="Overview history range">
      <span class="page-loading">{#if loading}<LoadingIndicator compact label="Loading analytics" />{/if}</span>
      <div class="segmented-control range-buttons">
        {#each rangeIds as id}
          <button type="button" class:active={range === id} onclick={() => (range = id)}>{rangeLabels[id]}</button>
        {/each}
      </div>
    </div>
  </header>

  {#if error}
    <div class={`resource-state-notice ${liveStatus === 'offline' ? 'offline' : 'unavailable'}`} class:blocking={!data} role="alert">
      <span class="resource-state-dot"></span>
      <span class="resource-state-copy">
        <strong>{liveStatus === 'offline' ? 'Daemon unavailable' : 'Overview analytics unavailable'}</strong>
        <small>{liveStatus === 'offline' ? 'This can’t be loaded while the daemon is offline.' : error.message}</small>
      </span>
      {#if liveStatus !== 'offline'}
        <button class="button" type="button" onclick={() => retryRevision++}>Retry</button>
      {/if}
    </div>
  {/if}

  <div class="overview-balance">
    <div class="overview-total download" data-testid="overview-downloaded">
      <span>Downloaded</span>
      <strong>{formatBytes(summary?.downloadedBytes)}</strong>
      <small>{formatFiles(summary?.downloadedFiles)}</small>
    </div>
    <div class="overview-total ratio" data-testid="overview-ratio">
      <span>Share ratio</span>
      <strong>{summary?.shareRatio == null ? '—' : Number(summary.shareRatio).toFixed(2)}</strong>
      <small>{ratioContext()}</small>
    </div>
    <div class="overview-total upload" data-testid="overview-uploaded">
      <span>Uploaded</span>
      <strong>{formatBytes(summary?.uploadedBytes)}</strong>
      <small>{formatFiles(summary?.uploadedFiles)}</small>
    </div>
    <div class="overview-split" aria-hidden="true">
      {#if Number(summary?.downloadedBytes ?? 0) > 0}<i class="download" style:flex-grow={Number(summary?.downloadedBytes)}></i>{/if}
      {#if Number(summary?.uploadedBytes ?? 0) > 0}<i class="upload" style:flex-grow={Number(summary?.uploadedBytes)}></i>{/if}
    </div>
  </div>

  <section class="panel dim summary-card activity-panel" data-bucket-seconds={data?.range.bucketSeconds}>
    <div class="overview-panel-heading">
      <span class="chart-legend"><span><i class="upload"></i>Uploads</span><span><i class="download"></i>Downloads</span></span>
    </div>
    <div class="activity-chart">
      <div class="chart-canvas">
        <svg viewBox="0 0 760 200" preserveAspectRatio="none" role="img" aria-label={`Bytes transferred per interval for ${range}`} onpointermove={hoverActivity} onpointerleave={() => hoveredIndex = null}>
          <defs>
            <!-- Themes set how strongly each area fades from its line to the middle. -->
            <linearGradient id={`${chartId}-download`} class="chart-gradient download" x1="0" y1="1" x2="0" y2="0"><stop offset="0" /><stop offset="1" /></linearGradient>
            <linearGradient id={`${chartId}-upload`} class="chart-gradient upload" x1="0" y1="0" x2="0" y2="1"><stop offset="0" /><stop offset="1" /></linearGradient>
          </defs>
          {#if hasHistory}
            <path class="chart-grid" d={chartGrid} />
            <path class="chart-area download" fill={`url(#${chartId}-download)`} d={`${downloadPath} L 760 ${chartMiddle} L 0 ${chartMiddle} Z`}/>
            <path class="chart-area upload" fill={`url(#${chartId}-upload)`} d={`${uploadPath} L 760 ${chartMiddle} L 0 ${chartMiddle} Z`}/>
            <path class="chart-line download" d={downloadPath}/>
            <path class="chart-line upload" d={uploadPath}/>
          {/if}
          <line class="chart-axis" x1="0" x2="760" y1={chartMiddle} y2={chartMiddle} />
          {#if hoveredBucket}<line class="chart-hover-line" x1={hoveredX * 760} x2={hoveredX * 760} y1="0" y2="200" />{/if}
        </svg>
        {#if hasHistory}
          {#each valueTicks as tick}<span class={`chart-value-label ${tick.direction}`} style:top={`${tick.y}px`}>{overviewChartValueLabel(tick.value)}</span>{/each}
        {/if}
        {#if hoveredBucket}
          <span class="chart-hover-dot download" style:left={`${hoveredX * 100}%`} style:top={`${chartY(Number(hoveredBucket.downloadBytes), 'download')}px`}></span>
          <span class="chart-hover-dot upload" style:left={`${hoveredX * 100}%`} style:top={`${chartY(Number(hoveredBucket.uploadBytes), 'upload')}px`}></span>
        {/if}
        <div class="chart-x-labels">
          {#each labels as label, index}<span style:left={`${(labelPositions[index] ?? 0) * 100}%`}>{label}</span>{/each}
        </div>
        {#if hoveredBucket}
          <div class="popover-panel chart-tooltip" role="tooltip" bind:offsetWidth={tooltipWidth}
            style:left={`clamp(min(0px, calc(100% - ${tooltipWidth}px)), ${hoveredX * 100}% - ${tooltipWidth / 2}px, calc(100% - ${tooltipWidth}px))`}>
            <strong class="chart-tooltip-interval">
              <span>From <time datetime={hoveredBucket.startUtc}>{intervalDateFormat.format(new Date(hoveredBucket.startUtc))}</time></span>
              <span>To <time datetime={hoveredBucket.endUtc}>{intervalDateFormat.format(new Date(hoveredBucket.endUtc))}</time></span>
            </strong>
            <span class="upload">Uploaded <b>{formatBytes(hoveredBucket.uploadBytes)}</b></span>
            <span class="download">Downloaded <b>{formatBytes(hoveredBucket.downloadBytes)}</b></span>
          </div>
        {/if}
      </div>
    </div>
  </section>

  <!-- Every card keeps its place in every range: the two peer lists side by side, then the folders and Now. -->
  <div class="overview-lower-area">
    {@render peerCard('download')}
    {@render peerCard('upload')}
    <section class="panel dim summary-card" aria-label="Most uploaded folders" data-testid="overview-content">
      <!-- The columns are named once, beside the heading. -->
      <div class="content-heading">
        <h2 class="summary-card-heading">Most uploaded folders</h2>
        {#if data?.content?.length}<small>uploads</small><small>peers</small>{/if}
      </div>
      {#each data?.content ?? [] as item}
        {@const nameStart = folderNameStart(item.displayPath)}
        <div class="overview-list-row content-row" use:contextMenu={() => [copyEntry('Copy path', item.displayPath)]}>
          <span class="overview-folder-path" title={item.displayPath}><bdi dir="ltr">{item.displayPath.slice(0, nameStart)}<span class="overview-folder-name">{item.displayPath.slice(nameStart)}</span></bdi></span>
          <small>{formatKnownCount(item.downloadCount)}</small>
          <span>{formatKnownCount(item.distinctPeerCount)}</span>
        </div>
      {:else}
        <p class="overview-list-empty">No uploads in this range</p>
      {/each}
    </section>
    <section class="panel dim summary-card overview-now" aria-label="Now">
      <div class="overview-panel-heading">
        <h2 class="summary-card-heading">Now</h2>
        {#if !daemonReachable}
          <span class:offline={!connectionPending} class="badge health-badge">{connectionPending ? humanizeStateValue(liveStatus) : 'Offline'}</span>
        {/if}
      </div>
      <div class="overview-now-rates">
        <div>
          <strong class="rate-value download"><i aria-hidden="true">↓</i>{overviewTransferRate(activity.downloadRate)}</strong>
          <small data-testid="overview-active-downloads">{formatCount(activity.downloads)} downloading</small>
        </div>
        <div>
          <strong class="rate-value upload"><i aria-hidden="true">↑</i>{overviewTransferRate(activity.uploadRate)}</strong>
          <small data-testid="overview-active-uploads">{formatCount(activity.uploads)} uploading</small>
        </div>
        <div data-testid="overview-running-jobs">
          <strong class="rate-value">{formatCount(activity.runningJobCount)}{#if activity.pendingJobCount > 0}<span class="overview-pending-jobs">&nbsp;/ {formatCount(activity.pendingJobCount)}</span>{/if}</strong>
          <small>{activity.pendingJobCount > 0 ? 'jobs running / pending' : 'jobs'}</small>
        </div>
      </div>
    </section>
  </div>
</section>
