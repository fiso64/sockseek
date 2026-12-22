<script lang="ts">
  import { phoneLayout } from '../app/phone.svelte';
  import { flushSync, type Snippet } from 'svelte';
  import { navigationItems, type PageId } from '../app/navigation';
  import Notifications from './Notifications.svelte';
  import type { LiveConnectionStatus, ReplicatedDaemonState } from '../api/live';
  import type { SearchDraft } from '../domains/search/model';
  import { humanizeStateValue, soulseekStatusLabel } from '../app/format';
  import GlobalSearch from './GlobalSearch.svelte';
  import { keyboardShortcutsBlocked } from '../lib/keyboard';
  import { pressed } from '../lib/shortcuts';
  import Sidebar from './Sidebar.svelte';
  import { dismissedUpdate } from '../domains/system/update.svelte';
  import { canRescanShares, changeSoulseekSession, rescanShares, scanningShares, soulseekSessionAction } from '../domains/system/actions.svelte';
  import { browserSession } from '../api/session.svelte';
  import { contextMenu, showMenu, type MenuEntries } from '../lib/menu.svelte';
  import { notify } from '../lib/notifications.svelte';
  import { manualUrl } from './ManualLink.svelte';

  interface Props {
    activePage: PageId;
    /** The sidebar entry to mark, when the page shown belongs under another one. */
    markedPage?: PageId;
    liveStatus: LiveConnectionStatus;
    liveState: ReplicatedDaemonState;
    search: SearchDraft;
    searchBusy?: boolean;
    /** A wishlist is open rather than the list of them. */
    wishlistOpen?: boolean;
    onnavigate: (page: PageId) => void;
    onsearchchange: (search: SearchDraft) => void;
    onsearchsubmit: (search: SearchDraft) => void;
    ondownloadrequest: (search: SearchDraft) => void;
    /** A slsk:// link typed into the search bar, for the Users page to open. */
    onlink: (text: string) => void;
    children: Snippet;
  }

  let {
    activePage,
    markedPage = activePage,
    liveStatus,
    liveState,
    search,
    searchBusy = false,
    wishlistOpen = false,
    onnavigate,
    onsearchchange,
    onsearchsubmit,
    ondownloadrequest,
    onlink,
    children,
  }: Props = $props();

  let daemonReachable = $derived(liveStatus === 'connected');
  let downloadCount = $derived(liveState.activitySummary.downloads);
  let uploadCount = $derived(liveState.activitySummary.uploads);
  // Private messages and mentions of you in rooms, as the daemon notifies; other room messages count only in their room.
  let unreadChats = $derived(Number(liveState.daemon?.notifications.unreadCount ?? 0));
  let newWishlistItems = $derived(Number(liveState.daemon?.wishlists?.newCount ?? 0));
  // Phones have no Wishlists tab; it is a view of Searches there, shown with the search bar.
  let shownPage = $derived<PageId>(phoneLayout.current && markedPage === 'wishlists' ? 'searches' : markedPage);
  let updateAvailable = $derived(Boolean(liveState.daemon?.update) && liveState.daemon?.update?.version !== dismissedUpdate.version);
  let soulseek = $derived(soulseekStatusLabel(liveState.daemon?.soulseekClient, liveStatus));
  let connectionLabel = $derived(daemonReachable ? soulseek : `Daemon ${liveStatus === 'offline' ? 'disconnected' : humanizeStateValue(liveStatus).toLowerCase()}`);

  // There are two sessions to leave: the daemon's on Soulseek, and this browser's with the daemon.
  function appMenu(): MenuEntries {
    const { daemon } = liveState;
    const session = soulseekSessionAction(daemon, liveStatus);
    return [
      { label: scanningShares(daemon) ? 'Scanning shares…' : 'Rescan shares', testId: 'app-menu-rescan', disabled: !canRescanShares(daemon, liveStatus),
        onselect: () => void run('share-scan', 'Could not rescan shares', rescanShares, 'Scanning shares') },
      { label: 'Documentation', testId: 'app-menu-documentation', onselect: () => void window.open(manualUrl(), '_blank', 'noopener') },
      '-',
      session && { label: session === 'login' ? 'Log in to Soulseek' : 'Log out of Soulseek', testId: 'app-menu-soulseek-session',
        onselect: () => void run('soulseek-session', session === 'login' ? 'Could not log in to Soulseek' : 'Could not log out of Soulseek', () => changeSoulseekSession(session)) },
      browserSession.data?.authenticationEnabled && { label: 'Sign out of web UI', testId: 'app-menu-sign-out',
        onselect: () => void run('sign-out', 'Could not sign out', () => browserSession.logout()) },
    ];
  }
  async function run(key: string, failed: string, action: () => Promise<void>, started?: string): Promise<void> {
    try {
      await action();
      if (started) notify({ key, tone: 'success', title: started });
    } catch (cause) { notify({ key, tone: 'error', title: failed, details: cause instanceof Error ? [cause.message] : [] }); }
  }

  // On phones the Search tab opens straight into typing. iOS only raises the
  // keyboard for focus inside the tap, so the bar is rendered synchronously first.
  function navigateFromTab(page: PageId): void {
    onnavigate(page);
    if (page !== 'searches' || !phoneLayout.current) return;
    flushSync();
    document.querySelector<HTMLInputElement>('.global-search input:not(:disabled)')?.focus();
  }

  function navigateByKey(event: KeyboardEvent): void {
    // The key test first: the blocked check searches the whole page.
    if (event.repeat) return;
    if (pressed(event, 'openPage') && !keyboardShortcutsBlocked(event)) {
      const item = navigationItems[Number(event.key) - 1];
      if (item) { event.preventDefault(); onnavigate(item.id); }
    } else if (pressed(event, 'focusFilter') && !keyboardShortcutsBlocked(event)) {
      // The page's first shown filter; a filter kept behind a button opens.
      const filter = [...document.querySelectorAll<HTMLElement>('[data-filter-shortcut]')].find(node => node.getClientRects().length);
      if (!filter) return;
      event.preventDefault();
      if (filter instanceof HTMLInputElement) { filter.focus(); filter.select(); } else filter.click();
    }
  }
