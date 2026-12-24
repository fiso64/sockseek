<script lang="ts" module>
  // Which sources are open outlives the page: opening a job and coming back shows them as they were.
  let opened = $state.raw<ReadonlyMap<string, number>>(new Map());
</script>

<script lang="ts">
  import { DaemonApiError } from '../../api/http';
  import { untrack } from 'svelte';
  import Icon from '../../components/Icon.svelte';
  import EmptyState from '../../components/EmptyState.svelte';
  import LoadingIndicator from '../../components/LoadingIndicator.svelte';
  import RelativeTime from '../../components/RelativeTime.svelte';
  import SplitButton from '../../components/SplitButton.svelte';
  import WishlistAddBar from './WishlistAddBar.svelte';
  import WishlistNotes from './WishlistNotes.svelte';
  import WishlistSettings from './WishlistSettings.svelte';
  import SearchesHeading from '../jobs/SearchesHeading.svelte';
  import WrongDownloadDialog from '../jobs/WrongDownloadDialog.svelte';
  import JobRow from '../jobs/JobRow.svelte';
  import MenuButton from '../../components/MenuButton.svelte';
  import { daemonApi } from '../../api/client';
  import type { DaemonLiveClient } from '../../api/live';
  import { RunningJobs } from '../jobs/job-list.svelte';
  import MenuItems from '../../components/MenuItems.svelte';
  import { contextMenu, copyEntry, type MenuEntries } from '../../lib/menu.svelte';
  import type { JobSummaryDto, Schema } from '../../api/types';
  import LoadMoreButton from '../../components/LoadMoreButton.svelte';
  import { formatCount } from '../../app/format';
  import { phoneLayout } from '../../app/phone.svelte';
  import { randomUUID } from '../../app/uuid';
  import type { SearchesView } from '../../app/navigation';
  import { ARTIST_MARK, jobName } from '../jobs/kind';
  import { createNewJobDraft, newJobStartFromRerun, requestArtistId, type NewJobStart, type WishlistTarget } from '../jobs/submission';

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

  // A run of a whole wishlist changes many items in a moment: they are read together, not once per change.
  let changes = $state(untrack(() => revision));
  let pending: ReturnType<typeof setTimeout> | undefined;
  $effect(() => {
    if (revision === changes || pending) return;
    pending = setTimeout(() => { pending = undefined; changes = revision; }, 300);
  });
  $effect(() => () => clearTimeout(pending));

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
  // What was new when the wishlist was opened stays under that heading while it is looked at:
  // opening an item marks it seen, and the row should not jump away under the pointer.
  let keptNew = $state.raw<{ wishlistId: string; ids: ReadonlySet<string> }>({ wishlistId: '', ids: new Set() });
  // One whose download turned out wrong is looked for again, and is not new any more.
  const isNew = (item: Item) => Boolean(item.hasNews) || (keptNew.ids.has(item.itemId) && item.state !== 'Waiting');
  let itemSections = $derived.by(() => {
    const groups = [
      { id: 'new', title: searchOnly ? 'New results' : 'Newly downloaded', rows: (rows ?? []).filter(isNew) },
      { id: 'remaining', title: 'Remaining', rows: (rows ?? []).filter(item => !isNew(item) && item.state === 'Waiting') },
      { id: 'done', title: searchOnly ? 'Found' : 'Downloaded', rows: (rows ?? []).filter(item => !isNew(item) && item.state !== 'Waiting') },
    ].filter(group => group.rows.length);
    return groups.map(group => ({ ...group, headed: groups.length > 1, count: group.rows.length }));
  });
  // A source opens into the songs and albums it lists, read while it is open.
  const memberPage = 200;
  let members = $state.raw<ReadonlyMap<string, Item[]>>(new Map());
  const isSource = (item: Item) => item.request.job.kind === 'Extract' && !item.parentItemId;
  // Only of sources still on the list: one that was removed while open has nothing to read.
  const openedIds = $derived((items?.rows ?? []).filter(item => opened.has(item.itemId)).map(item => item.itemId).sort().join(','));
  $effect(() => {
    changes;
    const ids = openedIds ? openedIds.split(',') : [];
    if (!connected || !ids.length) return;
    const abort = new AbortController();
    for (const id of ids) {
      daemonApi.getWishlistItemMembers(id, abort.signal).then(next => {
        if (abort.signal.aborted) return;
        // What is being excluded or included right now shows as asked, whatever this read saw.
        const asked = untrack(() => excluding);
        members = new Map(untrack(() => members)).set(id, asked.size
          ? next.map(item => asked.has(item.itemId) ? { ...item, excluded: asked.get(item.itemId)! } : item) : next);
      }, cause => {
        if (abort.signal.aborted) return;
        // Removed while it was open: there is nothing to show, and nothing went wrong.
        if (cause instanceof DaemonApiError && cause.status === 404) { const next = new Map(untrack(() => opened)); next.delete(id); opened = next; }
        else actionError = failed(cause);
      });
    }
    return () => abort.abort();
  });

  function toggleSource(item: Item): void {
    const next = new Map(opened);
    if (!next.delete(item.itemId)) next.set(item.itemId, memberPage);
    opened = next;
    if (item.hasNews) void daemonApi.markWishlistItemSeen(item.itemId).catch(() => {});
  }

  /** How much of what a source lists is still looked for. */
  // A source that was not read yet, or lists nothing, has nothing to open into.
  const hasMembers = (item: Item) => (item.memberCount ?? 0) + (item.excludedMemberCount ?? 0) > 0;
  function sourceNote(item: Item): string | undefined {
    const count = item.memberCount ?? 0, waiting = item.waitingMemberCount ?? 0, excluded = item.excludedMemberCount ?? 0;
    if (!count && !excluded) return item.lastCheckedAtUtc ? 'no items' : 'not read yet';
    return [...(!count ? [] : [waiting && waiting !== count ? `${formatCount(waiting)} of ${formatCount(count)} remaining` : `${formatCount(count)} ${count === 1 ? 'item' : 'items'}`]),
      ...(excluded ? [`${formatCount(excluded)} excluded`] : [])].join(' · ');
  }

  let settings = $state<{ wishlist: Wishlist | null; deleting?: boolean } | null>(null);
  let wrong = $state<Item | null>(null);
  let running = $state<string | null>(null);
  // The add bar starts as the last item was added, until another kind is chosen for this wishlist.
  // The add button opens the bar in its place, for this wishlist.
  let addingTo = $state<string | null>(null);
  let adding = $derived(addingTo != null && addingTo === selectedId);
  // What the add button adds: what was chosen last, else what the wishlist was last given.
  // A track or an album is typed in place; an artist is chosen in the dialog.
  type AddMode = 'track' | 'album' | 'artist';
  let addModeChosen = $state<{ wishlistId: string; mode: AddMode } | null>(null);
  const isArtist = (job: Item['request']['job']) => requestArtistId(job) != null;
  let addMode = $derived.by((): AddMode => {
    if (addModeChosen?.wishlistId === selectedId) return addModeChosen.mode;
    const last = (rows ?? []).filter(item => item.request.job.kind !== 'Extract' || isArtist(item.request.job))
      .reduce<Item | null>((latest, item) => !latest || item.addedAtUtc > latest.addedAtUtc ? item : latest, null);
    return !last ? 'album' : isArtist(last.request.job) ? 'artist' : last.request.job.kind === 'Song' ? 'track' : 'album';
  });
  function addArtist(): void {
    addModeChosen = { wishlistId: selectedId!, mode: 'artist' };
    oncompose({ wishlist: selected! }, { draft: { ...createNewJobDraft(), choice: 'artist' }, profileNames: [] });
  }

  function addItem(request: Schema<'WishlistItemRequestDto'>): void {
    const wishlist = selected!;
    const item: Item = { itemId: randomUUID(), wishlistId: wishlist.wishlistId, request, state: 'Waiting', hasNews: false,
      checking: wishlist.settings.searchOnAdd ?? true, addedAtUtc: new Date().toISOString(),
      excluded: false, memberCount: 0, waitingMemberCount: 0, excludedMemberCount: 0, newOnly: false };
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

  $effect(() => { selectedId; actionError = null; });

  function failed(cause: unknown): Error {
    return cause instanceof Error ? cause : new Error(String(cause));
  }

  $effect(() => {
    changes;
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
    changes;
    const id = selectedId;
    if (!connected || !id) return;
    const abort = new AbortController();
    daemonApi.getWishlistItems(id, abort.signal).then(next => {
      if (abort.signal.aborted) return;
      items = { wishlistId: id, rows: next };
      const kept = untrack(() => keptNew);
      const fresh = next.filter(item => item.hasNews && !(kept.wishlistId === id && kept.ids.has(item.itemId))).map(item => item.itemId);
      if (kept.wishlistId !== id || fresh.length) keptNew = { wishlistId: id, ids: new Set([...(kept.wishlistId === id ? kept.ids : []), ...fresh]) };
      itemsError = null;
    }, cause => { if (!abort.signal.aborted) itemsError = failed(cause); });
    return () => abort.abort();
  });
  // Looking at a wishlist clears its count; each item stays marked until it is opened itself.
  // The count and the items are read separately, and either can arrive first.
  $effect(() => {
    if (connected && selected?.newCount && items?.wishlistId === selected.wishlistId)
      void daemonApi.markWishlistSeen(selected.wishlistId).catch(() => {});
  });

  // Runs still in progress report their own progress; the list provides their first value.
  const runningJobs = new RunningJobs();
  const shown = (item: Item): JobSummaryDto | null => {
    const job = item.job ?? null;
    // Once the list says a run has ended, its last live report is out of date.
    return job && (job.lifecycle.lifecycleState === 'Terminal' ? job : runningJobs.rows.get(job.jobId) ?? job);
  };
  const activeJobIds = $derived([...(rows ?? []), ...[...opened.keys()].flatMap(id => members.get(id) ?? [])].map(item => item.job)
    .filter(job => job && job.lifecycle.lifecycleState !== 'Terminal').map(job => job!.jobId).sort().join(','));
  $effect(() => {
    const ids = activeJobIds ? activeJobIds.split(',') : [];
    if (!connected || !ids.length) return;
    return untrack(() => runningJobs.observe(observeJobs, ids));
  });

  /** Counts only: the items added, and the songs and albums still wanted, those a source lists among them. */
  function summary(wishlist: Wishlist): string {
    const count = `${formatCount(wishlist.itemCount)} ${wishlist.itemCount === 1 ? 'item' : 'items'}`;
    return wishlist.waitingCount ? `${count} · ${formatCount(wishlist.waitingCount)} remaining` : count;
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
      !wishlist.itemCount ? 'Empty' : summary(wishlist),
    ];
    return parts.join(' · ');
  }

  function itemTitle(item: Item): string {
    const job = item.request.job;
    const named = job.kind === 'Song' ? [job.songQuery.artist, job.songQuery.title]
      : job.kind === 'Album' ? [job.albumQuery.artist, job.albumQuery.album] : [];
    return named.filter(Boolean).join(' — ') || item.title || jobName(item.job) || (job.kind === 'Extract' && job.input) || 'Uploaded file';
  }

  function itemMark(item: Item): { word: string; tone: string } {
    const kind = item.request.job.kind;
    if (isArtist(item.request.job)) return ARTIST_MARK;
    return kind === 'Song' ? { word: 'TRACK', tone: 'song' } : kind === 'Album' ? { word: 'ALBUM', tone: 'album' } : { word: 'IMPORT', tone: 'import' };
  }

  /**
   * The label a row shows. A run in progress speaks for itself; otherwise a download
   * stays downloaded, and rows with nothing to report show none.
   */
  function itemStatus(item: Item, job: JobSummaryDto | null): { label: string; tone: string } | null | undefined {
    if (job && job.lifecycle.lifecycleState !== 'Terminal') return undefined;
    if (item.excluded) return { label: 'Excluded', tone: 'pending' };
    if (item.checking) return { label: isSource(item) ? 'Reading' : 'Searching', tone: 'searching' };
    return !searchOnly && (item.state === 'Fulfilled' || item.hasNews) ? { label: 'Downloaded', tone: 'complete' } : null;
  }

  // An uploaded file is kept as its text, which the dialog cannot show.
  // One of a source's is changed through the source.
  const editable = (item: Item) => !item.parentItemId && !(item.request.job.kind === 'Extract' && item.request.job.inputText);
  // A wrong download is one this wishlist chose and fetched itself.
  const canBeWrong = (item: Item) => !searchOnly && item.state === 'Fulfilled' && item.request.job.kind !== 'Extract'
    && item.job?.lifecycle.lifecycleState === 'Terminal';

  function edit(item: Item, wrong?: NewJobStart['wrong']): void {
    oncompose({ wishlist: selected!, itemId: item.itemId, newOnly: item.newOnly || (item.excludedMemberCount ?? 0) > (item.memberCount ?? 0) }, { ...newJobStartFromRerun({ job: item.request.job,
      profileNames: [...(item.request.profileNames ?? [])], downloadSettings: item.request.job.downloadSettings }, item.title ?? jobName(item.job)), wrong });
  }

  async function act(action: () => Promise<unknown>): Promise<void> {
    actionError = null;
    try { await action(); }
    catch (cause) { actionError = failed(cause); }
  }

  let excluding = $state.raw<ReadonlyMap<string, boolean>>(new Map());
  // Shown at once; the daemon's answer, or the next read, puts right whatever it did not accept.
  async function setExcluded(member: Item, excluded: boolean): Promise<void> {
    const sourceId = member.parentItemId!;
    const show = (change: (item: Item) => Item) => {
      const listed = members.get(sourceId);
      if (listed) members = new Map(members).set(sourceId, listed.map(item => item.itemId === member.itemId ? change(item) : item));
    };
    show(item => ({ ...item, excluded }));
    excluding = new Map(excluding).set(member.itemId, excluded);
    actionError = null;
    try { await daemonApi.setWishlistItemExcluded(member.itemId, excluded); }
    catch (cause) {
      show(item => ({ ...item, excluded: member.excluded }));
      actionError = failed(cause);
    }
    finally {
      // A later request for the same row is the one that counts.
      if (excluding.get(member.itemId) === excluded) { const next = new Map(excluding); next.delete(member.itemId); excluding = next; }
    }
  }

  // An item's "more" menu, which is also the start of its context menu.
  function itemMenu(item: Item): MenuEntries {
    const others = item.parentItemId ? [] : (wishlists ?? []).filter(wishlist => wishlist.wishlistId !== item.wishlistId);
    return [
      { label: 'Run now', testId: 'wishlist-item-run', disabled: item.checking || Boolean(item.excluded) || !connected, onselect: () => void act(() => daemonApi.runWishlistItem(item.itemId)) },
      editable(item) && { label: 'Edit…', testId: 'wishlist-item-edit', onselect: () => edit(item) },
      canBeWrong(item) && { label: 'Wrong download…', testId: 'wishlist-item-wrong', disabled: !connected, onselect: () => { wrong = item; } },
      { label: 'Move to', testId: 'wishlist-item-move', items: others.map(wishlist => ({ label: wishlist.settings.name, disabled: !connected,
        onselect: () => void act(() => daemonApi.moveWishlistItem(item.itemId, wishlist.wishlistId)) })) },
    ];
  }

  let editingNotes = $state(false);
  let notesEditor = $state<WishlistNotes>();
  async function saveNotes(wishlistId: string, notes: string): Promise<boolean> {
    actionError = null;
    try {
      const saved = await daemonApi.updateWishlistNotes(wishlistId, notes);
      wishlists = (wishlists ?? []).map(wishlist => wishlist.wishlistId === wishlistId ? saved : wishlist);
      return true;
    } catch (cause) { actionError = failed(cause); return false; }
  }

  async function runNow(id = selectedId!): Promise<void> {
    running = id;
    await act(() => daemonApi.runWishlist(id));
    if (running === id) running = null;
  }
