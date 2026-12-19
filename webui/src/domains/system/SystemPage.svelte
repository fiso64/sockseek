<script lang="ts">
  import DocumentationLink from '../../components/DocumentationLink.svelte';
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
  import ApiTab from './ApiTab.svelte';
  import ManagementTab from './ManagementTab.svelte';
  import Modal from '../../components/Modal.svelte';
  import SettingsTab from './SettingsTab.svelte';
  import { desktop } from '../desktop/shell.svelte';
  import type { SystemTab } from './tabs';
  import { setupStep } from './setup';
  import { daemonRestart, restartDaemon } from './restart.svelte';
  import SettingLink, { type SettingTarget } from '../../components/SettingLink.svelte';

  let { daemon, liveStatus, liveClient, tab, ontabchange, settingsCategory = null, settingsFocus = null, onsettingscategorychange, workActive = false }: {
    daemon: Schema<'DaemonStateDto'> | null;
    // Whether searches or transfers are running, which a restart interrupts.
    workActive?: boolean;
    liveStatus: LiveConnectionStatus;
    liveClient: DaemonLiveClient;
    tab: SystemTab;
    ontabchange: (tab: SystemTab) => void;
    settingsCategory?: string | null;
    settingsFocus?: SettingTarget | null;
    onsettingscategorychange?: (slug: string) => void;
  } = $props();
  const sharing = $derived(daemon?.sharing);
  const configuration = $derived(daemon?.configuration);
  const http = new DaemonHttpClient();
  const sharesSession: ShareBrowserSession = {};
  let pending = $state(false);
  let restarting = $state(false);
  let restartBusy = $state(false);
  let restartError = $state<string | null>(null);
  let statusLoading = $state(true);
  let error = $state<string | null>(null);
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

  async function restart(): Promise<void> {
    restartBusy = true;
    try {
      await restartDaemon();
      restarting = false;
    } catch (cause) { restartError = message(cause); }
    finally { restartBusy = false; }
  }
  // Only a restart that would interrupt something asks first.
  function requestRestart(): void {
    restartError = null;
    if (workActive) restarting = true;
    else void restart().then(() => { if (restartError) error = restartError; });
  }

  async function logout(): Promise<void> {
    pending = true;
    try { await browserSession.logout(); }
    catch (cause) { error = message(cause); }
    finally { pending = false; }
  }
  function message(cause: unknown): string { return cause instanceof Error ? cause.message : 'Request failed.'; }
</script>

<section class="page system-page">
  <header class="page-heading settings-heading">
    <div class="page-heading-title">
      <h1>System</h1>
      <div class="page-heading-tabs">
        <PageTabs variant="segmented" id="system-tab" label="System sections" value={tab} onchange={ontabchange}
          items={[{ id: 'status', label: 'Status' }, { id: 'shares', label: 'Shares' }, { id: 'settings', label: 'Settings' }, { id: 'management', label: 'Management' }, { id: 'api', label: 'API' }]} />
      </div>
    </div>
    <div class="settings-actions">
      <span class="page-loading">{#if tab === 'status' && statusLoading}<LoadingIndicator compact label="Loading system status" />{/if}</span>
      <button class="button auth-button" onclick={() => void rescan()} disabled={scanDisabled}
        title={sharing?.state === 'Disabled' ? 'Add shared folders under Settings first.' : undefined}>
        <Icon name="refresh" spin={scanning} />{scanning ? 'Scanning…' : 'Rescan shares'}
      </button>
      {#if browserSession.data?.authenticationEnabled}
        <button class="button auth-button" onclick={() => void logout()} disabled={pending}><Icon name="log-out" />Sign out</button>
      {/if}
      <DocumentationLink />
      {#if desktop}<button class="button auth-button" id="quit" title="Quit Sockseek (Ctrl+Q)" onclick={() => void desktop!.quit()}><Icon name="power" />Quit</button>{/if}
    </div>
  </header>
  <div role="tabpanel" id="system-tab-panel" aria-labelledby={`system-tab-${tab}`}>
  {#if error}<Notice variant="unavailable" ondismiss={() => error = null}>{error}</Notice>{/if}
  {#if configuration?.reloadFailed}
    <Notice variant="unavailable">
      <span>{#if configuration.error}{configuration.errorLine ? `Line ${configuration.errorLine}: ` : ''}{configuration.error}{' '}{/if}{configuration.watching
        ? 'Configuration could not be reloaded. Check the daemon log and configuration file.'
        : 'Configuration watching stopped. Check the daemon log and restart to resume automatic reloading.'}</span>
    </Notice>
  {/if}
  <!-- Before the first login, the notice above every page asks for the account, then the restart. -->
  {#if configuration?.restartRequired && setupStep(daemon) === null}
    <Notice variant={daemonRestart.active ? 'loading' : 'degraded'}>
      <span class="notice-action"><span>{daemonRestart.active ? 'Restarting Sockseek…' : 'Some changes take effect after the daemon restarts.'}</span>
        {#if configuration.canRestart}<button class="button" id="restart-daemon" type="button" disabled={daemonRestart.active} onclick={requestRestart}>Restart now</button>{/if}</span>
    </Notice>
  {/if}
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
  {:else if tab === 'settings'}
    <SettingsTab revision={configuration?.revision ?? 0} restartPending={!!configuration?.restartRequired} category={settingsCategory} focus={settingsFocus} oncategorychange={onsettingscategorychange} />
  {:else if tab === 'management'}
    <ManagementTab />
  {:else}
    <ApiTab />
  {/if}
  </div>
</section>
{#if restarting}
  <Modal title="Restart the daemon" compact locked={restartBusy} onclose={() => restarting = false}>
    <div class="restart-confirm">
      <p>Searches and transfers in progress are interrupted and resume or requeue as after any restart. This page reconnects by itself.</p>
      {#if restartError}<p class="restart-error" role="alert">{restartError}</p>{/if}
      <button class="button primary" id="restart-daemon-confirm" type="button" disabled={restartBusy} onclick={() => void restart()}>Restart</button>
    </div>
  </Modal>
{/if}

<style>
  .restart-confirm { display: grid; gap: 12px; }
  .restart-confirm p { margin: 0; color: var(--muted); font-size: var(--font-md); line-height: 1.5; }
  .restart-confirm .restart-error { color: var(--danger); }
  .restart-confirm button { justify-self: end; }
  .settings-actions { display: flex; align-items: center; flex-wrap: wrap; gap: 8px; }
  .settings-actions > :global(.button) { display: inline-flex; align-items: center; gap: 6px; --app-icon-size: 16px; }
  @media (max-width: 640px) {
    .settings-actions { gap: 6px; }
    .settings-actions > :global(.button) { padding-inline: 6px; gap: 4px; }
  }
</style>
