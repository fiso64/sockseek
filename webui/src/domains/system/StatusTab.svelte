<script lang="ts">
  import ManualLink from '../../components/ManualLink.svelte';
  import HelpPopover from '../../components/HelpPopover.svelte';
  import SettingLink from '../../components/SettingLink.svelte';
  import type { Schema } from '../../api/types';
  import type { DaemonLiveClient, LiveConnectionStatus } from '../../api/live';
  import { DaemonHttpClient } from '../../api/http';
  import { browserSession } from '../../api/session.svelte';
  import { formatBytes, formatCount, humanizeStateValue, soulseekStatusLabel } from '../../app/format';
  import { appPath } from '../../app/paths';
  import Notice from '../../components/Notice.svelte';
  import LinkifiedText from '../../components/LinkifiedText.svelte';
  import ProfilePicture from '../../components/ProfilePicture.svelte';
  import Icon from '../../components/Icon.svelte';
  import { dismissedUpdate } from './update.svelte';
  import { changeSoulseekSession, soulseekSessionAction } from './actions.svelte';

  let { daemon, liveStatus, liveClient, onloadingchange }: {
    liveClient: DaemonLiveClient;
    daemon: Schema<'DaemonStateDto'> | null;
    liveStatus: LiveConnectionStatus;
    onloadingchange: (loading: boolean) => void;
  } = $props();
  const http = new DaemonHttpClient();
  let info = $state<Schema<'ServerInfoDto'> | null>(null);
  let status = $state<Schema<'ServerStatusDto'> | null>(null);
  let diagnostics = $state<Schema<'ServerDiagnosticsDto'> | null>(null);
  let error = $state<string | null>(null);
  let retry = $state(0);
  const connectionState = $derived(daemon?.soulseekClient.state);
  const sharing = $derived(daemon?.sharing);
  // What is wrong says more than that something is.
  const sharingStatus = $derived(!sharing ? '—'
    : [sharing.state === 'Degraded' && sharing.reason ? null : sharing.state, sharing.reason]
        .filter(value => value != null).map(humanizeStateValue).join(' · '));
  const uploads = $derived(daemon?.uploads);
  const persistence = $derived(diagnostics?.persistence);
  const searchIndex = $derived(diagnostics?.searchIndex);
  const indexDownload = $derived(daemon?.indexRelations?.download ?? daemon?.searchCompletions?.download);
  const connection = $derived(status?.connection);
  const client = $derived(daemon?.soulseekClient ?? status?.soulseekClient);
  const profile = $derived(status?.profile);
  // Where the daemon's resident memory comes from, largest concern first.
  const memory = $derived(diagnostics?.memory);
  const memoryParts = $derived(memory?.heapBytes == null ? [] : [
    { id: 'heap', label: 'Heap', bytes: Number(memory.heapBytes) },
    { id: 'runtime', label: 'Runtime', bytes: Number(memory.runtimeBytes ?? 0) },
    { id: 'files', label: 'Mapped files', bytes: Number(memory.mappedFileBytes ?? 0) },
  ]);
  // Status is operational context: the description fills the lines beside the
  // picture and the reader can expand it, rather than pushing the other cards away.
  let bodyElement = $state<HTMLDivElement | null>(null);
  let descriptionElement = $state<HTMLParagraphElement | null>(null);
  let descriptionExpanded = $state(false);
  let descriptionClamped = $state(false);
  let descriptionLines = $state<number | null>(4);
  // Expanded, the card grows with the text; the picture keeps the size it had.
  let expandedPictureSize = $state<number | null>(null);
  $effect(() => {
    const body = bodyElement;
    const element = descriptionElement;
    void profile?.description;
    if (!body || !element || descriptionExpanded) return;
    const measure = () => {
      const lineHeight = parseFloat(getComputedStyle(element).lineHeight);
      // Alone in its row, the card has no height to fill: show four lines.
      if (getComputedStyle(body).containerType !== 'size') {
        descriptionLines = 4;
        descriptionClamped = element.scrollHeight > 4 * lineHeight + 1;
        return;
      }
      const available = body.getBoundingClientRect().bottom - element.getBoundingClientRect().top;
      descriptionClamped = element.scrollHeight > available + 1;
      // "Show more" takes a line below the text (see .profile-more).
      descriptionLines = descriptionClamped ? Math.max(1, Math.floor((available - lineHeight - 14) / lineHeight)) : null;
    };
    measure();
    const observer = new ResizeObserver(measure);
    observer.observe(body);
    return () => observer.disconnect();
  });
  function toggleDescription(): void {
    expandedPictureSize = descriptionExpanded ? null : bodyElement?.firstElementChild?.getBoundingClientRect().height ?? null;
    descriptionExpanded = !descriptionExpanded;
  }

  $effect(() => onloadingchange(!status && !error));
  const update = $derived(daemon?.update && daemon.update.version !== dismissedUpdate.version ? daemon.update : null);

  // Live counters/status already arrive through App's stream. Fetch storage and
  // connection details on entry, reconnect or retry, without polling.
  $effect(() => {
    const state = liveStatus;
    retry;
    if (state !== 'connected' || !connectionState) return;
    const request = new AbortController();
    error = null;
    info = liveClient.serverInfo;
    const read = <T,>(path: string, show: (value: T) => void) => http.get<T>(path, request.signal)
      .then(value => { if (!request.signal.aborted) show(value); })
      .catch(cause => { if (!request.signal.aborted) error = cause instanceof Error ? cause.message : 'Status unavailable.'; });
    void read<Schema<'ServerStatusDto'>>('/server/status', value => status = value);
    void read<Schema<'ServerDiagnosticsDto'>>('/server/diagnostics', value => diagnostics = value);
    return () => request.abort();
  });

  const sessionAction = $derived(soulseekSessionAction(daemon, liveStatus));
  let sessionPending = $state(false);
  let sessionError = $state<string | null>(null);
  async function changeSession(action: 'login' | 'logout'): Promise<void> {
    sessionPending = true;
    sessionError = null;
    try { await changeSoulseekSession(action); }
    catch (cause) { sessionError = cause instanceof Error ? cause.message : 'Request failed.'; }
    finally { sessionPending = false; }
  }

  function date(value: string | null | undefined): string { return value ? new Date(value).toLocaleString() : '—'; }
