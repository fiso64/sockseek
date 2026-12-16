<script lang="ts">
  import { untrack } from 'svelte';
  import Icon from '../../components/Icon.svelte';
  import EmptyState from '../../components/EmptyState.svelte';
  import LoadingIndicator from '../../components/LoadingIndicator.svelte';
  import PageTabs from '../../components/PageTabs.svelte';
  import RelativeTime from '../../components/RelativeTime.svelte';
  import SplitButton from '../../components/SplitButton.svelte';
  import WishlistAddBar from './WishlistAddBar.svelte';
  import WishlistSettings from './WishlistSettings.svelte';
  import WrongDownloadDialog from '../jobs/WrongDownloadDialog.svelte';
  import JobRow from '../jobs/JobRow.svelte';
  import MenuButton from '../../components/MenuButton.svelte';
  import { daemonApi } from '../../api/client';
  import type { DaemonLiveClient } from '../../api/live';
  import { RunningJobs } from '../jobs/job-list.svelte';
  import Submenu from '../../components/Submenu.svelte';
  import type { JobSummaryDto, Schema } from '../../api/types';
  import { formatCount } from '../../app/format';
  import { phoneLayout } from '../../app/phone.svelte';
  import { randomUUID } from '../../app/uuid';
  import { searchesViews, type SearchesView } from '../../app/navigation';
  import { jobName } from '../jobs/kind';
  import { newJobStartFromRerun, type NewJobStart, type WishlistTarget } from '../jobs/submission';

  type Wishlist = Schema<'WishlistDto'>;
  type Item = Schema<'WishlistItemDto'>;

  let { wishlistId, revision, connected, searchCompletions, observeJobs, onselect, onsearchesview, onopenjob, oncompose }: {
    /** The wishlist the address names; without one the first is shown beside the list. */
    wishlistId: string | null;
    /** Changes whenever a wishlist or one of its items does. */
    revision: number;
    connected: boolean;
    searchCompletions: Schema<'SearchCompletionsStateDto'> | null;
    observeJobs: DaemonLiveClient['observeJobs'];
    onselect: (wishlistId: string | null, replace?: boolean) => void;
    onsearchesview: (view: SearchesView) => void;
    onopenjob: (job: JobSummaryDto, wishlist: Schema<'WishlistDto'>) => void;
    /** Opens the automatic download dialog to add an item or edit one. */
    oncompose: (target: WishlistTarget, start: NewJobStart | null) => void;
  } = $props();

  // Phones show the list or one wishlist, never both.
  let wishlists = $state.raw<Wishlist[] | null>(null);
  let items = $state.raw<{ wishlistId: string; rows: Item[] } | null>(null);
  let error = $state<Error | null>(null);
  let itemsError = $state<Error | null>(null);
  let actionError = $state<Error | null>(null);
  let selected = $derived(wishlists?.find(wishlist => wishlist.wishlistId === wishlistId)
    ?? (wishlistId || phoneLayout.current ? null : wishlists?.[0]) ?? null);
  let selectedId = $derived(selected?.wishlistId ?? null);
  // Adding and removing show at once: an added item until the daemon lists it, a removed one until it no longer does.
  let added = $state.raw<Item[]>([]);
  let removed = $state.raw<ReadonlySet<string>>(new Set());
  let rows = $derived.by(() => {
    if (!items || items.wishlistId !== selectedId) return null;
    const listed = new Set(items.rows.map(item => item.itemId));
    return [...added.filter(item => item.wishlistId === selectedId && !listed.has(item.itemId)), ...items.rows]
      .filter(item => !removed.has(item.itemId));
  });
  let searchOnly = $derived(selected?.settings.onFound === 'SearchOnly');
  // What is new comes first, then what is still looked for, then what is done; each keeps
  // its newest-first order. Headed only when there is more than one kind to tell apart.
  let itemSections = $derived.by(() => {
    const groups = [
      { id: 'new', title: searchOnly ? 'New results' : 'Newly downloaded', rows: (rows ?? []).filter(item => item.hasNews) },
      { id: 'remaining', title: 'Remaining', rows: (rows ?? []).filter(item => !item.hasNews && item.state === 'Waiting') },
      { id: 'done', title: searchOnly ? 'Found' : 'Downloaded', rows: (rows ?? []).filter(item => !item.hasNews && item.state !== 'Waiting') },
    ].filter(group => group.rows.length);
    return groups.map(group => ({ ...group, headed: groups.length > 1 }));
  });
  let settings = $state<{ wishlist: Wishlist | null } | null>(null);
  let wrong = $state<Item | null>(null);
  let running = $state<string | null>(null);
  // The add bar starts as the last item was added, until another kind is chosen for this wishlist.
  // The add button opens the bar in its place, for this wishlist.
  let addingTo = $state<string | null>(null);
  let adding = $derived(addingTo != null && addingTo === selectedId);
  let addModeChosen = $state<{ wishlistId: string; mode: 'track' | 'album' } | null>(null);
  let addMode = $derived.by((): 'track' | 'album' => {
    if (addModeChosen?.wishlistId === selectedId) return addModeChosen.mode;
    const last = (rows ?? []).filter(item => item.request.job.kind !== 'Extract')
      .reduce<Item | null>((latest, item) => !latest || item.addedAtUtc > latest.addedAtUtc ? item : latest, null);
    return last?.request.job.kind === 'Song' ? 'track' : 'album';
  });

  function addItem(request: Schema<'WishlistItemRequestDto'>): void {
    const wishlist = selected!;
    const item: Item = { itemId: randomUUID(), wishlistId: wishlist.wishlistId, request, state: 'Waiting', hasNews: false,
      checking: wishlist.settings.searchOnAdd ?? true, addedAtUtc: new Date().toISOString() };
    const settle = () => { added = added.filter(other => other.itemId !== item.itemId); };
    actionError = null;
    added = [item, ...added];
    daemonApi.addWishlistItem(wishlist.wishlistId, request, { itemId: item.itemId }).then(saved => {
      // The list may not have been read again yet: the item stays, now as the daemon has it.
      if (items?.wishlistId === saved.wishlistId && !items.rows.some(other => other.itemId === saved.itemId))
        items = { wishlistId: saved.wishlistId, rows: [saved, ...items.rows] };
      settle();
    }, cause => { settle(); actionError = failed(cause); });
  }

  function removeItem(item: Item): void {
    actionError = null;
    removed = new Set(removed).add(item.itemId);
    daemonApi.deleteWishlistItem(item.itemId).catch(cause => {
      const still = new Set(removed);
      still.delete(item.itemId);
      removed = still;
      actionError = failed(cause);
    });
  }

  function failed(cause: unknown): Error {
    return cause instanceof Error ? cause : new Error(String(cause));
  }

  $effect(() => {
    revision;
    if (!connected) return;
    const abort = new AbortController();
    daemonApi.getWishlists(abort.signal).then(next => {
      if (abort.signal.aborted) return;
      wishlists = next;
      error = null;
      // A wishlist that no longer exists gives way to the list.
      if (wishlistId && !next.some(wishlist => wishlist.wishlistId === wishlistId)) onselect(null, true);
    }, cause => { if (!abort.signal.aborted) error = failed(cause); });
    return () => abort.abort();
  });

  $effect(() => {
    revision;
    const id = selectedId;
    if (!connected || !id) return;
    const abort = new AbortController();
    daemonApi.getWishlistItems(id, abort.signal).then(next => {
      if (abort.signal.aborted) return;
      items = { wishlistId: id, rows: next };
      itemsError = null;
      // Opening a wishlist clears its count; each item stays marked until it is opened itself.
      if (untrack(() => selected?.newCount)) void daemonApi.markWishlistSeen(id).catch(() => {});
    }, cause => { if (!abort.signal.aborted) itemsError = failed(cause); });
    return () => abort.abort();
  });

  // Runs still in progress report their own progress; the list provides their first value.
  const runningJobs = new RunningJobs();
  const shown = (item: Item): JobSummaryDto | null => {
    const job = item.result ?? item.job ?? null;
    // Once the list says a run has ended, its last live report is out of date.
    return job && (job.lifecycle.lifecycleState === 'Terminal' ? job : runningJobs.rows.get(job.jobId) ?? job);
  };
  const activeJobIds = $derived((rows ?? []).map(item => item.result ?? item.job)
    .filter(job => job && job.lifecycle.lifecycleState !== 'Terminal').map(job => job!.jobId).sort().join(','));
  $effect(() => {
    const ids = activeJobIds ? activeJobIds.split(',') : [];
    if (!connected || !ids.length) return;
    return untrack(() => runningJobs.observe(observeJobs, ids));
  });

  /** Counts only: what the wishlist does with its items is in its settings. */
  function summary(wishlist: Wishlist): string {
    const count = `${formatCount(wishlist.itemCount)} ${wishlist.itemCount === 1 ? 'item' : 'items'}`;
    // "Remaining" says something only once part of the wishlist was found.
    return wishlist.waitingCount && wishlist.waitingCount !== wishlist.itemCount
      ? `${count} · ${formatCount(wishlist.waitingCount)} remaining` : count;
  }

  const sections = $derived.by(() => {
    const all = wishlists ?? [];
    const searching = all.filter((wishlist) => wishlist.settings.onFound === 'SearchOnly');
    const downloading = all.filter((wishlist) => wishlist.settings.onFound !== 'SearchOnly');
    if (!searching.length || !downloading.length) return all.length ? [{ title: 'Wishlists', wishlists: all }] : [];
    return [{ title: 'Download wishlists', wishlists: downloading }, { title: 'Search-only wishlists', wishlists: searching }];
  });

  function listLine(wishlist: Wishlist): string {
    const parts = [
      wishlist.settings.automatic ? 'Auto' : 'Manual',
      ...(wishlist.newCount ? [`${formatCount(wishlist.newCount)} new`] : []),
      !wishlist.itemCount ? 'Empty' : !wishlist.waitingCount ? `${formatCount(wishlist.itemCount)} found`
        : wishlist.waitingCount === wishlist.itemCount ? `${formatCount(wishlist.itemCount)} ${wishlist.itemCount === 1 ? 'item' : 'items'}`
        : `${formatCount(wishlist.waitingCount)} remaining`,
    ];
    return parts.join(' · ');
  }

  function itemTitle(item: Item): string {
    const job = item.request.job;
    const named = job.kind === 'Song' ? [job.songQuery.artist, job.songQuery.title]
      : job.kind === 'Album' ? [job.albumQuery.artist, job.albumQuery.album] : [];
    return named.filter(Boolean).join(' — ') || jobName(item.job) || (job.kind === 'Extract' && job.input) || 'Uploaded file';
  }

  function itemMark(item: Item): { word: string; tone: string } {
    const kind = item.request.job.kind;
    return kind === 'Song' ? { word: 'TRACK', tone: 'song' } : kind === 'Album' ? { word: 'ALBUM', tone: 'album' } : { word: 'IMPORT', tone: 'import' };
  }

  /**
   * The label a row shows. A run in progress speaks for itself; otherwise a download
   * stays downloaded, and rows with nothing to report show none.
   */
  function itemStatus(item: Item, job: JobSummaryDto | null): { label: string; tone: string } | null | undefined {
    if (job && job.lifecycle.lifecycleState !== 'Terminal') return undefined;
    if (item.checking) return { label: 'Searching', tone: 'searching' };
    return !searchOnly && (item.state === 'Fulfilled' || item.hasNews) ? { label: 'Downloaded', tone: 'complete' } : null;
  }

  // An uploaded file is kept as its text, which the dialog cannot show.
  const editable = (item: Item) => !(item.request.job.kind === 'Extract' && item.request.job.inputText);
  // A wrong download is one this wishlist chose and fetched itself.
  const canBeWrong = (item: Item) => !searchOnly && item.state === 'Fulfilled' && item.request.job.kind !== 'Extract'
    && item.job?.lifecycle.lifecycleState === 'Terminal';

  function edit(item: Item, wrong?: NewJobStart['wrong']): void {
    oncompose({ wishlist: selected!, itemId: item.itemId }, { ...newJobStartFromRerun({ job: item.request.job,
      profileNames: [...(item.request.profileNames ?? [])], downloadSettings: item.request.job.downloadSettings }), wrong });
  }

  async function act(action: () => Promise<unknown>): Promise<void> {
    actionError = null;
    try { await action(); }
    catch (cause) { actionError = failed(cause); }
  }

  async function runNow(): Promise<void> {
    const id = selectedId!;
    running = id;
    await act(() => daemonApi.runWishlist(id));
    if (running === id) running = null;
  }