</script>

<section class="page list-detail-page wishlists-page">
  <!-- Without wishlists there is no list to show: the page is one invitation to create the first. -->
  <div class="list-detail wishlists-layout" class:detail-open={Boolean(wishlistId)} class:empty={!wishlists?.length}>
    <aside class="list-detail-sidebar" aria-label="Wishlists">
      <!-- Phones reach wishlists from Searches, as its second view. -->
      <SearchesHeading class="wishlists-phone-heading" id="wishlists-searches-view" view="wishlists" {onsearchesview} />
      <!-- Grouped by what they do with their items, when there is more than one kind to tell apart. -->
      {#each sections as section, index (section.title)}
      <section class="list-detail-section">
        <header class="list-detail-heading"><span>{section.title}</span></header>
        <div class="list-detail-rows">
          {#each section.wishlists as wishlist (wishlist.wishlistId)}
            <button type="button" class="choice list-detail-row" data-testid="wishlist-open" class:active={wishlist.wishlistId === selectedId}
              aria-current={wishlist.wishlistId === selectedId ? 'page' : undefined} onclick={() => onselect(wishlist.wishlistId)}
              use:contextMenu={() => [
                { label: 'Open', onselect: () => onselect(wishlist.wishlistId) },
                { label: 'Run now', disabled: !connected || running === wishlist.wishlistId || !wishlist.itemCount, onselect: () => void runNow(wishlist.wishlistId) },
                { label: 'Settings…', disabled: !connected, onselect: () => { settings = { wishlist }; } },
                '-',
                copyEntry('Copy name', wishlist.settings.name),
                '-',
                { label: 'Delete…', testId: 'wishlist-menu-delete', danger: true, disabled: !connected, onselect: () => { settings = { wishlist, deleting: true }; } },
              ]}>
              <span class="list-detail-row-copy"><strong>{wishlist.settings.name}</strong><small>{listLine(wishlist)}</small></span>
              {#if wishlist.newCount > 0}<span class="count-badge">{wishlist.newCount}</span>{/if}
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
          <button type="button" class="button tinted new-job-button" data-testid="wishlist-new" disabled={!connected}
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
            <WishlistAddBar mode={addMode === 'track' ? 'track' : 'album'} {searchCompletions} disabled={!connected}
              onmode={(mode) => (addModeChosen = { wishlistId: selectedId!, mode })} onadd={addItem}
              more={!searchOnly} onmore={(start) => { addingTo = null; oncompose({ wishlist: selected! }, start); }} onclose={() => (addingTo = null)} />
          {:else if rows?.length}
            <span class="wishlist-add-button">{@render add()}</span>
          {/if}
          <div class="wishlist-heading-actions quiet-buttons">
            <button type="button" class="button wishlist-run-button" data-testid="wishlist-run" disabled={!connected || running === selectedId || !selected.itemCount} onclick={() => void runNow()}>Run now</button>
            <!-- Pressing it leaves the focus in the field, which would otherwise close before the click and be opened again. -->
            <button type="button" class="button wishlist-settings-button" data-testid="wishlist-notes-edit" aria-label={selected.notes ? 'Edit notes' : 'Add notes'}
              title={selected.notes ? 'Edit notes' : 'Add notes'} aria-pressed={editingNotes} disabled={!connected && !editingNotes}
              onmousedown={(event) => event.preventDefault()} onclick={() => notesEditor?.toggle()}><Icon name="pencil" /></button>
            <button type="button" class="button wishlist-settings-button" data-testid="wishlist-settings-open" aria-label="Wishlist settings" title="Wishlist settings"
              disabled={!connected} onclick={() => (settings = { wishlist: selected })}><Icon name="settings" /></button>
          </div>
        </header>
        {#if actionError}<div class="resource-state-notice unavailable" role="alert"><strong>Wishlist action failed</strong><span>{actionError.message}</span></div>{/if}
        {#key selected.wishlistId}
          {@const id = selected.wishlistId}
          <WishlistNotes bind:this={notesEditor} notes={selected.notes ?? ''} disabled={!connected} bind:editing={editingNotes} onsave={(notes) => saveNotes(id, notes)} />
        {/key}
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
          {#if section.headed}<header class="job-section-heading"><h3>{section.title}</h3><span class="section-count">{formatCount(section.count)}</span></header>{/if}
          <div class="search-history-list separate">
            {#each section.rows as item (item.itemId)}
              {@render row(item)}
              {#if opened.has(item.itemId)}
                {@const listed = members.get(item.itemId)}
                {@const limit = opened.get(item.itemId) ?? memberPage}
                <div class="wishlist-members" data-testid="wishlist-members">
                  {#if !listed}<LoadingIndicator label="Loading items" />{/if}
                  {#each (listed ?? []).slice(0, limit) as member (member.itemId)}
                    <div class="wishlist-member" class:excluded={member.excluded}>{@render row(member)}</div>
                  {/each}
                  {#if listed && listed.length > limit}
                    <LoadMoreButton onclick={() => (opened = new Map(opened).set(item.itemId, limit + memberPage))} />
                  {/if}
                </div>
              {/if}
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
    <WishlistSettings wishlist={settings.wishlist} deleting={settings.deleting} onclose={() => (settings = null)}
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

<!-- One row for an item and for a song or album of a source: a source opens into those, which are excluded in place of removed. -->
{#snippet row(item: Item)}
  {@const job = shown(item)}
  {@const title = itemTitle(item)}
  {@const source = isSource(item)}
  {@const member = Boolean(item.parentItemId)}
  <!-- With nothing found there is nothing to open: the row opens the item itself. -->
  <JobRow {job} transfer={runningJobs.transfer(job?.jobId)} separate
    entry={{ title, mark: itemMark(item), testId: member ? 'wishlist-member' : 'wishlist-item', state: item.excluded ? 'Excluded' : item.state, status: itemStatus(item, job),
      unseen: item.hasNews, hideOutcome: searchOnly || item.state === 'Fulfilled' || Boolean(item.excluded), openable: source || editable(item),
      note: source ? sourceNote(item) : undefined,
      open: () => {
        // A source shows a job only when it could not be read.
        if (source && !job && hasMembers(item)) { toggleSource(item); return; }
        if (!job) { if (editable(item)) edit(item); return; }
        if (item.hasNews) void daemonApi.markWishlistItemSeen(item.itemId).catch(() => {});
        onopenjob(job, selected!);
      } }}
    menu={() => itemMenu(item)} menuEnd={() => [member
      ? { label: item.excluded ? 'Include again' : 'Exclude', disabled: !connected, onselect: () => void setExcluded(item, !item.excluded) }
      : { label: 'Remove from wishlist', danger: true, disabled: !connected, onselect: () => removeItem(item) }]}
    oncancel={(running) => void act(() => daemonApi.cancelJob(running.jobId))}>
    {#snippet lead()}
      {#if item.state === 'Fulfilled' && item.foundAtUtc}<span>downloaded <RelativeTime timestamp={item.foundAtUtc} lowercase /></span>{:else if item.lastCheckedAtUtc}<span>{source ? 'read' : 'searched'} <RelativeTime timestamp={item.lastCheckedAtUtc} lowercase /></span>{:else}<span>added <RelativeTime timestamp={item.addedAtUtc} lowercase /></span>{/if}
    {/snippet}
    {#snippet actions()}
      {#if source && hasMembers(item)}
        <button type="button" class="button quiet search-history-remove" data-testid="wishlist-source-toggle" aria-expanded={opened.has(item.itemId)}
          aria-label={`${opened.has(item.itemId) ? 'Hide' : 'Show'} the items of ${title}`} title={opened.has(item.itemId) ? 'Hide items' : 'Show items'}
          onclick={() => toggleSource(item)}><Icon name={opened.has(item.itemId) ? 'chevron-down' : 'chevron-right'} /></button>
      {/if}
      <MenuButton label={`More for ${title}`} icon="more" class="button quiet search-history-remove" menuClass="wishlist-item-menu" testId="wishlist-item-menu">
        {#snippet children(close)}<MenuItems entries={itemMenu(item)} {close} />{/snippet}
      </MenuButton>
    {/snippet}
    {#snippet remove()}
      {#if member}
        <button type="button" data-testid="wishlist-member-exclude" class="button quiet search-history-remove" aria-pressed={Boolean(item.excluded)}
          aria-label={`${item.excluded ? 'Include' : 'Exclude'} ${title}`} title={item.excluded ? 'Include again' : 'Exclude: never download this'}
          disabled={!connected} onclick={() => void setExcluded(item, !item.excluded)}><Icon name={item.excluded ? 'plus' : 'ban'} /></button>
      {:else}
        <button type="button" data-testid="wishlist-item-remove" class="button quiet danger search-history-remove" aria-label={`Remove ${title}`} title="Remove from wishlist"
          disabled={!connected} onclick={() => removeItem(item)}><Icon name="trash" /></button>
      {/if}
    {/snippet}
  </JobRow>
{/snippet}

{#snippet add()}
  <!-- The button adds what was added last; its arrow offers the other kind and the full dialog. -->
  <SplitButton label={addMode === 'artist' ? 'Add artist' : addMode === 'album' ? 'Add album' : 'Add track'} icon="plus" tinted testId="wishlist-add" disabled={!connected}
    onclick={() => { if (addMode === 'artist') addArtist(); else addingTo = selectedId; }} menuLabel="Choose what to add"
    items={[
      ...(['track', 'album'] as const).map(mode => ({ id: mode, label: mode === 'album' ? 'Album' : 'Track', checked: addMode === mode,
        onselect: () => { addModeChosen = { wishlistId: selectedId!, mode }; addingTo = selectedId; } })),
      // An artist, playlists, files and lists are what the dialog adds; a search-only wishlist takes none of them.
      ...(searchOnly ? [] : [
        { id: 'artist', label: 'Artist', checked: addMode === 'artist', onselect: addArtist },
        { id: 'more', label: 'More…', onselect: () => oncompose({ wishlist: selected! }, null) }]),
    ]} />
{/snippet}