</script>

{#if error}<Notice variant="unavailable">{error}<button class="button auth-button" onclick={() => retry++}>Retry</button></Notice>{/if}
{#if sessionError}<Notice variant="unavailable" ondismiss={() => sessionError = null}>{sessionError}</Notice>{/if}
{#if update}
  <div data-testid="update-notice"><Notice variant="info" ondismiss={() => dismissedUpdate.dismiss(update.version)}>Sockseek {update.version} is available. <a class="text-link" href={update.url} target="_blank" rel="noopener">Release notes</a></Notice></div>
{/if}
<div class="status-grid">
  <!-- Keep the card's place while status loads, like the other cards' placeholders. -->
  {#if !status || profile}
    <section class="panel dim summary-card status-card profile-card" aria-label="Your profile">
      {#if profile}<SettingLink section="user-description" class="button quiet icon-button profile-edit" label="Edit profile"><Icon name="pencil" /></SettingLink>{/if}
      <div class="profile-body" class:expanded={descriptionExpanded} bind:this={bodyElement}
        style:--profile-picture-size={expandedPictureSize ? `${expandedPictureSize}px` : undefined}>
        <ProfilePicture src={profile?.pictureUrl ? appPath(profile.pictureUrl) : null} username={client?.username}
          emptyLabel={profile ? 'No picture' : ''} />
        <div class="profile-copy">
          <strong>{client?.username ?? '—'}</strong>
          {#if profile?.description}
            <p class="user-profile-description" class:clamped={!descriptionExpanded} style:--lines={descriptionLines ?? 'none'}
              bind:this={descriptionElement}><LinkifiedText text={profile.description} /></p>
            {#if descriptionClamped}
              <button type="button" class="text-button profile-more" aria-expanded={descriptionExpanded}
                onclick={toggleDescription}>{descriptionExpanded ? 'Show less' : 'Show more'}</button>
            {/if}
          {/if}
        </div>
      </div>
    </section>
  {/if}
  <section class="panel dim summary-card status-card" aria-labelledby="soulseek-heading">
    <h2 id="soulseek-heading" class="summary-card-heading">Soulseek</h2>
    <dl>
      <div><dt>Connection</dt><dd class:healthy={liveStatus === 'connected' && client?.isReady}>{soulseekStatusLabel(client, liveStatus)}{#if sessionAction}{' · '}<button class="text-link" type="button" id="soulseek-session"
        disabled={sessionPending} onclick={() => void changeSession(sessionAction)}>{sessionAction === 'login' ? 'Log in' : 'Log out'}</button>{/if}</dd></div>
      <div><dt>Server</dt><dd>{connection?.serverAddress ? `${connection.serverAddress}:${connection.serverPort}` : '—'}</dd></div>
      <div><dt>Server address</dt><dd>{connection?.serverEndpoint ?? '—'}</dd></div>
      <div><dt>Incoming port <HelpPopover title="Incoming port" testId="incoming-port-help">Other Soulseek users connect to this port to download from you and to send you files. If it cannot be reached from the internet, transfers with peers who are also unreachable fail. <ManualLink topic="connectivity">Ports and connectivity</ManualLink></HelpPopover></dt><dd>{connection ? connection.listenPort ?? 'Disabled' : '—'}</dd></div>
    </dl>
  </section>
  <section class="panel dim summary-card status-card" aria-labelledby="sharing-heading">
    <h2 id="sharing-heading" class="summary-card-heading">Sharing</h2>
    <dl>
      <div><dt>Status</dt><dd class:warning={sharing?.state === 'Degraded'}>{sharingStatus}</dd></div>
      <div><dt>Shared files</dt><dd>{sharing ? formatCount(sharing.catalog.fileCount) : '—'}</dd></div>
      <div><dt>Folders</dt><dd>{sharing ? formatCount(sharing.catalog.directoryCount) : '—'}</dd></div>
      <div><dt>Total size</dt><dd>{sharing ? formatBytes(sharing.catalog.totalBytes) : '—'}</dd></div>
      <div><dt>Shared roots <HelpPopover title="Shared roots" testId="shared-roots-help"><span>The folders other users can browse and download from. <SettingLink setting="share">Edit</SettingLink></span> <ManualLink topic="sharing">Sharing</ManualLink></HelpPopover></dt><dd>{sharing ? sharing.aliases.join(', ') || 'None' : '—'}</dd></div>
      <div><dt>Published</dt><dd>{date(sharing?.catalog.publishedAtUtc)}</dd></div>
      {#if sharing?.lastScan}<div><dt>Last scan</dt><dd>{humanizeStateValue(sharing.lastScan.phase)}{sharing.lastScan.errorCount ? ` · ${formatCount(sharing.lastScan.errorCount)} errors` : ''}</dd></div>{/if}
    </dl>
  </section>
  <section class="panel dim summary-card status-card" aria-labelledby="uploads-heading">
    <h2 id="uploads-heading" class="summary-card-heading">Uploads</h2>
    <dl>
      <div><dt>Accepting uploads</dt><dd>{uploads ? uploads.acceptingUploads ? 'Yes' : 'No' : '—'}</dd></div>
      {#if uploads?.reason}<div><dt>Status</dt><dd>{humanizeStateValue(uploads.reason)}</dd></div>{/if}
      <div><dt>Slots in use</dt><dd>{uploads ? `${uploads.activeSlots} / ${uploads.slots}` : '—'}</dd></div>
      <div><dt>Queued files</dt><dd>{uploads ? formatCount(uploads.queuedFiles) : '—'}</dd></div>
      <div><dt>Queued size</dt><dd>{uploads ? formatBytes(uploads.queuedBytes) : '—'}</dd></div>
      <div><dt>Speed limit</dt><dd>{!uploads ? '—' : uploads.speedLimitKiBPerSecond ? `${formatCount(uploads.speedLimitKiBPerSecond)} KiB/s` : 'Unlimited'}</dd></div>
      <div><dt>Blocked users / addresses</dt><dd>{sharing ? `${sharing.uploadBlockedUsernameCount} / ${sharing.uploadBlockedIpAddressCount}` : '—'}</dd></div>
    </dl>
  </section>
  <section class="panel dim summary-card status-card" aria-labelledby="daemon-heading">
    <h2 id="daemon-heading" class="summary-card-heading">Daemon</h2>
    <dl>
      <div><dt>Version</dt><dd>{info?.version ?? '—'}{#if daemon?.update}{' · '}<a class="text-link" href={daemon.update.url} target="_blank" rel="noopener" data-testid="update-available">{daemon.update.version} available</a>{/if}</dd></div>
      <div><dt>Started</dt><dd>{date(info?.startedAtUtc)}</dd></div>
      <div><dt>Browser connection</dt><dd class:healthy={liveStatus === 'connected'}>{humanizeStateValue(liveStatus)}</dd></div>
      <div><dt>Authentication</dt><dd>{browserSession.data?.authenticationEnabled ? 'Enabled' : 'Disabled'}</dd></div>
      <div><dt>Configuration</dt><dd>{!daemon?.configuration ? '—' : daemon.configuration.reloadFailed ? 'Reload failed' : daemon?.configuration?.restartRequired ? 'Restart required' : daemon?.configuration?.watching ? 'Watching for changes' : 'Automatic reload disabled'}</dd></div>
      <div data-testid="daemon-memory"><dt>Memory</dt><dd>
        {#if memory}
          {formatBytes(memory.residentBytes)}<span class="memory-note">{memory.peakResidentBytes == null ? '' : ` · peak ${formatBytes(memory.peakResidentBytes)}`}{Number(memory.swappedBytes) > 0 ? ` · ${formatBytes(memory.swappedBytes)} swapped` : ''}</span>
          {#if memoryParts.length}
            <span class="memory-legend">{#each memoryParts as part (part.id)}<span>{part.label} {formatBytes(part.bytes)}</span>{/each}</span>
          {/if}
        {:else}—{/if}
      </dd></div>
    </dl>
  </section>
  <section class="panel dim summary-card status-card" aria-labelledby="storage-heading">
    <h2 id="storage-heading" class="summary-card-heading">History &amp; storage</h2>
    <dl>
      <div><dt>Status</dt><dd>{persistence ? humanizeStateValue(persistence.state) : '—'}</dd></div>
      <div><dt>Database size</dt><dd>{persistence?.databaseSizeBytes == null ? '—' : formatBytes(persistence.databaseSizeBytes)}</dd></div>
      <div><dt>Write-ahead log</dt><dd>{persistence?.walSizeBytes == null ? '—' : formatBytes(persistence.walSizeBytes)}</dd></div>
      <div><dt>Last saved</dt><dd>{date(persistence?.lastSuccessfulCommitAtUtc)}</dd></div>
      <div><dt>Last retention cleanup</dt><dd>{date(persistence?.lastRetentionAtUtc)}</dd></div>
      <div data-testid="search-index-status"><dt>Search index <HelpPopover title="Search index" testId="search-index-help"><span>What search suggestions and artist downloads read: albums, tracks and artists from MusicBrainz. The daemon checks for a newer one daily. <SettingLink setting="web-search-completions">Edit</SettingLink></span></HelpPopover></dt><dd>
        {#if !diagnostics}—{:else if searchIndex}
          {searchIndex.index === 'standard' ? 'Standard' : searchIndex.index === 'full' ? 'Full' : 'Full with relations'}<span class="memory-note"> · {formatBytes(searchIndex.diskBytes)}</span>
        {:else}Not installed{/if}
        {#if indexDownload}<span class="memory-legend" class:storage-error={Boolean(indexDownload.error)}>{indexDownload.error ? `Update failed: ${indexDownload.error}` : 'Updating…'}</span>{/if}
      </dd></div>
      {#if searchIndex}
        <div><dt>Index date</dt><dd>{searchIndex.release ?? '—'}{#if searchIndex.recentRelease}<span class="memory-note"> · additions to {searchIndex.recentRelease}</span>{/if}</dd></div>
      {/if}
    </dl>
    {#if persistence?.lastFailure}<p class="storage-error">Last storage error: {persistence.lastFailure}</p>{/if}
  </section>
  {#if daemon?.integrations?.length}
    <section class="panel dim summary-card status-card" aria-labelledby="integrations-heading">
      <h2 id="integrations-heading" class="summary-card-heading">Integrations</h2>
      <dl>
        {#each daemon.integrations as { name, problem } (name)}
          <div data-testid={`integration-${name.toLowerCase()}`}><dt>{name}</dt><dd class:healthy={!problem} class:warning={Boolean(problem)}>{problem ?? 'Connected'}</dd></div>
        {/each}
      </dl>
    </section>
  {/if}
</div>

<style>
  .status-grid { display: grid; grid-template-columns: repeat(2, minmax(0, 1fr)); gap: 12px; }
  dl { margin: 0; display: grid; gap: 12px; font-size: var(--font-md); line-height: 1.5; }
  dl > div { display: grid; grid-template-columns: minmax(100px, .85fr) minmax(0, 1.15fr); gap: 12px; }
  dt { color: var(--muted); }
  dd { margin: 0; overflow-wrap: anywhere; }
  .healthy { color: var(--success); }
  .warning { color: var(--warning); }
  .memory-note { color: var(--muted); }
  .memory-legend { display: flex; flex-wrap: wrap; gap: 0 12px; margin-top: 2px; color: var(--faint); font-size: var(--font-sm); }
  /* The card takes its row's height; a picture fills that height as a square beside the text. */
  .profile-card { position: relative; display: flex; flex-direction: column; }
  .profile-card > :global(.profile-edit) { position: absolute; top: 12px; right: 12px; width: 32px; height: 32px; padding: 0; }
  /* A size container takes its height from the row without adding to it, so the picture can match it. */
  .profile-body { --profile-picture-size: 100cqh; flex: 1; min-height: 112px; container-type: size; display: grid; grid-template-columns: auto minmax(0, 1fr); gap: 20px; align-items: start; }
  .profile-body.expanded { container-type: normal; }
  .profile-body > :global(.user-profile-picture-button), .profile-body :global(.user-profile-picture) { width: var(--profile-picture-size); height: var(--profile-picture-size); }
  .profile-copy { min-width: 0; }
  .profile-copy strong { display: block; padding-right: 32px; font-size: var(--font-xl); font-weight: 600; overflow-wrap: anywhere; }
  .profile-copy p { margin: 8px 0 0; color: var(--muted); font-size: var(--font-md); line-height: 1.5; }
  .clamped { display: -webkit-box; -webkit-box-orient: vertical; -webkit-line-clamp: var(--lines); line-clamp: var(--lines); overflow: hidden; }
  .profile-more { margin: 6px 0 0 -8px; font-size: var(--font-md); line-height: 1.5; }
  .storage-error { color: var(--danger); font-size: var(--font-md); overflow-wrap: anywhere; }
  @media (max-width: 800px) {
    .status-grid { grid-template-columns: minmax(0, 1fr); }
    /* Alone in its row, the card has no height to match: the picture keeps its own size. */
    .profile-body { --profile-picture-size: 112px; container-type: normal; min-height: 0; }
  }
  @media (max-width: 640px) {
    .profile-body { --profile-picture-size: 72px; gap: 12px; }
  }
</style>
