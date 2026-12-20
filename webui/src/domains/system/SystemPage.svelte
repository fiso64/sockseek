<script lang="ts">
  import EmptyState from '../../components/EmptyState.svelte';
  import type { Schema } from '../../api/types';
  import type { DaemonLiveClient, LiveConnectionStatus } from '../../api/live';
  import { DaemonHttpClient } from '../../api/http';
  import { browserSession } from '../../api/session.svelte';
  import { formatCountWithNoun } from '../../app/format';
  import Icon from '../../components/Icon.svelte';
  import Notice from '../../components/Notice.svelte';
  import LoadingIndicator from '../../components/LoadingIndicator.svelte';
  import ShareBrowser from '../users/ShareBrowserView.svelte';
  import type { ShareBrowserSession } from '../users/session';
  import { localShareSource } from '../users/share-source';
  import StatusTab from './StatusTab.svelte';
  import PageTabs from '../../components/PageTabs.svelte';
  import CleanupTab from './CleanupTab.svelte';
  import ConfigurationNotices from './ConfigurationNotices.svelte';
  import type { SystemTab } from './tabs';
  import SettingLink from '../../components/SettingLink.svelte';

  let { daemon, liveStatus, liveClient, tab, ontabchange, workActive }: {
    daemon: Schema<'DaemonStateDto'> | null;
    workActive: boolean;
    liveStatus: LiveConnectionStatus;
    liveClient: DaemonLiveClient;
    tab: SystemTab;
    ontabchange: (tab: SystemTab) => void;
  } = $props();
  const sharing = $derived(daemon?.sharing);
  const http = new DaemonHttpClient();
  const sharesSession: ShareBrowserSession = {};
  let statusLoading = $state(true);
  let scanPending = $state(false);
  let scanError = $state<string | null>(null);
  let requestedScanId = $state<string | null>(null);
  const scanning = $derived(scanPending || !!sharing?.activeScan);
  const scanDisabled = $derived(scanning || !sharing || sharing.state === 'Disabled' || liveStatus !== 'connected');
  const completedScan = $derived(sharing?.lastScan?.scanId === requestedScanId ? sharing.lastScan : null);

  async function rescan(): Promise<void> {
    if (scanDisabled) return;
    scanPending = true;
    scanError = null;
    requestedScanId = null;
    try {
      const result = await http.post<Schema<'StartShareScanResponseDto'>>('/sharing/scans');
      requestedScanId = result.scan.scanId;
    } catch (cause) { scanError = message(cause); }
    finally { scanPending = false; }
  }

  let signOutPending = $state(false);
  let signOutError = $state<string | null>(null);
  async function signOut(): Promise<void> {
    signOutPending = true;
    signOutError = null;
    try { await browserSession.logout(); }
    catch (cause) { signOutError = message(cause); }
    finally { signOutPending = false; }
  }

  function message(cause: unknown): string { return cause instanceof Error ? cause.message : 'Request failed.'; }
</script>

<section class="page system-page">
  <header class="page-heading settings-heading">
    <div class="page-heading-title">
      <h1>System</h1>
      <div class="page-heading-tabs">
        <PageTabs variant="segmented" id="system-tab" label="System sections" value={tab} onchange={ontabchange}
          items={[{ id: 'status', label: 'Status' }, { id: 'shares', label: 'Shares' }, { id: 'cleanup', label: 'Cleanup' }]} />
      </div>
    </div>
    <div class="page-heading-actions">
      <span class="page-loading">{#if tab === 'status' && statusLoading}<LoadingIndicator compact label="Loading system status" />{/if}</span>
      <button class="button auth-button" onclick={() => void rescan()} disabled={scanDisabled}
        title={sharing?.state === 'Disabled' ? 'Add shared folders under Settings first.' : undefined}>
        <Icon name="refresh" spin={scanning} />{scanning ? 'Scanning…' : 'Rescan shares'}
      </button>
      {#if browserSession.data?.authenticationEnabled}
        <button class="button auth-button" type="button" onclick={() => void signOut()} disabled={signOutPending}><Icon name="log-out" />Sign out</button>
      {/if}
    </div>
  </header>
  <div role="tabpanel" id="system-tab-panel" aria-labelledby={`system-tab-${tab}`}>
  {#if signOutError}<Notice variant="unavailable" ondismiss={() => signOutError = null}>{signOutError}</Notice>{/if}
  <ConfigurationNotices {daemon} {workActive} />
  {#if scanError}
    <Notice variant="unavailable" ondismiss={() => scanError = null}>{scanError}</Notice>
  {:else if sharing?.activeScan}
    <Notice variant="loading">
      <span>Scanning shares: {formatCountWithNoun(sharing.activeScan.filesDiscovered, 'file')} found.</span>
    </Notice>
  {:else if completedScan}
    <Notice variant={completedScan.phase === 'Failed' ? 'unavailable'
      : Number(completedScan.errorCount) > 0 || completedScan.phase === 'Cancelled' ? 'degraded' : ''}
      ondismiss={() => requestedScanId = null}>
      <span>{completedScan.phase === 'Failed' ? 'Share scan failed. Check the daemon log.'
        : completedScan.phase === 'Cancelled' ? 'Share scan cancelled.'
        : `Share scan complete: ${formatCountWithNoun(completedScan.filesDiscovered, 'file')}${Number(completedScan.errorCount) > 0 ? `, ${formatCountWithNoun(completedScan.errorCount, 'error')} (see daemon log)` : ''}.`}</span>
    </Notice>
  {/if}
  {#if tab === 'status'}
    <StatusTab {daemon} {liveStatus} {liveClient} onloadingchange={(loading) => statusLoading = loading} />
  {:else if tab === 'shares'}
    {#if sharing?.catalog.generationId}
      <ShareBrowser source={localShareSource(sharing.catalog.generationId, sharing.catalog.totalBytes, () => daemon?.soulseekClient.username ?? null)} session={sharesSession} />
    {:else if !sharing}
      <LoadingIndicator />
    {:else}
      <EmptyState title={sharing.state === 'Disabled' ? 'Sharing disabled' : 'No shares published yet'}
        detail={sharing.state === 'Disabled' ? undefined : 'Scan your shares to build one.'}>
        {#if sharing.state === 'Disabled'}<SettingLink setting="share">Add shared folders</SettingLink> to start sharing.{/if}
      </EmptyState>
    {/if}
  {:else}
    <CleanupTab />
  {/if}
  </div>
</section>