</script>

<section class="page chat-page wishlists-page">
  <!-- Without wishlists there is no list to show: the page is one invitation to create the first. -->
  <div class="chat-layout wishlists-layout" class:thread-open={Boolean(wishlistId)} class:empty={!wishlists?.length}>
    <aside class="chat-sidebar" aria-label="Wishlists">
      <!-- Phones reach wishlists from Searches, as its second view. -->
      <header class="page-heading jobs-list-heading wishlists-phone-heading">
        <div class="page-heading-title">
          <h1>Searches</h1>
          <div class="page-heading-tabs">
            <PageTabs variant="segmented" id="wishlists-searches-view" label="Searches" value="wishlists" onchange={onsearchesview} items={searchesViews} />
          </div>
        </div>
      </header>
      <!-- Grouped by what they do with their items, when there is more than one kind to tell apart. -->
      {#each sections as section, index (section.title)}
      <section class="chat-sidebar-section">
        <header class="chat-section-heading"><span>{section.title}</span></header>
        <div class="chat-destination-list">
          {#each section.wishlists as wishlist (wishlist.wishlistId)}
            <button type="button" class="choice chat-destination room" data-testid="wishlist-open" class:active={wishlist.wishlistId === selectedId}
              aria-current={wishlist.wishlistId === selectedId ? 'page' : undefined} onclick={() => onselect(wishlist.wishlistId)}>
              <span class="chat-destination-copy"><strong>{wishlist.settings.name}</strong><small>{listLine(wishlist)}</small></span>
              {#if wishlist.newCount > 0}<span class="unread-count">{wishlist.newCount}</span>{/if}
            </button>
          {/each}
          {#if index === sections.length - 1}
          <button type="button" class="button quiet wishlist-new-button" data-testid="wishlist-new" disabled={!connected}
            onclick={() => (settings = { wishlist: null })}><span>+</span> New wishlist</button>
          {/if}
        </div>
      </section>
      {/each}
    </aside>

    <div class="wishlist-items">
      {#if error && !wishlists}
        <div class="resource-state-notice unavailable blocking" role="alert"><span class="resource-state-dot"></span><span class="resource-state-copy"><strong>Wishlists unavailable</strong><small>{error.message}</small></span></div>
      {:else if !wishlists}
        <LoadingIndicator label="Loading wishlists" blocking />
      {:else if !wishlists.length}
        <div class="wishlist-invitation">
          <EmptyState class="" title="No wishlists yet" detail="A wishlist keeps looking for music that nobody shares yet, and gets it once someone does." />
          <button type="button" class="button tinted action-button new-job-button" data-testid="wishlist-new" disabled={!connected}
            onclick={() => (settings = { wishlist: null })}><span>+</span> New wishlist</button>
        </div>
      {:else if selected}
        <!-- Adding lives in the heading: the button gives way to the bar.
             Phones lay the heading out as rows: the name with its actions, the summary with Add and Run now, then the bar. -->
        <header class="page-heading wishlist-heading">
          <div class="wishlist-heading-title">
            <button type="button" class="button quiet wishlist-back-button" aria-label="All wishlists" onclick={() => onselect(null)}><Icon name="arrow-left" /></button>
            <h2>{selected.settings.name}</h2>
            <span class="page-summary" data-testid="page-summary">{summary(selected)}</span>
          </div>
          {#if adding}
            <WishlistAddBar mode={addMode} {searchCompletions} disabled={!connected}
              onmode={(mode) => (addModeChosen = { wishlistId: selectedId!, mode })} onadd={addItem}
              more={!searchOnly} onmore={(start) => { addingTo = null; oncompose({ wishlist: selected! }, start); }} onclose={() => (addingTo = null)} />
          {:else if rows?.length}
            <span class="wishlist-add-button">{@render add()}</span>
          {/if}
          <div class="wishlist-heading-actions quiet-buttons">
            <button type="button" class="button action-button wishlist-run-button" data-testid="wishlist-run" disabled={!connected || running === selectedId || !selected.itemCount} onclick={() => void runNow()}>Run now</button>
            <button type="button" class="button action-button wishlist-settings-button" data-testid="wishlist-settings-open" aria-label="Wishlist settings" title="Wishlist settings"
              disabled={!connected} onclick={() => (settings = { wishlist: selected })}><Icon name="settings" /></button>
          </div>
        </header>
        {#if actionError}<div class="resource-state-notice unavailable" role="alert"><strong>Wishlist action failed</strong><span>{actionError.message}</span></div>{/if}
        {#if !rows && itemsError}
          <div class="resource-state-notice unavailable blocking" role="alert"><span class="resource-state-dot"></span><span class="resource-state-copy"><strong>Items unavailable</strong><small>{itemsError.message}</small></span></div>
        {:else if !rows}
          <LoadingIndicator label="Loading items" blocking />
        {:else}
          {#if !rows.length}
            <div class="wishlist-invitation">
              <EmptyState class="" title="Nothing on this wishlist yet" detail={searchOnly ? 'Add the songs and albums to look for.' : 'Add songs, albums or a playlist to look for.'} />
              {#if !adding}{@render add()}{/if}
            </div>
          {/if}
          {#each itemSections as section (section.id)}
          <section class="wishlist-item-section" data-testid={`wishlist-section-${section.id}`}>
          {#if section.headed}<header class="job-section-heading"><h3>{section.title}</h3><span>{formatCount(section.rows.length)}</span></header>{/if}
          <div class="search-history-list separate">
            {#each section.rows as item (item.itemId)}
              {@const job = shown(item)}
              {@const title = itemTitle(item)}
              <!-- With nothing found there is nothing to open: the row opens the item itself. -->
              <JobRow {job} transfer={runningJobs.transfer(job?.jobId)} separate
                entry={{ title, mark: itemMark(item), testId: 'wishlist-item', state: item.state, status: itemStatus(item, job),
                  unseen: item.hasNews, hideOutcome: searchOnly || item.state === 'Fulfilled', openable: editable(item),
                  note: item.state === 'Waiting' && item.lastCheckedAtUtc && !item.checking && item.request.job.kind === 'Extract' ? 'items still missing' : undefined,
                  open: () => {
                    if (!job) { if (editable(item)) edit(item); return; }
                    if (item.hasNews) void daemonApi.markWishlistItemSeen(item.itemId).catch(() => {});
                    onopenjob(job, selected!);
                  } }}
                oncancel={(running) => void act(() => daemonApi.cancelJob(running.jobId))}>
                {#snippet lead()}
                  {#if item.state === 'Fulfilled' && item.foundAtUtc}<span>downloaded <RelativeTime timestamp={item.foundAtUtc} lowercase /></span>{:else if item.lastCheckedAtUtc}<span>searched <RelativeTime timestamp={item.lastCheckedAtUtc} lowercase /></span>{:else}<span>added <RelativeTime timestamp={item.addedAtUtc} lowercase /></span>{/if}
                {/snippet}
                {#snippet actions()}
                  {@const others = (wishlists ?? []).filter(wishlist => wishlist.wishlistId !== item.wishlistId)}
                  <MenuButton label={`More for ${title}`} icon="more" class="button quiet search-history-remove" menuClass="wishlist-item-menu" testId="wishlist-item-menu">
                    {#snippet children(close)}
                      <button type="button" role="menuitem" class="menu-item" data-testid="wishlist-item-run" disabled={item.checking || !connected}
                        onclick={() => { close(); void act(() => daemonApi.runWishlistItem(item.itemId)); }}>Run now</button>
                      {#if editable(item)}
                        <button type="button" role="menuitem" class="menu-item" data-testid="wishlist-item-edit" onclick={() => { close(); edit(item); }}>Edit…</button>
                      {/if}
                      {#if canBeWrong(item)}
                        <button type="button" role="menuitem" class="menu-item" data-testid="wishlist-item-wrong" disabled={!connected} onclick={() => { close(); wrong = item; }}>Wrong download…</button>
                      {/if}
                      {#if others.length}
                        <Submenu label="Move to" testId="wishlist-item-move">
                          {#each others as wishlist (wishlist.wishlistId)}
                            <button type="button" role="menuitem" class="menu-item" disabled={!connected}
                              onclick={() => { close(); void act(() => daemonApi.moveWishlistItem(item.itemId, wishlist.wishlistId)); }}>{wishlist.settings.name}</button>
                          {/each}
                        </Submenu>
                      {/if}
                    {/snippet}
                  </MenuButton>
                {/snippet}
                {#snippet remove()}
                  <button type="button" data-testid="wishlist-item-remove" class="button quiet danger search-history-remove" aria-label={`Remove ${title}`} title="Remove from wishlist"
                    disabled={!connected} onclick={() => removeItem(item)}><Icon name="trash" /></button>
                {/snippet}
              </JobRow>
            {/each}
          </div>
          </section>
          {/each}
        {/if}
      {/if}
    </div>
  </div>
</section>


{#if settings}
  {#key settings}
    <WishlistSettings wishlist={settings.wishlist} onclose={() => (settings = null)}
      onsaved={(saved) => {
        const created = !settings?.wishlist;
        settings = null;
        // Shown as saved at once; the daemon's list follows.
        wishlists = created ? [...(wishlists ?? []), saved] : (wishlists ?? []).map(wishlist => wishlist.wishlistId === saved.wishlistId ? { ...wishlist, settings: saved.settings } : wishlist);
        if (created) onselect(saved.wishlistId);
      }}
      ondeleted={(deleted) => {
        settings = null;
        wishlists = (wishlists ?? []).filter(wishlist => wishlist.wishlistId !== deleted);
        onselect(null, true);
      }} />
  {/key}
{/if}

{#if wrong}
  {@const item = wrong}
  <WrongDownloadDialog jobId={item.job!.jobId} title={itemTitle(item)} wishlistItem onclose={() => (wrong = null)}
    ondone={() => (wrong = null)} onedit={editable(item) ? (deleteFiles) => { edit(item, { jobId: item.job!.jobId, deleteFiles }); wrong = null; } : undefined} />
{/if}

{#snippet add()}
  <!-- The button adds what was added last; its arrow offers the other kind and the full dialog. -->
  <SplitButton label={addMode === 'album' ? 'Add album' : 'Add track'} icon="plus" tinted testId="wishlist-add" disabled={!connected}
    onclick={() => (addingTo = selectedId)} menuLabel="Choose what to add"
    items={[
      ...(['track', 'album'] as const).map(mode => ({ id: mode, label: mode === 'album' ? 'Album' : 'Track', checked: addMode === mode,
        onselect: () => { addModeChosen = { wishlistId: selectedId!, mode }; addingTo = selectedId; } })),
      // Playlists, files and lists are what the dialog adds; a search-only wishlist takes none of them.
      ...(searchOnly ? [] : [{ id: 'more', label: 'More…', onselect: () => oncompose({ wishlist: selected! }, null) }]),
    ]} />
{/snippet}
