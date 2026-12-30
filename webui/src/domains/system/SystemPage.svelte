<script lang="ts">
  import { onDestroy } from 'svelte';
  import EmptyState from '../../components/EmptyState.svelte';
  import type { Schema } from '../../api/types';
  import type { DaemonLiveClient, LiveConnectionStatus } from '../../api/live';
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
  import { canRescanShares, rescanShares, scanningShares, shareScan } from './actions.svelte';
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
  const sharesSession: ShareBrowserSession = {};
  let statusLoading = $state(true);
  const scanning = $derived(scanningShares(daemon));
  const rescanLabel = $derived(scanning ? 'Scanning…' : 'Rescan shares');
  const completedScan = $derived(sharing?.lastScan?.scanId === shareScan.requestedId ? sharing.lastScan : null);
  // An outcome is reported once, not on every later visit.
  onDestroy(() => { shareScan.requestedId = null; shareScan.error = null; });

  async function rescan(): Promise<void> {
    try { await rescanShares(); }
    catch (cause) { shareScan.error = message(cause); }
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
  <header class="page-heading">
    <div class="page-heading-title">
      <h1>System</h1>
      <div class="page-heading-tabs">
        <PageTabs variant="segmented" id="system-tab" label="System sections" value={tab} onchange={ontabchange}
          items={[{ id: 'status', label: 'Status' }, { id: 'shares', label: 'Shares' }, { id: 'cleanup', label: 'Cleanup' }]} />
      </div>
    </div>
    <div class="page-heading-actions quiet-buttons">
      <span class="page-loading">{#if tab === 'status' && statusLoading}<LoadingIndicator compact label="Loading system status" />{/if}</span>
      <button class="button collapse-narrow" onclick={() => void rescan()} disabled={!canRescanShares(daemon, liveStatus)} aria-label={rescanLabel}
        title={sharing?.state === 'Disabled' ? 'Add shared folders under Settings first.' : rescanLabel}>
        <Icon name="refresh" spin={scanning} /><span>{rescanLabel}</span>
      </button>
      {#if browserSession.data?.authenticationEnabled}
        <button class="button collapse-narrow" type="button" title="Sign out" onclick={() => void signOut()} disabled={signOutPending}><Icon name="log-out" /><span>Sign out</span></button>
      {/if}
    </div>
  </header>
  <div role="tabpanel" id="system-tab-panel" aria-labelledby={`system-tab-${tab}`}>
  {#if signOutError}<Notice variant="unavailable" ondismiss={() => signOutError = null}>{signOutError}</Notice>{/if}
  <ConfigurationNotices {daemon} {workActive} />
  {#if shareScan.error}
    <Notice variant="unavailable" ondismiss={() => shareScan.error = null}>{shareScan.error}</Notice>
  {:else if sharing?.activeScan}
    <Notice variant="loading">
      <span>Scanning shares: {formatCountWithNoun(sharing.activeScan.filesDiscovered, 'file')} found.</span>
    </Notice>
  {:else if completedScan}
    <Notice variant={completedScan.phase === 'Failed' ? 'unavailable'
      : Number(completedScan.errorCount) > 0 || completedScan.phase === 'Cancelled' ? 'degraded' : ''}
      ondismiss={() => shareScan.requestedId = null}>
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
