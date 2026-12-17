<script lang="ts">
  import type { Snippet } from 'svelte';
  import { appPath } from '../../app/paths';
  import ShareBrowser from './ShareBrowserView.svelte';
  import { peerShareSource } from './share-source';
  import { userPresence } from './presence.svelte';
  import LoadingIndicator from '../../components/LoadingIndicator.svelte';
  import { onDestroy, untrack } from 'svelte';
  import type { UserBrowseDto, UserProfileDto } from '../../api/types';
  import type { DaemonLiveClient, LiveConnectionStatus } from '../../api/live';
  import { daemonApi } from '../../api/client';
  import { formatBytes, formatCount, formatSpeed } from '../../app/format';
  import Icon from '../../components/Icon.svelte';
  import UsernameLink from '../../components/UsernameLink.svelte';
  import PageTabs from '../../components/PageTabs.svelte';
  import RelativeTime from '../../components/RelativeTime.svelte';
  import LinkifiedText from '../../components/LinkifiedText.svelte';
  import { copySoulseekLink, formatSoulseekLink } from './soulseek-link';
  import ProfilePicture from '../../components/ProfilePicture.svelte';

  import { rememberReusedBrowse, reusedBrowseId, type UserBrowserSession, type UserBrowseView } from './session';
  import type { UserLinkActions } from '../../app/navigation';

  interface Props {
    session: UserBrowserSession;
    view: UserBrowseView;
    liveStatus: LiveConnectionStatus;
    documentVisible: boolean;
    configurationRevision?: number;
    liveClient: DaemonLiveClient;
    onviewchange: (view: UserBrowseView) => void;
    onmessageuser: (username: string) => void;
    onopenjob: (jobId: string) => void;
    userActions: UserLinkActions;
    /** The shares filter left the folder or file its address links to. */
    onleavelink?: () => void;
    /** The field that opens another user, beside the view tabs. */
    lookup?: Snippet;
  }

  let { session, view, liveStatus, documentVisible, configurationRevision, liveClient, onviewchange, onmessageuser, onopenjob, userActions, onleavelink, lookup }: Props = $props();
  // App keys this component by session. A new user starts a fresh lifetime;
  // ordinary navigation restores the saved view without keeping its DOM alive.
  const username = untrack(() => session.username);
  const saved = untrack(() => session.snapshot);
  let profile = $state<UserProfileDto | null>(saved?.profile ?? null);
  let profileLoading = $state(false);
  let profileError = $state<Error | null>(null);
  let profileRequest: AbortController | null = null;
  // Cached profiles return at once; only a request evidently waiting on the
  // peer shows its user's name and statistics early.
  let profileWaiting = $state(false);
  let browse = $state<UserBrowseDto | null>(saved?.browse ?? null);
  let displayedBrowse = $state<UserBrowseDto | null>(saved?.browse?.state === 'Complete' ? saved.browse : null);
  let browseStarting = $state(false);
  // The daemon answered an opened user with shares it fetched earlier.
  let reusedBrowse = $state(saved?.reusedBrowse ?? false);
  let browseError = $state<Error | null>(null);
  let lifetime = new AbortController();
  let browseTimer: ReturnType<typeof setTimeout> | null = null;
  let browsePollAttempts = 0;
  let wasOffline = false;
  let browseStreamFailed = false;
  const activeBrowseId = $derived(view === 'shares' && browse
    && (browse.state === 'Queued' || browse.state === 'Running') ? browse.browseId : null);
  const browsePending = $derived(browseStarting || (!browseError && (browse?.state === 'Queued' || browse?.state === 'Running')));
  // A cached or completed browse is returned complete by its start request.
  const cancellable = $derived(view === 'user' ? profileLoading
    : !browseError && (browse?.state === 'Queued' || browse?.state === 'Running'));

  // The server's statistics are shown while a slow peer is still being asked for the rest.
  const profilePending = $derived(profile?.info.state === 'Pending');
  const messageLabel = $derived(profile?.privateMessagesBlocked ? 'Messages blocked' : 'Message');
  let pictureUrl = $derived(profile?.picture?.url ? appPath(profile.picture.url) : null);

  $effect(() => {
    const currentView = view;
    untrack(() => {
      if (currentView === 'user' && !profile && !profileLoading) void loadProfile(username);
    });
  });

  $effect(() => {
    const currentView = view;
    untrack(() => {
      if (currentView === 'shares' && (!browse || browse.username !== username)) void acquireBrowse(username);
    });
  });

  $effect(() => {
    if (liveStatus === 'offline') {
      wasOffline = true;
      return;
    }
    if (liveStatus !== 'connected' || !wasOffline) return;
    wasOffline = false;
    if (view === 'user' && profileError && !profile && !profileLoading) void loadProfile(username);
    if (view === 'shares' && browseError) {
      if (!browse) void acquireBrowse(username);
      else if (browse.state === 'Queued' || browse.state === 'Running') {
        browseError = null;
        void advanceBrowse();
      }
    }
  });

  $effect(() => {
    const browseId = activeBrowseId;
    const connected = liveStatus === 'connected';
    if (!browseId || !connected) {
      untrack(() => { void advanceBrowse(); });
      return;
    }
    let active = true;
    let unsubscribe: (() => Promise<void>) | null = null;
    browseStreamFailed = false;
    untrack(() => { void advanceBrowse(); });
    const failed = () => {
      if (!active) return;
      active = false;
      browseStreamFailed = true;
      void unsubscribe?.();
      void advanceBrowse();
    };
    void liveClient.subscribeUserBrowse(browseId, value => {
      if (!active || lifetime.signal.aborted) return;
      updateBrowse(value);
      browseError = null;
      void advanceBrowse();
    }, failed).then(release => {
      if (!active) void release();
      else unsubscribe = release;
    }).catch(failed);
    return () => { active = false; void unsubscribe?.(); };
  });

  onDestroy(() => {
    lifetime.abort();
    if (browseTimer) clearTimeout(browseTimer);
    session.snapshot = { profile: profilePending ? null : profile, browse: displayedBrowse ?? browse, reusedBrowse };
  });

  const presence = userPresence(() => view === 'user' ? username : null, () => liveClient, () => liveStatus);
  // Only an explicit offline result can fill in a failed status lookup. Cached
  // profile details must not override live presence or a lost connection.
  const displayedPresence = $derived(
    (presence.state === 'Unavailable' || presence.state === 'Unknown')
      && (profile?.info.reason === 'offline' || profile?.statistics.reason === 'offline')
      ? 'offline' : presence.state.toLowerCase());
  // Info and picture come in one reply, so an unreachable peer is one problem, not two.
  const peerUnreachable = $derived(profile?.info.reason === 'peer-unreachable');
  const unavailableSections = $derived(profile ? [
    { label: 'Info', ...profile.info },
    { label: 'Statistics', ...profile.statistics },
    { label: 'Picture', ...profile.pictureSection },
  ].filter(section => section.state !== 'Available' && section.state !== 'Pending'
    && section.reason !== 'offline' && section.reason !== 'peer-unreachable') : []);

  // A refresh loads the user anew; cancelling it brings the replaced profile back.
  let replacedProfile: UserProfileDto | null = null;

  async function loadProfile(value: string, refresh = false): Promise<void> {
    profileRequest?.abort();
    if (refresh && profile) {
      replacedProfile = profile;
      profile = null;
    }
    const request = new AbortController();
    profileRequest = request;
    const signal = AbortSignal.any([lifetime.signal, request.signal]);
    profileLoading = true;
    profileError = null;
    const waiting = setTimeout(() => {
      if (signal.aborted) return;
      profileWaiting = true;
      if (!profile) void loadPartialProfile(value, signal);
    }, 400);
    try {
      const result = await daemonApi.getUserProfile(value, refresh, signal);
      if (!signal.aborted) {
        profile = result;
        replacedProfile = null;
      }
    }
    catch (cause) {
      if (!signal.aborted) {
        profile = null;
        replacedProfile = null;
        profileError = asError(cause);
      }
    }
    finally {
      clearTimeout(waiting);
      if (!signal.aborted) {
        profileLoading = false;
        profileWaiting = false;
      }
    }
  }

  async function loadPartialProfile(value: string, signal: AbortSignal): Promise<void> {
    try {
      const partial = await daemonApi.getUserProfile(value, false, signal, true);
      if (!signal.aborted && profileLoading && !profile) profile = partial;
    } catch { /* The complete request reports the failure. */ }
  }

  async function cancelPeerRequest(): Promise<void> {
    if (view === 'user') {
      if (!profileRequest || lifetime.signal.aborted) return;
      profileRequest.abort();
      profileRequest = null;
      profileLoading = false;
      profileWaiting = false;
      profile = replacedProfile;
      replacedProfile = null;
      // A cancelled refresh restores the profile; an empty page needs its Retry.
      if (!profile) profileError = new Error('Profile request cancelled.');
      return;
    }
    if (!browse) return;
    const signal = lifetime.signal;
    try {
      const result = await daemonApi.cancelUserBrowse(browse.browseId);
      if (signal.aborted) return;
      updateBrowse(result);
      await advanceBrowse();
    } catch (cause) {
      if (!signal.aborted) browseError = asError(cause);
    }
  }

  async function acquireBrowse(value: string, refresh = false): Promise<void> {
    if (browsePending) return;
    if (browse?.username === value && (browse.state === 'Running' || browse.state === 'Queued' || browse.state === 'Complete') && !refresh) return;
    browseStarting = true;
    browseError = null;
    const signal = lifetime.signal;
    try {
      const result = await daemonApi.startUserBrowse(value, refresh, signal);
      if (signal.aborted) return;
      reusedBrowse = !refresh && result.state === 'Complete'
        && (session.opened || reusedBrowseId() === result.browseId);
      rememberReusedBrowse(reusedBrowse ? result.browseId : null);
      updateBrowse(result);
      browsePollAttempts = 0;
      await advanceBrowse();
    } catch (cause) {
      if (!signal.aborted) browseError = asError(cause);
    } finally {
      if (!signal.aborted) browseStarting = false;
    }
  }

  function updateBrowse(value: UserBrowseDto): void {
    browse = value;
    if (value.state === 'Complete') displayedBrowse = value;
  }

  async function advanceBrowse(): Promise<void> {
    if (browseTimer) clearTimeout(browseTimer);
    browseTimer = null;
    if (!browse || view !== 'shares' || lifetime.signal.aborted) return;
    if (browse.state === 'Complete') return;
    if (browse.state === 'Cancelled' && displayedBrowse) return;
    if (browse.state === 'Failed' || browse.state === 'Cancelled') {
      browseError = new Error(browse.failure?.error ?? `Browse ${browse.state.toLowerCase()}.`);
      return;
    }
    if (liveStatus === 'connected' && !browseStreamFailed) return;
    const delay = browsePollAttempts++ === 0 ? 500 : 1_000;
    browseTimer = setTimeout(async () => {
      browseTimer = null;
      if (!browse || lifetime.signal.aborted) return;
      const signal = lifetime.signal;
      try {
        const result = await daemonApi.getUserBrowse(browse.browseId, signal);
        if (signal.aborted) return;
        updateBrowse(result);
        await advanceBrowse();
      } catch (cause) {
        if (!signal.aborted) browseError = asError(cause);
      }
    }, delay);
  }

  function asError(cause: unknown): Error { return cause instanceof Error ? cause : new Error(String(cause)); }
