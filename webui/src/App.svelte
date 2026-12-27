<script lang="ts">
  import { appPath, routePathname } from './app/paths';
  import { canonicalAddress, chatPath, jobPath, jobsListPath, parseRoute, settingsPath, systemPath, userPath, wishlistPath } from './app/route';
  import LoadingIndicator, { RENDER_SPINNER_DELAY_MS } from './components/LoadingIndicator.svelte';
  import EmptyState from './components/EmptyState.svelte';
  import LazyView from './components/LazyView.svelte';
  import { ViewLoader } from './app/view-loader.svelte';
  import { onMount, untrack } from 'svelte';
  import AppShell from './components/AppShell.svelte';
  import ContextMenu from './components/ContextMenu.svelte';
  import JobsList from './domains/jobs/JobsList.svelte';
  import { canDeleteSubmission } from './domains/jobs/deletion';
  import { completedExtract, showsSearchResults } from './domains/jobs/presentation';
  import { jobName } from './domains/jobs/kind';
  import { JobListController, jobsTabQuery, type JobsTab } from './domains/jobs/job-list.svelte';
  import { JobRouteReader } from './domains/jobs/route-reader';
  import { createChatDrafts } from './domains/chat/messages';
  import { newJobStartFromSearch, type NewJobStart, type WishlistTarget } from './domains/jobs/submission';
  import NewJobComposer from './domains/jobs/NewJobComposer.svelte';
  import TransfersPage from './domains/transfers/TransfersPage.svelte';
  import { TransferTimelineController } from './domains/transfers/controller.svelte';
  import Overview from './domains/overview/Overview.svelte';
  import { userBrowserSession, loadUserBrowserSession, saveUserBrowserUsername, type UserBrowseView } from './domains/users/session';
  import { isSoulseekLink, parseSoulseekLink, soulseekLinkPath } from './domains/users/soulseek-link';
  import { notify } from './lib/notifications.svelte';
  import PageTabs from './components/PageTabs.svelte';
  import { daemonRestart, followRestart, restartDaemon } from './domains/system/restart.svelte';
  import UserLookup from './domains/users/UserLookup.svelte';
  import ConfigurationDialog from './domains/system/ConfigurationDialog.svelte';
  import Notice from './components/Notice.svelte';
  import { setupStep } from './domains/system/setup';
  import { DaemonLiveClient, type LiveConnectionStatus } from './api/live';
  import { updatedJob } from './api/state.svelte';
  import { actionApi, daemonApi, type SubmittedSearch } from './api/client';
  import { type JobSummaryDto, type Schema, type SearchViewRequest } from './api/types';
  import { SearchViewController, type SearchViewState } from './domains/search/controller';
  import { selectedSearchCount as countSearchSelection } from './domains/search/selection';
  import { draftInMode, emptySearchDraft, networkQuery, parseSearchResultMode, refinementInMode, type SearchDraft, type SearchResultMode } from './domains/search/model';
  import { pageSettings } from './lib/page-settings.svelte';
  import { canReplaySearch } from './domains/search/replay';
  import type { DownloadsView, PageId, UserLinkActions } from './app/navigation';
  import { openedFromWishlist, originOf, type Origin } from './app/origin';

  const automaticDetail = new ViewLoader(() => import('./domains/jobs/AutomaticJobDetail.svelte'));
  const searchResults = new ViewLoader(() => import('./domains/search/SearchResults.svelte'));
  const usersPage = new ViewLoader(() => import('./domains/users/UsersPage.svelte'));
  const chatDrafts = createChatDrafts();
  const chatPage = new ViewLoader(() => import('./domains/chat/ChatPage.svelte'));
  const wishlistsPage = new ViewLoader(() => import('./domains/wishlists/WishlistsPage.svelte'));
  const systemPage = new ViewLoader(() => import('./domains/system/SystemPage.svelte'));
  const settingsPage = new ViewLoader(() => import('./domains/settings/SettingsPage.svelte'));

  const liveClient = new DaemonLiveClient();
  const observeJobs = liveClient.observeJobs.bind(liveClient);
  const jobLists = {
    searches: new JobListController(daemonApi, (scope, next, error) => liveClient.observeJobList(scope, next, error), () => jobsTabQuery('searches')),
    downloads: new JobListController(daemonApi, (scope, next, error) => liveClient.observeJobList(scope, next, error), () => jobsTabQuery('downloads')),
  };

  // The browser's history entry: its address, and where that was opened from. It alone says which page is
  // shown. `go` changes it and loads its page; `setAddress` only changes it, for content that is loaded already.
  const readEntry = () => ({ address: routeLocation(),
    origin: (window.history.state as { from?: Origin } | null)?.from ?? null });
  let entry = $state.raw(readEntry());
  const route = $derived(parseRoute(entry.address));
  const origin = $derived(entry.origin);
  /** The page shown now, as the origin of what is opened from it. */
  const here = (label: string): Origin => ({ path: entry.address, label, from: origin });

  // Whether a job belongs to Searches or Downloads is only known once it is read; until then this is the last one shown.
  let jobsTab = $state<JobsTab>('searches');
  const tabOf = (job: JobSummaryDto): JobsTab => job.display.kind === 'Search' ? 'searches' : 'downloads';
  const jobsListLabel = $derived(jobsTab === 'downloads' ? 'All requests' : 'All searches');
  const navigationPage = $derived<PageId>(route.page === 'job' ? jobsTab : route.page);
  const listTab = $derived<JobsTab | null>(route.page === 'searches' ? 'searches'
    : route.page === 'downloads' && route.view === 'requests' ? 'downloads' : null);
  const transferDirection = $derived(route.page === 'uploads' ? 'upload' as const
    : route.page === 'downloads' && route.view === 'files' ? 'download' as const : null);

  // What a job's address has led to. Search results are the search controller's.
  let openedDownload = $state.raw<{ jobId: string; detail: Schema<'JobDetailDto'> | null } | null>(null);
  let jobError = $state.raw<{ jobId: string; error: Error } | null>(null);

  const jobRoutes = new JobRouteReader(daemonApi, liveClient);
  const transferTimeline = new TransferTimelineController(daemonApi,
    (scope, next, error) => liveClient.observeTransferTimeline(scope, next, error));
  const searchController = new SearchViewController(daemonApi, 1_000,
    (id, next, error, complete) => liveClient.observeSearchView(id, next, error, complete));
  let documentVisible = $state(true);

  // `from` is the origin of what it starts: that of the job page it runs again from.
  let composer = $state.raw<{ start: NewJobStart | null; wishlist?: WishlistTarget; from: Origin | null } | null>(null);
  let composingJobCommitPending = $state(false);
  const searchModeByJob = new Map<string, SearchResultMode>();
  let search = $state<SearchDraft>({ ...emptySearchDraft,
    resultMode: parseSearchResultMode(pageSettings.searchMode ?? null) ?? emptySearchDraft.resultMode,
  });
  // A changed default search mode applies to the search bar until something is typed in it.
  $effect(() => {
    const mode = parseSearchResultMode(pageSettings.searchMode ?? null);
    untrack(() => {
      if (mode && mode !== search.resultMode && !networkQuery(search)) search = draftInMode(search, mode);
    });
  });
  // The Users page's field: its text is the user's own, kept while the page shows another user.
  let userLookup = $state('');
  let userLookupFocus = $state(false);
  const lastUser = loadUserBrowserSession();
  let userBrowser = $state(lastUser);
  // The page each navigation entry returns to, where that is not simply its own.
  const returnTo: Partial<Record<PageId, string>> = { searches: jobsListPath('searches'), users: userPath('user', lastUser.username) };
  let searchBusy = $state(false);
  let rerunningSearch = $state(false);
  let mutationError = $state<Error | null>(null);
  let removingSearch = $state(false);
  let liveStatus = $state<LiveConnectionStatus>('connecting');
  let liveError = $state<Error | null>(null);
  const liveState = liveClient.reducer.state;
  const configurationRevision = $derived(Number(liveState.daemon?.configuration?.revision ?? 0));
  // The controller publishes replacement snapshots; result DTOs need no deep proxies.
  let searchState = $state.raw<SearchViewState>(searchController.current());
  const searchShown = $derived(route.page === 'job' && jobError?.jobId !== route.jobId
    && searchState.job?.jobId === route.jobId && searchState.draft !== null);
  let deletingSubmissionIds = $state(new Set<string>());
  // A view with many cached cards is expensive to mount. Holding its content
  // back lets the click that opened it paint first.
  let deferredRender = $state(false);
  let deferredRenderFrame: number | null = null;

  function cancelDeferredRender(): void {
    if (deferredRenderFrame !== null) cancelAnimationFrame(deferredRenderFrame);
    deferredRenderFrame = null;
    deferredRender = false;
  }

  function renderCachedAfterPaint(): void {
    cancelDeferredRender();
    deferredRender = true;
    // The first frame paints the selected navigation item and the page frame
    // before the cached cards mount in the next one. Do not delay a first load
    // or a direct open, which have nothing cached to mount.
    deferredRenderFrame = requestAnimationFrame(() => {
      deferredRenderFrame = requestAnimationFrame(() => {
        deferredRenderFrame = null;
        deferredRender = false;
      });
    });
  }

  $effect(() => {
    const tab = documentVisible ? listTab : null;
    const status = liveStatus;
    untrack(() => {
      jobLists.searches.setActive(tab === 'searches', status);
      jobLists.downloads.setActive(tab === 'downloads', status);
    });
  });

  let observedSearchJob = $state.raw<Schema<'JobSummaryDto'> | null>(null);
  let searchJobError = $state<Error | null>(null);
  let searchJobRetry = $state(0);
  let observedSearchId = $derived(searchShown && searchState.job?.relationships.parentJobId ? searchState.job.jobId : null);
  $effect(() => {
    const id = observedSearchId;
    searchJobRetry;
    observedSearchJob = null;
    searchJobError = null;
    if (!id || liveStatus !== 'connected' || !documentVisible) return;
    let disposed = false;
    const stop = observeJobs(id, [], update => {
      if (disposed) return;
      for (const delta of update.state.jobs) if (delta.jobId === id)
        observedSearchJob = updatedJob(untrack(() => observedSearchJob ?? undefined), delta) ?? null;
    }, error => { if (!disposed) searchJobError = error; });
    return () => { disposed = true; stop(); };
  });
  let activeLiveJob = $derived(searchState.job?.jobId
    ? observedSearchJob?.jobId === searchState.job.jobId ? observedSearchJob
      : liveState.jobs.get(searchState.job.jobId) ?? null
    : null);
  let activeSearchJob = $derived(activeLiveJob ?? searchState.job);
  let activeSearchAction = $derived(activeSearchJob?.lifecycle.canCancel
    ? 'cancel' as const
    : activeSearchJob && canDeleteSubmission(activeSearchJob) ? 'delete' as const : null);
  let canRerunSearch = $derived(canReplaySearch(activeSearchJob));
  let selectedSearchCount = $derived(countSearchSelection(searchState));

  function routeLocation(): string {
    return routePathname() + window.location.search;
  }

  // A new installation can't connect until it has a Soulseek account and has restarted with it.
  // Say so on every page; the account step not on the page that sets it.
  const setup = $derived(setupStep(liveState.daemon));
  const showSetup = $derived(setup === 'restart' || setup === 'account' && route.page !== 'settings');
  const downloadFolderMissing = $derived(liveState.daemon?.configuration?.setupNeeded?.includes('output-dir') ?? false);
  // Settings saved here that an update no longer knows. Dismissing the notice removes them.
  const ignoredSettings = $derived(liveState.daemon?.configuration?.ignoredSettings ?? []);
  let ignoredSettingsError = $state<string | null>(null);
  async function removeIgnoredSettings(): Promise<void> {
    ignoredSettingsError = null;
    try { await actionApi.changeSettings([]); }
    catch (error) { ignoredSettingsError = error instanceof Error ? error.message : String(error); }
  }
  // A daemon restart interrupts these.
  const workActive = $derived(liveState.activitySummary.active + liveState.activitySummary.runningJobCount > 0);
  $effect(() => followRestart(liveStatus === 'connected'));
  // Why a restart was refused no longer holds once the configuration loads again.
  const reloadFailed = $derived(liveState.daemon?.configuration?.reloadFailed ?? false);
  $effect(() => { if (reloadFailed) return () => { daemonRestart.error = null; }; });

  /** Shows the page the history entry names, and ends what was under way for the one before it. */
  function showEntry(samePage = false): void {
    opening?.end.abort();
    opening = null;
    cancelDeferredRender();
    entry = readEntry();
    if (samePage) return;
    composer = null;
    mutationError = null;
  }

  /** `from` is where the page was opened from, for its back link. A replaced entry is still the page it was. */
  function setAddress(address: string, replace = false, from: Origin | null = replace ? origin : null): void {
    if (routeLocation() !== address) {
      const opener = originOf(address, from);
      const state = opener && { from: opener };
      if (replace) window.history.replaceState(state, '', appPath(address));
      else window.history.pushState(state, '', appPath(address));
    }
    showEntry(replace);
  }

  function go(address: string, replace = false, from?: Origin | null): void {
    // A page may call this from an effect, which must not follow what navigation reads.
    untrack(() => {
      setAddress(address, replace, from);
      loadPage();
    });
  }

  /** Shows what the browser itself went to: on load, and by Back and Forward. */
  function arrive(): void {
    showEntry();
    const address = canonicalAddress(entry.address);
    if (address !== entry.address) setAddress(address, true);
    // The job may be gone by now, so it is read again.
    if (route.page === 'job') openedDownload = null;
    loadPage();
  }

  /** Loads what the address names, and notes what its navigation entry returns to. */
  function loadPage(): void {
    switch (route.page) {
      case 'job': {
        jobError = null;
        const { jobId, results } = route;
        if (openedDownload?.jobId === jobId) rememberTab('downloads');
        else if (searchState.job?.jobId === jobId && searchState.draft && (!results || results === searchState.draft.resultMode)) {
          rememberTab(tabOf(searchState.job));
          renderCachedAfterPaint();
        } else {
          // Going back to another view of the search keeps what was set in the last, as switching to it does.
          const { shownRequest } = searchController;
          const refinement = results && shownRequest && searchState.job?.jobId === jobId && searchState.draft
            ? refinementInMode(shownRequest, searchState.draft.resultMode, results) : undefined;
          void openJob(jobId, origin, { refinement });
        }
        return;
      }
      case 'searches':
      case 'downloads':
        rememberTab(route.page);
        break;
      case 'users':
        if (route.username) selectBrowseUser(route.username);
        if (route.path) userBrowser.shares.focus = { path: route.path };
        returnTo.users = userPath(route.view, userBrowser.username);
        return;
      case 'wishlists':
      case 'settings':
        returnTo[route.page] = entry.address;
        return;
    }
    if (!transferDirection) return;
    if (transferTimeline.timeline[transferDirection].items.length) renderCachedAfterPaint();
    void transferTimeline.load(transferDirection, true);
  }

  function rememberTab(tab: JobsTab): void {
    jobsTab = tab;
    returnTo[tab] = entry.address;
  }

  $effect(() => {
    if (documentVisible && searchShown) void searchController.resume();
    else searchController.pause();
  });

  onMount(() => {
    let hiddenTimer: ReturnType<typeof setTimeout> | undefined;
    const visibilityChanged = () => {
      documentVisible = !document.hidden;
      clearTimeout(hiddenTimer);
      if (documentVisible) void liveClient.startDaemon().catch((error: unknown) => (liveError = asError(error)));
      // Keep quick tab switches cheap. A tab left in the background gets a
      // fresh daemon snapshot when it returns, including work finished meanwhile.
      else hiddenTimer = setTimeout(() => void liveClient.suspend(), 5000);
    };
    const statusSubscription = liveClient.onStatus((status, error) => {
      searchController.setLiveConnected(status === 'connected');
      liveStatus = status;
      transferTimeline.connected = status === 'connected';
      liveError = error;
      if (status !== 'connected') return;
      if (jobError && route.page === 'job' && !opening) loadPage();
      if (searchShown && searchState.phase === 'failed') void searchController.refresh(true);
      if (transferDirection && transferTimeline.timeline[transferDirection].error)
        void transferTimeline.load(transferDirection, true);
    });
    const searchSubscription = searchController.subscribe((state) => (searchState = state));
    const popstate = () => {
      if (composer && composingJobCommitPending) {
        // Back must not unmount the request owner before its commit receipt.
        // The matching forward entry is the current route; the second
        // popstate leaves the composer in place until the receipt arrives.
        window.history.forward();
        return;
      }
      arrive();
    };
    const beforeunload = (event: BeforeUnloadEvent) => {
      if (!composer || !composingJobCommitPending) return;
      event.preventDefault();
      event.returnValue = '';
    };
    window.addEventListener('popstate', popstate);
    window.addEventListener('beforeunload', beforeunload);
    document.addEventListener('visibilitychange', visibilityChanged);
    visibilityChanged();
    return () => {
      cancelDeferredRender();
      transferTimeline.stop();
      for (const list of Object.values(jobLists)) list.stop();
      statusSubscription();
      searchSubscription();
      window.removeEventListener('popstate', popstate);
      window.removeEventListener('beforeunload', beforeunload);
      opening?.end.abort();
      searchController.stop();
      clearTimeout(hiddenTimer);
      document.removeEventListener('visibilitychange', visibilityChanged);
      void liveClient.stop();
    };
  });

  function navigate(page: PageId): void {
    if (composer && composingJobCommitPending) return;
    // From a job, its own entry leads to the list it is in.
    const address = route.page === 'job' && page === jobsTab ? jobsListPath(page) : returnTo[page] ?? `/${page}`;
    // The job an entry returns to is under that entry, also while it is read again or when it is gone.
    if (page === 'searches' || page === 'downloads') jobsTab = page;
    go(address);
  }

  // A wishlist can be created or deleted after its page was left.
  function selectWishlist(id: string | null, replace?: boolean): void {
    if (route.page === 'wishlists') go(wishlistPath(id), replace);
  }

  const showDownloadsView = (view: DownloadsView) => go(view === 'files' ? '/downloads' : jobsListPath('downloads'));

  function compose(start: NewJobStart | null, wishlist?: WishlistTarget, from: Origin | null = null): void {
    if (!composingJobCommitPending) composer = { start, wishlist, from };
  }

  function composeSearchDownload(draft: SearchDraft): void {
    compose(newJobStartFromSearch($state.snapshot(draft), liveState.daemon?.indexRelations?.ready ?? false));
  }

  // The results page reads the view's definition (its filters and condition pills).
  // Start that read alongside the rows rather than after they render.
  let prefetchedDefinition: { viewId: string; read: Promise<Schema<'SearchViewDefinitionDto'>> } | null = null;
  function openSearch(submitted: SubmittedSearch): Promise<void> {
    const read = daemonApi.getSearchViewDefinition(submitted.view.viewId);
    read.catch(() => {}); // An unused prefetch must not report an unhandled failure.
    prefetchedDefinition = { viewId: submitted.view.viewId, read };
    return searchController.open(submitted);
  }
  function loadDefinition(viewId: string): Promise<Schema<'SearchViewDefinitionDto'>> {
    const prefetched = prefetchedDefinition?.viewId === viewId ? prefetchedDefinition.read : null;
    prefetchedDefinition = null;
    return prefetched ?? daemonApi.getSearchViewDefinition(viewId);
  }

  // The job or search about to be shown. The page it was started from stays until its own page can replace it;
  // leaving that page, or opening something else, ends it.
  let opening: { jobId: string | null; end: AbortController } | null = null;
  function beginOpening(jobId: string | null = null): AbortSignal {
    opening?.end.abort();
    opening = { jobId, end: new AbortController() };
    mutationError = null;
    return opening.end.signal;
  }

  async function showSearch(submitted: SubmittedSearch, signal: AbortSignal, from: Origin | null, replace = false): Promise<void> {
    const { job, draft } = submitted;
    searchModeByJob.set(job.jobId, draft.resultMode);
    if (signal.aborted) return;
    await openSearch(submitted);
    if (signal.aborted) return;
    setAddress(jobPath(job.jobId, draft.resultMode), replace, from);
    rememberTab(tabOf(job));
  }

  function showDownload(jobId: string, from: Origin | null, detail: Schema<'JobDetailDto'> | null = null, replace = false): void {
    openedDownload = { jobId, detail };
    setAddress(jobPath(jobId), replace, from);
    rememberTab('downloads');
  }

  /** `from` is the job whose search this is, or the origin of the search it takes the place of; a search of its own leads back to all searches. */
  async function submit(next: SearchDraft, from: Origin | null = null): Promise<void> {
    if (searchBusy) return;
    searchResults.load();
    searchBusy = true;
    const signal = beginOpening();
    try {
      await showSearch(await daemonApi.submitSearch(next), signal, from);
    } catch (error) {
      if (signal.aborted) return;
      go(jobsListPath('searches'));
      mutationError = asError(error);
    } finally {
      searchBusy = false;
    }
  }

  async function rerunActiveSearch(): Promise<void> {
    const job = activeSearchJob;
    const view = searchState.summary;
    if (!canRerunSearch || !job || !view || rerunningSearch) return;
    rerunningSearch = true;
    const signal = beginOpening();
    try {
      await showSearch(await actionApi.rerunSearch(job, view), signal, origin);
    } catch (error) { if (!signal.aborted) mutationError = asError(error); }
    finally { rerunningSearch = false; }
  }

  /**
   * `from` is what the job's back link leads to: `here()` for a job opened from the page shown, that page's own
   * `origin` for one that takes its place, null for the job's parent or its list.
   */
  async function openJob(job: JobSummaryDto | string, from: Origin | null, { detail, replace = false, refinement, folderOf }: {
    detail?: Schema<'JobDetailDto'>; replace?: boolean; refinement?: Omit<SearchViewRequest, 'kind'>; folderOf?: Schema<'SearchViewFileDto'> } = {}): Promise<void> {
    const jobId = typeof job === 'string' ? job : job.jobId;
    if (opening?.jobId === jobId) return;
    const signal = beginOpening(jobId);
    jobError = null;
    // At the job's own address already, what it shows takes that entry.
    const addressed = route.page === 'job' && route.jobId === jobId ? route : null;
    replace ||= addressed !== null;
    try {
      let summary = typeof job === 'string' ? null : job;
      if (!summary || completedExtract(summary)) {
        // An import shows the job it produced.
        detail = await jobRoutes.resolveDetail(detail ?? await jobRoutes.read(jobId, signal), signal);
        signal.throwIfAborted();
        summary = detail.summary;
      }
      if (!showsSearchResults(summary)) {
        showDownload(summary.jobId, from, detail, replace);
        return;
      }
      searchResults.load();
      const mode = addressed?.results ?? searchModeByJob.get(summary.jobId);
      await showSearch({ ...await daemonApi.openSearchJob(summary, signal, detail, mode, refinement), folderOf }, signal, from, replace);
    } catch (error) {
      if (signal.aborted) return;
      if (!addressed) setAddress(jobPath(jobId), replace, from);
      jobError = { jobId, error: asError(error) };
    } finally {
      if (opening?.end.signal === signal) opening = null;
    }
  }

  async function cancelJob(job: JobSummaryDto): Promise<void> {
    if (!job.jobId) return;
    mutationError = null;
    try { await daemonApi.cancelJob(job.jobId); }
    catch (error) { mutationError = asError(error); }
  }

  async function deleteSubmission(job: JobSummaryDto): Promise<boolean> {
    if (!canDeleteSubmission(job) || deletingSubmissionIds.has(job.display.submissionId!)) return false;
    deletingSubmissionIds = new Set([...deletingSubmissionIds, job.display.submissionId!]);
    mutationError = null;
    try {
      await daemonApi.deleteSubmission(job.display.submissionId!);
      for (const list of Object.values(jobLists)) list.afterArchive(job.display.submissionId!);
      return true;
    } catch (error) { mutationError = asError(error); return false; }
    finally { deletingSubmissionIds = new Set([...deletingSubmissionIds].filter((id) => id !== job.display.submissionId)); }
  }

  async function removeActiveSearch(): Promise<void> {
    const job = activeSearchJob;
    const action = activeSearchAction;
    if (!job || !action || removingSearch) return;
    removingSearch = true;
    try {
      if (action === 'cancel') await cancelJob(job);
      else await deleteOpenedSubmission(job);
    } finally { removingSearch = false; }
  }

  async function deleteOpenedSubmission(job: JobSummaryDto): Promise<void> {
    const started = entry.address, tab = jobsTab;
    if (!await deleteSubmission(job)) return;
    if (entry.address === started) goBack();
    else if (returnTo[tab] === started) returnTo[tab] = jobsListPath(tab);
  }

  // The transfer stream supplies its own snapshot. On a still-connected socket
  // it can refresh the visible rows while the daemon overview catches up.
  let transferStreamReady = $derived(documentVisible && (liveStatus === 'connected'
    || (liveStatus === 'connecting' && liveClient.canObserve)));
  $effect(() => {
    if (transferStreamReady && transferDirection) return transferTimeline.observe(transferDirection);
    transferTimeline.stop();
  });

  function selectBrowseUser(username: string): void {
    if (userBrowser.username !== username) {
      userBrowser = userBrowserSession(username, true);
      saveUserBrowserUsername(username);
    }
  }

  // Any slsk:// link in the app (chats, descriptions) opens its app address:
  // a profile, or shares filtered to the linked folder or file. Modified clicks
  // keep the browser's own handling.
  function openSoulseekLink(event: MouseEvent): void {
    if (event.defaultPrevented || event.button !== 0 || event.ctrlKey || event.metaKey || event.shiftKey || event.altKey) return;
    const link = event.target instanceof Element ? event.target.closest('a[href^="slsk://" i]') : null;
    const path = link ? soulseekLinkPath(link.getAttribute('href') ?? '') : null;
    if (!path) return;
    event.preventDefault();
    go(path);
  }

  const userActions: UserLinkActions = {
    profile: username => go(userPath('user', username)),
    shares: username => go(userPath('shares', username)),
    message: username => go(chatPath(username)),
  };

  /** A username opens in the view the page shows; a slsk:// link opens what it links to. */
  function submitUserLookup(text: string, view: UserBrowseView): void {
    const query = text.trim();
    if (!isSoulseekLink(query)) {
      if (!query) return;
      go(userPath(view, query));
      return;
    }
    const path = soulseekLinkPath(query);
    if (!path) {
      notify({ key: 'soulseek-link', tone: 'error', title: 'Not a Soulseek link', details: ['Links look like slsk://user/folder/'] });
      return;
    }
    userLookup = parseSoulseekLink(query)!.username;
    go(path);
  }

  // A link typed into the search bar continues in the Users page's field.
  function continueLinkInUsers(text: string): void {
    userLookup = text;
    userLookupFocus = true;
    navigate('users');
  }

  /** Leaves a job page for where it was opened from, or for its list. Its navigation entry no longer returns to it. */
  function goBack(): void {
    const list = jobsListPath(jobsTab);
    returnTo[jobsTab] = list;
    // A job it leads back to is read again, as it may have changed or be gone.
    openedDownload = null;
    if (origin) go(origin.path, false, origin.from);
    else go(list);
  }

  function asError(error: unknown): Error {
    return error instanceof Error ? error : new Error(String(error));
  }

  // Resolve the initial route before mounting a page. Deep links must not
  // briefly mount Overview and issue an analytics request only to abort it.
  arrive();