</script>

<svelte:window onkeydown={navigateByKey} />

<!-- Phones show the search bar only where searching happens. -->
<div class="app-shell" class:search-context={activePage === 'searches' || activePage === 'wishlists' && !wishlistOpen}>
  <aside class="sidebar">
    <button type="button" class="brand" aria-label="sockseek overview" onclick={() => onnavigate('overview')} use:contextMenu={appMenu}>
      <img class="brand-mark" src="sockseek-logo.svg" alt="" />
      <span class="brand-copy"><strong>sockseek</strong></span>
    </button>

    <Sidebar activePage={shownPage} {downloadCount} {uploadCount} {unreadChats} {newWishlistItems} {updateAvailable} onnavigate={navigateFromTab} />
    <div class="sidebar-spacer"></div>

    <Sidebar activePage={shownPage} {downloadCount} {uploadCount} {unreadChats} {newWishlistItems} {updateAvailable} placement="secondary" onnavigate={navigateFromTab} />

    <div class="connection-status">
      <button type="button" class="choice" aria-label={`Connection status: ${connectionLabel}`} aria-haspopup="menu"
        onclick={(event) => showMenu(appMenu(), event.currentTarget, true)} use:contextMenu={appMenu}>
        <span class:warning={daemonReachable && !liveState.daemon?.soulseekClient.isReady} class:offline={!daemonReachable} class="status-dot"></span>
        <strong>{connectionLabel}</strong>
      </button>
    </div>
  </aside>

  <div class="workspace">
    <header class="topbar">
      <div class="topbar-inner">
        <GlobalSearch searchCompletions={liveState.daemon?.searchCompletions ?? null} value={search} busy={searchBusy} onchange={onsearchchange} onsubmit={onsearchsubmit} {ondownloadrequest} {onlink} />
      </div>
    </header>
    <main class:list-detail-content={activePage === 'chat' || activePage === 'wishlists'} class="page-content">
      {@render children()}
    </main>
  </div>
</div>

<Notifications />