</script>



<section class="page user-browser-page">
  <header class="page-heading user-browser-heading">
    <div class="page-heading-title">
      <h1>Users</h1>
      <div class="page-heading-tabs">
        <PageTabs variant="segmented" id="user-view" label="User" value={view} onchange={onviewchange}
          items={[{ id: 'user', label: 'Profile' }, { id: 'shares', label: 'Files' }]} />
      </div>
      {@render lookup?.()}
    </div>
    <div class="user-browser-actions quiet-buttons">
      {#if cancellable}
        <button type="button" class="button danger action-button collapse-narrow" data-testid="cancel-peer-request" title="Cancel"
          onclick={() => void cancelPeerRequest()}><Icon name="x"/><span>Cancel</span></button>
      {/if}
      <button type="button" class="button action-button collapse-narrow" data-action="message-user" title={messageLabel}
        disabled={profile?.privateMessagesBlocked} onclick={() => onmessageuser(username)}>
        <Icon name="chat"/><span>{messageLabel}</span>
      </button>
      <button type="button" class="button action-button collapse-narrow" data-action="copy-profile-link" title="Copy link"
        onclick={() => void copySoulseekLink(formatSoulseekLink(username, '', view === 'shares'))}><Icon name="share" /><span>Copy link</span></button>
      {#if view === 'user'}
        <button type="button" class="button action-button collapse-narrow" data-testid="refresh-user-profile" title="Refresh"
          disabled={profileLoading} onclick={() => loadProfile(username, Boolean(profile))}>
          <Icon name="refresh"/><span>{profileLoading ? 'Refreshing…' : 'Refresh'}</span>
        </button>
      {:else}
        <button type="button" class="button action-button collapse-narrow" data-testid="refresh-user-shares" title="Refresh"
          disabled={browsePending} onclick={() => void acquireBrowse(username, true)}>
          <Icon name="refresh"/><span>{browsePending ? 'Refreshing…' : 'Refresh'}</span>
        </button>
      {/if}
    </div>
  </header>

  <div role="tabpanel" id="user-view-panel" aria-labelledby={`user-view-${view}`}>
  <!-- The loaded profile and files name their user themselves. A quick profile needs no placeholder. -->
  {#if view === 'user' ? !profile && (profileWaiting || profileError) : !displayedBrowse}
    <div class="shares-title-row" data-testid="pending-username"><div><span class="peer-identity"><UsernameLink {username} actions={userActions} /></span></div></div>
  {/if}
  {#if view === 'user'}
    {#if profileError}
      <div class={`resource-state-notice ${liveStatus === 'offline' ? 'offline' : 'unavailable'}`}
        class:blocking={!profile} role="alert">
        <span class="resource-state-dot"></span>
        <span class="resource-state-copy">
          <strong>{liveStatus === 'offline' ? 'Daemon unavailable' : 'Profile unavailable'}</strong>
          <small>{liveStatus === 'offline' ? 'Profiles can’t be loaded while the daemon is offline.' : profileError.message}</small>
        </span>
        {#if liveStatus !== 'offline'}
          <button class="button" type="button" disabled={profileLoading}
            onclick={() => void loadProfile(username)}>Retry</button>
        {/if}
      </div>
    {/if}
    {#if profileLoading && !profile && !profileError}
      <LoadingIndicator label="Loading profile" blocking />
    {/if}
    {#if profile}
      <article class="panel dim user-profile-card">
        <div class="user-profile-primary">
          {#if pictureUrl}<ProfilePicture src={pictureUrl} username={profile.username} />{/if}
          <div class="user-profile-copy">
            <h2 class="user-profile-name">{profile.username}</h2>
            <!-- Status and capacity read as one line of facts under the name. -->
            <div class="user-profile-facts">
              <span class={`user-presence ${displayedPresence}`} data-presence={displayedPresence}>{displayedPresence === 'offline' ? 'Offline' : presence.label}</span>
              {#if profilePending}
                <span class="user-capacity-inline" role="status" data-testid="profile-pending">Loading details…</span>
              {:else}
              <span class="user-capacity-inline" aria-label="Upload capacity">
                <span class:available={profile.hasFreeUploadSlot === true}
                  class:unknown={profile.hasFreeUploadSlot == null} class="slot-state">{profile.hasFreeUploadSlot == null ? 'Slot unknown' : profile.hasFreeUploadSlot ? 'Free slot' : 'No free slot'}</span>
                <span><strong>{profile.uploadSlots ?? '—'}</strong> {profile.uploadSlots === 1 ? 'slot' : 'slots'}</span>
                <span><strong>{profile.queueLength ?? '—'}</strong> queued</span>
                {#if profile.info.state === 'Available'}<span>Reported <RelativeTime timestamp={profile.observedAtUtc} lowercase /></span>{/if}
              </span>
              {/if}
            </div>
            {#if profile.description}
              <p class="user-profile-description"><LinkifiedText text={profile.description}/></p>
            {/if}
          </div>
        </div>
        {#if peerUnreachable || unavailableSections.length}
          <div class="profile-section-states" aria-label="Profile section availability">
            {#if peerUnreachable}<span data-reason="peer-unreachable">Could not connect to this user for their description, picture and queue. Their listening port or yours may be closed.</span>{/if}
            {#each unavailableSections as section (section.label)}
              <span>{section.label} {section.state === 'TimedOut' ? 'timed out' : section.state.toLowerCase()}{section.reason ? ` · ${section.reason}` : ''}</span>
            {/each}
          </div>
        {/if}
        <div class="user-profile-stats">
          <div><span>Shared files</span><strong>{profile.sharedFileCount == null ? '—' : formatCount(profile.sharedFileCount)}</strong></div>
          <div><span>Shared folders</span><strong>{profile.sharedDirectoryCount == null ? '—' : formatCount(profile.sharedDirectoryCount)}</strong></div>
          <div><span>Average upload speed</span><strong>{formatSpeed(profile.averageUploadSpeed) ?? '—'}</strong></div>
          <div><span>Uploads</span><strong>{profile.uploadCount == null ? '—' : formatCount(profile.uploadCount)}</strong></div>
        </div>
      </article>
    {/if}
  {:else}
    {#if browseError}
      <div class={`resource-state-notice ${liveStatus === 'offline' ? 'offline' : 'unavailable'}`}
        class:blocking={!displayedBrowse} role="alert">
        <span class="resource-state-dot"></span>
        <span class="resource-state-copy">
          <strong>{liveStatus === 'offline' ? 'Daemon unavailable' : 'Shares unavailable'}</strong>
          <small>{liveStatus === 'offline' ? 'Shared files can’t be loaded while the daemon is offline.' : browseError.message}</small>
        </span>
        {#if !displayedBrowse && liveStatus !== 'offline'}
          <button type="button" class="button" disabled={browsePending}
            onclick={() => void acquireBrowse(username, true)}>Retry</button>
        {/if}
      </div>
    {/if}
    {#if !browseError && !displayedBrowse && (!browse || browsePending)}
      {#if browse && Number(browse.compressedBytesReceived) > 0}
        <div class="resource-state-notice loading blocking">
          <span class="resource-state-dot"></span>
          <span class="resource-state-copy">
            <strong>{browse?.phase === 'Receiving' ? 'Receiving shares' : browse?.phase === 'Indexing' ? 'Indexing shares' : 'Browsing user'}</strong>
            <small>{browse ? `${formatBytes(browse.compressedBytesReceived)} received${browse.compressedBytesExpected ? ` of ${formatBytes(browse.compressedBytesExpected)}` : ''}` : `Requesting ${username}'s shares.`}</small>
          </span>
        </div>
      {:else}
        <LoadingIndicator label="Loading shares" blocking />
      {/if}
    {/if}
    {#if displayedBrowse}
      <ShareBrowser {configurationRevision} fetchedAt={reusedBrowse ? displayedBrowse.updatedAtUtc : null} source={peerShareSource(displayedBrowse)} session={session.shares} connected={liveStatus === 'connected' && documentVisible} {onopenjob} {onleavelink} />
    {/if}
  {/if}
  </div>
</section>