</script>

<svelte:document onclick={openSoulseekLink} />

<AppShell activePage={navigationPage} markedPage={route.page === 'job' && openedFromWishlist(origin) ? 'wishlists' : navigationPage} wishlistOpen={route.page === 'wishlists' && route.wishlistId !== null} {liveStatus} {liveState} {search} {searchBusy} onnavigate={navigate} onsearchchange={(value) => (search = value)} onsearchsubmit={(value) => { if (!searchBusy) search = { ...value }; void submit(value); }} ondownloadrequest={composeSearchDownload} onlink={continueLinkInUsers}>
  {#if showSetup || ignoredSettings.length > 0}
    <div class="page setup-notice" id="setup-notice">
      {#if ignoredSettings.length > 0}
        <Notice variant="degraded" ondismiss={() => void removeIgnoredSettings()}>
          Some of your saved settings no longer apply. {ignoredSettings.join(' ')}{#if ignoredSettingsError}{' '}{ignoredSettingsError}{/if}
        </Notice>
      {/if}
      {#if showSetup}<Notice variant={daemonRestart.active ? 'loading' : 'degraded'}>
        <span class="notice-action">
          <span>{daemonRestart.active ? 'Restarting Sockseek…' : setup !== 'account' ? `Restart Sockseek to connect to Soulseek.${downloadFolderMissing ? ' Also choose a download folder.' : ''}`
            : downloadFolderMissing ? 'Enter your Soulseek username and password, and choose a download folder.'
            : 'Enter your Soulseek username and password to connect.'}{#if setup === 'restart' && daemonRestart.error}{' '}{daemonRestart.error}{/if}</span>
          {#if setup === 'account'}<button class="button" type="button" onclick={() => go(settingsPath('soulseek-account-and-session'))}>Open settings</button>
          {:else}<button class="button" id="setup-restart" type="button" disabled={daemonRestart.active} onclick={() => void restartDaemon()}>Restart</button>{/if}
        </span>
      </Notice>{/if}
    </div>
  {/if}
  {#if route.page === 'job' && jobError?.jobId === route.jobId}
    <section class="page page-search redesigned-search-page">
      <div class="resource-state-notice unavailable blocking" role="alert" data-testid="job-unavailable"><span class="resource-state-dot"></span><span class="resource-state-copy"><strong>Job unavailable</strong><small>{jobError.error.message}</small></span><button class="button" type="button" onclick={loadPage}>Retry</button><button class="button" type="button" onclick={goBack}>{origin ? `Back to ${origin.label}` : 'Back to jobs'}</button></div>
    </section>
  {:else if route.page === 'job' && openedDownload?.jobId === route.jobId}
    <LazyView view={automaticDetail}>
      {#snippet children(AutomaticJobDetail)}
        <AutomaticJobDetail jobId={route.jobId} initialDetail={openedDownload?.detail} {userActions}
          connected={liveStatus === 'connected' && documentVisible}
          {liveStatus} visible={documentVisible}
          {observeJobs} observeJobList={(scope, next, error) => liveClient.observeJobList(scope, next, error)}
          {origin} {here} onback={goBack} listLabel={jobsListLabel} oncompose={(start, wishlist) => compose(start, wishlist, origin)}
          onsearch={(draft, from) => void submit(draft, from)} onopenjob={(job, from, options) => void openJob(job, from, options)}
          ondelete={(job) => void deleteOpenedSubmission(job)}
          deletingSubmissions={deletingSubmissionIds} deleteError={mutationError} />
      {/snippet}
    </LazyView>
  {:else if searchShown && !deferredRender}
    <LazyView view={searchResults}>
      {#snippet children(SearchResults)}
        <SearchResults
          {userActions}
          {configurationRevision}
          daemonOffline={liveStatus === 'offline'}
          connected={documentVisible && liveStatus === 'connected'}
          viewState={searchState}
          liveJob={activeLiveJob}
          liveJobError={searchJobError}
          removeAction={activeSearchAction}
          removePending={removingSearch}
          actionError={mutationError}
          onremove={() => void removeActiveSearch()}
          searchAgainAvailable={canRerunSearch}
          searchAgainPending={rerunningSearch}
          isselected={(ref, parentRef) => {
            // Controller queries must react to each published selection snapshot.
            searchState;
            return searchController.isSelected(ref, parentRef);
          }}
          selectedCount={selectedSearchCount}
          onbeginrange={(additive) => searchController.beginRange(additive)}
          ontoggle={(ref, selected, parentRef) => searchController.toggle(ref, selected, parentRef)}
          onselectfolder={(ref, path, selected, includeFiltered) => searchController.toggleDirectoryPath(ref, path, selected, includeFiltered)}
          isfolderselected={(directoryRef, relativePath, filtered) => {
            searchState;
            return searchController.isDirectoryPathSelected(directoryRef, relativePath, filtered);
          }}
          onselectall={(selected) => searchController.selectAll(selected)}
          ondownload={(options) => searchController.commit(options)}
          ondownloadonly={(target, options) => searchController.commitOnly(target, options)}
          ondownloadedgroups={(id, request, signal) => daemonApi.getSearchViewDownloadedGroups(id, request, signal)}
          onresolvesettings={(options) => searchController.resolveSelectionSettings(options)}
          oncheckrevision={(id, revision, signal) => daemonApi.getSearchViewRevisionLifetime(id, revision, signal)}
          onloaddefinition={loadDefinition}
          onrefine={(request, resetSelection) => searchController.refine(request, resetSelection)}
          onsort={(order) => searchController.sort(order)}
          onloadmore={() => void searchController.loadMore()}
          onretry={() => { searchJobRetry++; void searchController.refresh(true); }}
          onloaddirectory={(ref) => void searchController.loadDirectoryFiles(ref)}
          onretrievedirectory={(ref) => void searchController.retrieveDirectory(ref)}
          onopenoptions={(ref) => void searchController.openGroupOptions(ref)}
          onstepoption={(ref, direction) => void searchController.stepGroupOption(ref, direction)}
          oncloseoptions={() => searchController.closeGroupOptions()}
          onfilteroptions={(text) => void searchController.filterGroupOptions(text)}
          onloadoptions={() => void searchController.loadMoreGroupOptions()}
          onchooseoption={(ref, option) => searchController.chooseGroupOption(ref, option)}
          ontogglealbumfile={(groupRef, fileRefs, selected) => searchController.toggleAlbumGroupFile(groupRef, fileRefs, selected)}
          onopendownload={(id) => void openJob(id, here(jobName(searchState.job) ?? 'Search results'))}
          onback={goBack} backLabel={origin?.label ?? jobsListLabel}
          onsearchagain={() => void rerunActiveSearch()}
          onsearch={(draft) => void submit(draft, origin)}
          onviewmode={(mode, refinement, folderOf) => {
            const job = activeSearchJob;
            if (!job?.jobId) return;
            setAddress(jobPath(job.jobId, mode), false, origin);
            void openJob(job, origin, { refinement, folderOf });
          }}
        />
      {/snippet}
    </LazyView>
  {:else if route.page === 'job'}
    <section class="page page-search redesigned-search-page">
      <LoadingIndicator label="Opening job" blocking delayMs={deferredRender ? RENDER_SPINNER_DELAY_MS : 0} />
    </section>
  {:else if transferDirection}
    {#key transferDirection}
      {@const direction = transferDirection}
      {@const timeline = transferTimeline.timeline[direction]}
      <TransfersPage
        {direction}
        totals={timeline.totals}
        deferred={deferredRender}
        ondownloadsview={direction === 'download' ? showDownloadsView : undefined}
        readTransfer={transferTimeline.rows[direction].read}
        items={timeline.items}
        coverage={timeline.coverage}
        summaries={timeline.summaries}
        summaryCoverage={timeline.summaryCoverage}
        summaryError={timeline.summaryError}
        nextCursor={timeline.cursor}
        loading={timeline.loading}
        daemonOffline={liveStatus === 'offline'}
        error={timeline.error}
        onexpandgroup={(username, groupRef, shown) => transferTimeline.expandGroup(direction, username, groupRef, shown)}
        expandingGroups={transferTimeline.expandingGroups[direction]}
        onloadmore={() => void transferTimeline.load(direction)}
        onchanged={() => transferTimeline.afterMutation(direction)}
        onretrysummaries={() => transferTimeline.load(direction, true)}
        filter={transferTimeline.filters[direction]}
        appliedFilter={timeline.filterText}
        onfilter={(text) => transferTimeline.setFilter(direction, text)}
        {userActions}
      />
    {/key}
  {:else if listTab}
    {#key listTab}
      {@const jobList = jobLists[listTab]}
      <JobsList
        tab={listTab} ondownloadsview={showDownloadsView} onsearchesview={(view) => { if (view === 'wishlists') navigate('wishlists'); }} position={jobList}
        connected={liveStatus === 'connected' && documentVisible}
        {observeJobs}
        onnew={() => compose(null)}
        jobs={jobList.items}
        linkedResults={jobList.linkedResults}
        loading={jobList.loading || liveStatus === 'connecting' || liveStatus === 'reconnecting'}
        daemonOffline={liveStatus === 'offline'}
        hasMore={Boolean(jobList.cursor)}
        error={jobList.error ?? (liveStatus === 'offline' || liveStatus === 'failed' ? liveError : null)}
        actionError={mutationError}
        onretry={() => jobList.refresh()}
        onopen={(job, detail) => void openJob(job, null, { detail })}
        oncancel={(job) => void cancelJob(job)}
        ondelete={(job) => void deleteSubmission(job)}
        deletingSubmissions={deletingSubmissionIds}
        onloadmore={() => jobList.loadMore()}
      />
    {/key}
  {:else if route.page === 'users'}
    {@const { view } = route}
    {@const changeView = (next: UserBrowseView) => go(userPath(next, userBrowser.username))}
    {#snippet lookup()}
      <UserLookup bind:value={userLookup} {view} focus={userLookupFocus} onfocused={() => (userLookupFocus = false)} onsubmit={(text) => submitUserLookup(text, view)} />
    {/snippet}
    {#if userBrowser.username}
      {#key userBrowser}
        <LazyView view={usersPage}>
          {#snippet children(UsersPage)}
            <UsersPage {configurationRevision} session={userBrowser} {lookup} {documentVisible} {view} onviewchange={changeView} {liveStatus} soulseekReady={liveState.daemon?.soulseekClient.isReady ?? false} {liveClient} onmessageuser={userActions.message} {userActions} onopenjob={(id) => void openJob(id, here(userBrowser.username || 'Users'))} onleavelink={() => go(userPath(view, userBrowser.username), true)} />
          {/snippet}
        </LazyView>
      {/key}
    {:else}
      <section class="page user-browser-page">
        <header class="page-heading user-browser-heading">
          <div class="page-heading-title">
            <h1>Users</h1>
            <!-- What a looked-up user opens in, as on the page of a user. -->
            <div class="page-heading-tabs">
              <PageTabs variant="segmented" id="user-view" label="User" value={view} onchange={changeView}
                items={[{ id: 'user', label: 'Profile' }, { id: 'shares', label: 'Files' }]} />
            </div>
            {@render lookup()}
          </div>
        </header>
        <EmptyState title="No user selected" detail="Search for a user by name." />
      </section>
    {/if}
  {:else if route.page === 'wishlists'}
    <LazyView view={wishlistsPage}>
      {#snippet children(WishlistsPage)}
        <WishlistsPage wishlistId={route.wishlistId} revision={Number(liveState.daemon?.wishlists?.revision ?? 0)}
          connected={liveStatus === 'connected' && documentVisible} {observeJobs}
          searchCompletions={liveState.daemon?.searchCompletions ?? null}
          onselect={selectWishlist} onsearchesview={(view) => { if (view === 'history') navigate('searches'); }}
          onopenjob={(job, wishlist) => void openJob(job, { path: wishlistPath(wishlist.wishlistId), label: wishlist.settings.name, from: null })}
          oncompose={compose} />
      {/snippet}
    </LazyView>
  {:else if route.page === 'chat'}
    <LazyView view={chatPage}>
      {#snippet children(ChatPage)}
        <ChatPage drafts={chatDrafts} {liveClient} {liveStatus} runtime={liveState.daemon?.chat} {userActions} initialUsername={route.username} />
      {/snippet}
    </LazyView>
  {:else if route.page === 'settings'}
    <LazyView view={settingsPage}>
      {#snippet children(SettingsPage)}
        <SettingsPage daemon={liveState.daemon} {workActive} category={route.category} focus={route.focus}
          oncategorychange={category => go(settingsPath(category), true)} />
      {/snippet}
    </LazyView>
  {:else if route.page === 'system'}
    <LazyView view={systemPage}>
      {#snippet children(SystemPage)}
        <SystemPage daemon={liveState.daemon} {liveStatus} {liveClient} tab={route.tab}
          {workActive} ontabchange={tab => go(systemPath(tab))} />
      {/snippet}
    </LazyView>
  {:else}
    <Overview liveStatus={liveStatus} terminalTransferCommitRevision={liveState.daemon?.terminalTransferCommitRevision ?? null} activity={liveState.activitySummary} {userActions} />
  {/if}
</AppShell>
<ContextMenu />

<ConfigurationDialog configuration={liveState.daemon?.configuration} epoch={liveState.epoch} {workActive} quietRestart={route.page === 'system' || route.page === 'settings' || setup !== null} />

{#if composer}
  {#key composer}
    <NewJobComposer connected={liveStatus === 'connected' && documentVisible} start={composer.start} wishlist={composer.wishlist} indexRelations={liveState.daemon?.indexRelations ?? null} searchCompletions={liveState.daemon?.searchCompletions ?? null}
      onclose={() => composer = null}
      onsaved={() => { composer = null; if (route.page === 'job') goBack(); }}
      oncommittingchange={(pending) => (composingJobCommitPending = pending)}
      onstarted={(rootJobId) => showDownload(rootJobId, composer!.from)}
      onreplaced={(job) => { const { from } = composer!; composer = null; if (route.page === 'job') void openJob(job, from); }} />
  {/key}
{/if}
