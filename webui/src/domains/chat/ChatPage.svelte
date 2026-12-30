<script lang="ts">
  import { phoneLayout } from '../../app/phone.svelte';
  import { userPresence } from '../users/presence.svelte';
  import EmptyState from '../../components/EmptyState.svelte';
  import LoadingIndicator from '../../components/LoadingIndicator.svelte';
  import { randomUUID } from '../../app/uuid';
  import { appPath, routePathname } from '../../app/paths';
  import { onMount, tick, untrack } from 'svelte';
  import type { ChatMessageDto, ChatRoomSummaryDto, ChatTargetSnapshotDto, ConversationSummaryDto, Schema } from '../../api/types';
  import { wireInteger } from '../../api/types';
  import type { DaemonLiveClient, LiveConnectionStatus } from '../../api/live';
  import type { UserLinkActions } from '../../app/navigation';
  import { formatCount } from '../../app/format';
  import { daemonApi, defaultPageSize } from '../../api/client';
  import { DaemonApiError } from '../../api/http';
  import Icon from '../../components/Icon.svelte';
  import LinkifiedText from '../../components/LinkifiedText.svelte';
  import UsernameLink from '../../components/UsernameLink.svelte';
  import { filterPattern, matchedText } from '../../components/MatchedText.svelte';
  import LoadMoreButton from '../../components/LoadMoreButton.svelte';
  import RoomBrowser from './RoomBrowser.svelte';
  import RoomMembers from './RoomMembers.svelte';
  import { RoomRoster, type RoomMember } from './room-roster.svelte';
  import MutationStatus, { type MutationState } from '../../components/MutationStatus.svelte';
  import MenuButton from '../../components/MenuButton.svelte';
  import { contextMenu, copyEntry, type MenuEntries } from '../../lib/menu.svelte';
  import { keyboardList } from '../../lib/keyboard';
  import ResultFilterControl from '../../components/ResultFilterControl.svelte';
  import { userSubmenu } from '../users/user-menu';
  import { type ChatTarget as Target, type createChatDrafts, mergeMessages, snapshotNeedsHistory, startsNewDay, chatDayLabel,
    continuesFrom, burstWindowMs, roomGroupWindowMs, maximumSendLines, sendLines } from './messages';
  type ChatList = 'rooms' | 'conversations';
  const chatLists: ChatList[] = ['conversations', 'rooms'];

  interface Props {
    drafts: ReturnType<typeof createChatDrafts>;
    liveClient: DaemonLiveClient;
    liveStatus: LiveConnectionStatus;
    runtime?: Schema<'ChatRuntimeStateDto'> | null;
    userActions: UserLinkActions;
    initialUsername?: string | null;
  }

  let { drafts, liveClient, liveStatus, runtime = null, userActions, initialUsername = null }: Props = $props();
  let rooms = $state<ChatRoomSummaryDto[]>([]);
  let conversations = $state<ConversationSummaryDto[]>([]);
  let roomCursor = $state<string | null>(null);
  let conversationCursor = $state<string | null>(null);
  let listLoading = $state<Record<ChatList, boolean>>({ conversations: true, rooms: true });
  let listsLoading = $derived(listLoading.conversations || listLoading.rooms);
  let listErrors = $state<Partial<Record<ChatList, Error | undefined>>>({});
  const loadedLists = new Set<ChatList>();
  let listsError = $derived.by(() => {
    const failures = chatLists.flatMap(kind => listErrors[kind]
      ? [`${kind === 'rooms' ? 'Rooms' : 'Conversations'}: ${listErrors[kind]!.message}`] : []);
    return failures.length ? new Error(failures.join(' · ')) : null;
  });
  let target = $state<Target | null>(null);
  // Phones show the list or the open conversation, not both; wider layouts ignore it.
  // Opening one there adds a history entry, so the system Back returns to the list.
  let threadOpen = $state(history.state?.chatThread === true);
  let targetSnapshot = $state<ChatTargetSnapshotDto | null>(null);
  let historicalMessages = $state<ChatMessageDto[]>([]);
  let messageCursor = $state<string | null>(null);
  let messagesLoading = $state(false);
  let targetError = $state<Error | null>(null);
  let draft = $derived(target ? drafts.text.get(draftKey(target)) ?? '' : '');
  let draftLineCount = $derived(sendLines(draft).length);
  // Enter was pressed with the box full: the note says why no line was added, until the next edit.
  let lineLimitHit = $state(false);
  let draftOverLimit = $derived(lineLimitHit || draftLineCount > maximumSendLines);
  function setDraft(text: string): void {
    if (!target) return;
    const key = draftKey(target);
    if (text) drafts.text.set(key, text);
    else drafts.text.delete(key);
  }
  let composerTextarea = $state<HTMLTextAreaElement | null>(null);
  // A room's name being typed after "@": where the "@" is, and what follows it up to the caret.
  let mention = $state<{ start: number; end: number; query: string } | null>(null);
  let mentionIndex = $state(0);
  const roster = new RoomRoster();
  let adding = $state<'user' | null>(null);
  let addDraft = $state('');
  let browsingRooms = $state(false);
  // Narrows the rooms and conversations listed; the loaded ones, which is all but the oldest of many.
  let destinationFilter = $state('');
  let destinationHighlight = $derived(filterPattern(destinationFilter));
  let destinationNeedle = $derived(destinationFilter.trim().toLocaleLowerCase());
  let destinations = $state<HTMLElement>();
  /** Enter in the filter opens the first room or user it lists. */
  function openFirstDestination(event: KeyboardEvent): void {
    if (event.key !== 'Enter' || event.isComposing || !destinationNeedle) return;
    const row = destinations?.querySelector<HTMLElement>('[data-keyboard-item]');
    if (!row) return;
    event.preventDefault();
    (row.querySelector<HTMLElement>('[data-keyboard-focus]') ?? row).click();
  }
  const listed = (name: string) => !destinationNeedle || name.toLocaleLowerCase().includes(destinationNeedle);
  // A wide thread keeps a room's members beside it unless put away; a narrow one, and phones,
  // open them over the messages when asked.
  const membersHiddenKey = 'sockseek.chat.membersHidden';
  let membersHidden = $state((() => { try { return localStorage.getItem(membersHiddenKey) === 'true'; } catch { return false; } })());
  let membersSheet = $state(false);
  let threadWidth = $state(0);
  let membersOver = $derived(phoneLayout.current || threadWidth < 720);
  let membersShown = $derived(membersOver ? membersSheet : !membersHidden);
  function showMembers(show: boolean): void {
    if (membersOver) { membersSheet = show; return; }
    membersHidden = !show;
    try {
      if (show) localStorage.removeItem(membersHiddenKey);
      else localStorage.setItem(membersHiddenKey, 'true');
    } catch { /* Storage unavailable: the choice lasts until reload. */ }
  }
  let joinedRoomNames = $derived(new Set(rooms.filter(room => room.desired).map(room => room.name)));
  let messagesElement = $state<HTMLDivElement | null>(null);
  let mutation = $state<MutationState>({ phase: 'idle' });
  let activeSubscription: (() => Promise<void>) | null = null;
  let activation = 0;
  let selectionRevision = 0;
  const listRevisions: Record<ChatList, number> = { conversations: 0, rooms: 0 };
  let handledInitialUsername = '';
  let reconciliationRevision = 0;
  let historyBoundary: ChatMessageDto | undefined;
  const markedRead = new Map<string, string>();
  const pendingUnreadLists = new Set<ChatList>();
  let observedUnread: { rooms: number; conversations: number } | null = null;
  let initialUnreadReconciled = false;
  let unreadRefreshTimer: ReturnType<typeof setTimeout> | null = null;
  let unreadRefreshInFlight = false;
  let lastUnreadRefreshAt = -Infinity;
  let disposed = false;

  let activeConversation = $derived.by(() => { const current = target; return current?.kind === 'conversation' ? conversations.find((item) => item.conversationId === current.id) ?? targetSnapshot?.conversation ?? null : null; });
  let activeRoom = $derived.by(() => { const current = target; return current?.kind === 'room' ? rooms.find((item) => item.roomId === current.id) ?? targetSnapshot?.room ?? null : null; });
  let mentionMatches = $derived(activeRoom && mention ? roster.match(mention.query, 8) : []);
  // The roster follows the room while its members or a completion show; otherwise it is left as last read.
  $effect(() => {
    if (activeRoom) roster.update(activeRoom.roomId, Number(activeRoom.memberRevision), membersShown || mention !== null);
  });
  onMount(() => () => roster.dispose());
  let activeUsername = $derived(target && target.kind !== 'room' ? target.username : null);
  let activeUserBlocked = $derived(activeConversation?.privateMessagesBlocked ?? false);
  const presence = userPresence(() => activeUsername, () => liveClient, () => liveStatus);
  let activeMessages = $derived(mergeMessages(historicalMessages, targetSnapshot?.messages ?? []));
  // A private chat's messages sent together, each run starting at its index in the thread. The
  // window counts from a run's first message, so a steady stream does not become one bubble.
  let bursts = $derived.by(() => {
    const runs: { start: number; messages: ChatMessageDto[] }[] = [];
    activeMessages.forEach((message, index) => {
      const run = runs.at(-1);
      if (run && continuesFrom(run.messages[0], message, burstWindowMs)) run.messages.push(message);
      else runs.push({ start: index, messages: [message] });
    });
    return runs;
  });
  // Chat that has never been connected has no lists to load. That is a state to wait in, not a
  // failure to report: the lists are asked for again as the daemon's state changes.
  let awaitingChat = $derived(!!listsError && !targetError && liveStatus === 'connected' && !!runtime && runtime.state !== 'Ready');
  let composerDisabled = $derived(liveStatus !== 'connected' || runtime?.state !== 'Ready' || !target);

  onMount(() => {
    const remembered = drafts.selected;
    if (remembered && !initialUsername) {
      if (remembered.kind === 'draft') openOrCreateConversation(remembered.username);
      else selectTarget(remembered);
    }
    void loadLists(true);
    let epoch = liveClient.reducer.state.epoch;
    const unsubscribe = liveClient.onState((state, changes) => {
      if (changes.removedConversationIds.length) removeConversations(changes.removedConversationIds);
      if (!changes.snapshot) return;
      // Another client can read or delete a conversation while this tab is
      // disconnected. Equal unread counts do not establish that the list is current.
      const chatChanged = epoch !== state.epoch || changes.previousDaemon?.chat.revision !== state.daemon?.chat.revision;
      if (!changes.initialSnapshot && chatChanged)
        void loadLists(true);
      else if (listsError && !listsLoading) void loadLists(true, failedLists());
      epoch = state.epoch;
    });
    return () => {
      unsubscribe();
      disposed = true;
      if (unreadRefreshTimer) clearTimeout(unreadRefreshTimer);
      selectionRevision++; activation++; void activeSubscription?.();
    };
  });

  $effect(() => {
    if (!runtime) return;
    const counts = { rooms: Number(runtime.unreadRoomMessageCount), conversations: Number(runtime.unreadPrivateMessageCount) };
    const previous = observedUnread;
    observedUnread = counts;
    if (!previous) {
      reconcileInitialUnread();
      return;
    }
    if (counts.rooms !== previous.rooms) pendingUnreadLists.add('rooms');
    if (counts.conversations !== previous.conversations) pendingUnreadLists.add('conversations');
    reconcileInitialUnread();
    scheduleUnreadListRefresh();
  });

  $effect(() => {
    const username = initialUsername ?? '';
    if (!username || username === handledInitialUsername) return;
    handledInitialUsername = username;
    openOrCreateConversation(username);
    showThread();
  });

  // Every status on the way back to the daemon would otherwise start another read that waits for it.
  const connected = $derived(liveStatus === 'connected');
  $effect(() => {
    const currentTarget = target;
    const live = connected;
    if (!currentTarget || currentTarget.kind === 'draft') return;
    const request = ++activation;
    void activate(currentTarget, live, request);
    return () => { activation += 1; };
  });

  function failedLists(): ChatList[] {
    return chatLists.filter(kind => Boolean(listErrors[kind]));
  }

  async function loadLists(reset = false, kinds?: readonly ChatList[]): Promise<void> {
    if (disposed) return;
    if (listsLoading && !reset && (rooms.length || conversations.length)) return;
    const requested = kinds ?? chatLists.filter(kind => reset || !loadedLists.has(kind)
      || Boolean(kind === 'rooms' ? roomCursor : conversationCursor));
    if (!requested.length) return;
    // The two bounded lists share one loader, but an unrelated slow response
    // must not delay healthy data or supersede another list's request.
    await Promise.all(requested.map(async kind => {
      const request = ++listRevisions[kind];
      listLoading = { ...listLoading, [kind]: true };
      listErrors = { ...listErrors, [kind]: undefined };
      try {
        const loadedCount = kind === 'rooms' ? rooms.length : conversations.length;
        const limit = reset ? Math.max(defaultPageSize, loadedCount) : defaultPageSize;
        const result = kind === 'rooms'
          ? await daemonApi.getCurrentChatRooms(reset ? null : roomCursor, limit)
          : await daemonApi.getConversations(reset ? null : conversationCursor, limit);
        if (disposed || request !== listRevisions[kind]) return;
        if (kind === 'conversations') {
          const page = result as Schema<'PageDtoOfConversationSummaryDto'>;
          // An exact-target lookup/live snapshot can finish before this list.
          // Keep that fetched target even when it falls beyond the first page.
          const selected = activeConversation;
          conversations = reset
            ? mergeFirstPage(page.items, selected ? [selected] : [], item => item.conversationId)
            : mergeBy(conversations, page.items, item => item.conversationId);
          conversationCursor = page.nextCursor ?? null;
        } else {
          const page = result as Schema<'PageDtoOfChatRoomSummaryDto'>;
          rooms = reset ? keepNewerRooms(page.items) : mergeBy(rooms, page.items, item => item.roomId);
          roomCursor = page.nextCursor ?? null;
          leaveUnlistedRoom();
        }
        loadedLists.add(kind);
      } catch (cause) {
        if (!disposed && request === listRevisions[kind])
          listErrors = { ...listErrors, [kind]: asError(cause) };
      } finally {
        if (!disposed && request === listRevisions[kind]) {
          listLoading = { ...listLoading, [kind]: false };
          if (!target) {
            const firstConversation = conversations[0];
            const firstRoom = rooms[0];
            if (firstConversation) selectTarget(conversationTarget(firstConversation));
            else if (!listLoading.conversations && firstRoom) selectTarget({ kind: 'room', id: firstRoom.roomId });
          }
          reconcileInitialUnread();
          scheduleUnreadListRefresh();
        }
      }
    }));
  }

  function reconcileInitialUnread(): void {
    if (initialUnreadReconciled || listsLoading || !observedUnread) return;
    initialUnreadReconciled = true;
    // The daemon scope and the two HTTP lists can arrive in either order.
    // Repair a list read that preceded the initial unread snapshot.
    if (rooms.reduce((count, item) => count + Number(item.unreadCount), 0) < observedUnread.rooms)
      pendingUnreadLists.add('rooms');
    if (conversations.reduce((count, item) => count + Number(item.unreadCount), 0) < observedUnread.conversations)
      pendingUnreadLists.add('conversations');
  }

  function scheduleUnreadListRefresh(): void {
    if (disposed || !pendingUnreadLists.size || listsLoading || unreadRefreshInFlight || unreadRefreshTimer) return;
    // A busy room can publish many count revisions; refresh its bounded list
    // at most once per second while retaining any later pending transition.
    const delay = Math.max(0, 1_000 - (performance.now() - lastUnreadRefreshAt));
    unreadRefreshTimer = setTimeout(() => {
      unreadRefreshTimer = null;
      void refreshUnreadLists();
    }, delay);
  }

  async function refreshUnreadLists(): Promise<void> {
    if (disposed || listsLoading || unreadRefreshInFlight) { scheduleUnreadListRefresh(); return; }
    const kinds = [...pendingUnreadLists];
    pendingUnreadLists.clear();
    unreadRefreshInFlight = true;
    lastUnreadRefreshAt = performance.now();
    const revisions = { ...listRevisions };
    try {
      const results = await Promise.allSettled(kinds.map(async (kind) => ({
        kind,
        page: kind === 'rooms' ? await daemonApi.getCurrentChatRooms(null) : await daemonApi.getConversations(null),
      })));
      if (disposed) return;
      for (let index = 0; index < results.length; index++) {
        const result = results[index]!;
        const kind = kinds[index]!;
        if (revisions[kind] !== listRevisions[kind]) {
          pendingUnreadLists.add(kind);
          continue;
        }
        if (result.status === 'rejected') {
          listErrors = { ...listErrors, [kind]: asError(result.reason) };
        } else if (result.value.kind === 'rooms') {
          const page = result.value.page as Schema<'PageDtoOfChatRoomSummaryDto'>;
          rooms = keepNewerRooms(page.items);
          if (!loadedLists.has(kind)) roomCursor = page.nextCursor ?? null;
          leaveUnlistedRoom();
        } else {
          const page = result.value.page as Schema<'PageDtoOfConversationSummaryDto'>;
          conversations = mergeFirstPage(page.items, conversations, (item) => item.conversationId);
          if (!loadedLists.has(kind)) conversationCursor = page.nextCursor ?? null;
        }
        if (result.status === 'fulfilled') {
          listErrors = { ...listErrors, [kind]: undefined };
          loadedLists.add(kind);
        }
      }
    } finally {
      unreadRefreshInFlight = false;
      scheduleUnreadListRefresh();
    }
  }

  async function activate(next: Exclude<Target, { kind: 'draft' }>, useLive: boolean, request: number): Promise<void> {
    await activeSubscription?.();
    if (request !== activation || target?.id !== next.id) return;
    activeSubscription = null;
    // Selection changes clear the thread in selectTarget. Connection changes
    // must not erase already loaded history or the reader's position.
    const refreshing = targetSnapshot !== null;
    messagesLoading = true;
    targetError = null;
    try {
      const [snapshot, page] = await Promise.all([
        next.kind === 'conversation' ? daemonApi.getConversationSnapshot(next.id) : daemonApi.getRoomSnapshot(next.id),
        next.kind === 'conversation' ? daemonApi.getConversationMessages(next.id) : daemonApi.getRoomMessages(next.id),
      ]);
      if (request !== activation || target?.id !== next.id) return;
      const previousMessages = mergeMessages(historicalMessages, targetSnapshot?.messages ?? []);
      // The live snapshot may already have recovered independently. Only the
      // paged history establishes a contiguous boundary for catch-up.
      const newestKnown = historyBoundary;
      const refreshedPages = [page.items];
      let oldestRefreshed = page.items[0];
      let refreshedCursor = page.nextCursor;
      // Catch up through the existing paged history API when an outage spans
      // more than one page; otherwise retaining older rows would hide a gap.
      while (refreshing && newestKnown && refreshedCursor
          && oldestRefreshed
          && wireInteger(oldestRefreshed.sequence) > wireInteger(newestKnown.sequence)) {
        const earlier = next.kind === 'conversation'
          ? await daemonApi.getConversationMessages(next.id, refreshedCursor)
          : await daemonApi.getRoomMessages(next.id, refreshedCursor);
        if (request !== activation || target?.id !== next.id) return;
        refreshedPages.push(earlier.items);
        oldestRefreshed = earlier.items[0];
        refreshedCursor = earlier.nextCursor;
      }
      // History pages are chronological internally and fetched newest first.
      // Assemble once rather than copying and sorting the growing catch-up
      // history on every page.
      const refreshedMessages = refreshedPages.reverse().flat();
      const snapshotTarget = snapshot.chatTarget;
      if (!snapshotTarget) throw new Error('The daemon returned a chat snapshot without its target.');
      const followLatest = !refreshing || atLatestMessage();
      historicalMessages = refreshing
        ? mergeMessages(previousMessages, refreshedMessages)
        : refreshedMessages;
      historyBoundary = refreshedMessages.at(-1) ?? newestKnown;
      targetSnapshot = snapshotTarget;
      if (!refreshing || !newestKnown) messageCursor = page.nextCursor ?? null;
      updateTargetSummary(snapshotTarget);
      if (followLatest) scheduleScrollToBottom();
      if (useLive) {
        const unsubscribe = await liveClient.subscribeChat(next.kind, next.id, (value, observedMessages, snapshotRefresh) => {
          if (request !== activation || target?.id !== next.id) return;
          const followLatest = atLatestMessage();
          // Retain displayed messages before replacing the bounded live tail.
          historicalMessages = mergeMessages(historicalMessages, observedMessages);
          targetSnapshot = value;
          updateTargetSummary(value);
          if (followLatest) scheduleScrollToBottom();
          if (snapshotRefresh && snapshotNeedsHistory(historyBoundary, value.messages))
            void reconcileSnapshotHistory(next, request, ++reconciliationRevision);
        });
        if (request !== activation || target?.id !== next.id) await unsubscribe();
        else activeSubscription = unsubscribe;
      }
    } catch (cause) {
      if (request === activation) {
        if (next.kind === 'conversation' && cause instanceof DaemonApiError && cause.status === 404)
          removeConversations([next.id]);
        else targetError = asError(cause);
      }
    } finally {
      if (request === activation) messagesLoading = false;
    }
  }

  async function reconcileSnapshotHistory(
    selected: Exclude<Target, { kind: 'draft' }>,
    request: number,
    reconciliation: number,
  ): Promise<void> {
    const boundary = historyBoundary;
    const pages: ChatMessageDto[][] = [];
    let cursor: string | null = null;
    try {
      do {
        const page: Schema<'PageDtoOfChatMessageDto'> = selected.kind === 'conversation'
          ? await daemonApi.getConversationMessages(selected.id, cursor)
          : await daemonApi.getRoomMessages(selected.id, cursor);
        if (request !== activation || reconciliation !== reconciliationRevision
            || target?.id !== selected.id) return;
        pages.push(page.items);
        const oldest = page.items[0];
        cursor = page.nextCursor ?? null;
        if (boundary && oldest && wireInteger(oldest.sequence) <= wireInteger(boundary.sequence))
          break;
      } while (cursor);
      const oldestFetched = pages.at(-1)?.[0];
      if (boundary && (!oldestFetched
          || wireInteger(oldestFetched.sequence) > wireInteger(boundary.sequence)))
        throw new Error('The missing chat history is no longer available.');
      const newest = pages[0]?.at(-1);
      historicalMessages = mergeMessages(historicalMessages, pages.reverse().flat());
      if (!boundary) messageCursor = cursor;
      if (newest) historyBoundary = newest;
      targetError = null;
    } catch (cause) {
      if (request === activation && reconciliation === reconciliationRevision)
        targetError = asError(cause);
    }
  }

  function conversationTarget(row: ConversationSummaryDto): Target {
    return { kind: 'conversation', id: row.conversationId, username: row.username };
  }

  function draftKey(selected: Target): string {
    return selected.kind === 'room' ? `room:${selected.id}` : `user:${selected.username}`;
  }

  $effect(() => {
    const current = target;
    if (current?.kind !== 'draft' || mutation.phase === 'pending') return;
    const conversation = conversations.find(item => item.username === current.username);
    if (conversation) untrack(() => selectTarget(conversationTarget(conversation)));
  });

  // A new chat is kept until removed explicitly; once its conversation exists
  // the conversation row replaces it.
  let newChats = $derived([...drafts.newChats].filter(username =>
    !conversations.some(item => item.username === username)));
  let shownRooms = $derived(destinationNeedle ? rooms.filter(room => listed(room.name)) : rooms);
  let shownNewChats = $derived(destinationNeedle ? newChats.filter(listed) : newChats);
  let shownConversations = $derived(destinationNeedle ? conversations.filter(conversation => listed(conversation.username)) : conversations);
  $effect(() => {
    for (const username of drafts.newChats)
      if (conversations.some(item => item.username === username)) untrack(() => drafts.newChats.delete(username));
  });

  function removeNewChat(username: string): void {
    drafts.newChats.delete(username);
    drafts.text.delete(`user:${username}`);
    if (target?.kind === 'draft' && target.username === username) selectTarget(null);
  }

  function selectTarget(next: Target | null): void {
    selectionRevision++;
    void activeSubscription?.();
    activeSubscription = null;
    target = next;
    drafts.selected = next;
    lineLimitHit = false;
    mention = null;
    // A user's chat link stays only while that chat is open, so a reload reopens what was chosen last.
    const routed = /^\/chat\/users\/([^/]+)/.exec(routePathname())?.[1];
    if (routed && !(next && next.kind !== 'room' && encodeURIComponent(next.username) === routed))
      history.replaceState(history.state, '', appPath('/chat'));
    targetSnapshot = null;
    historicalMessages = [];
    historyBoundary = undefined;
    messageCursor = null;
    messagesLoading = false;
    targetError = null;
    mutation = { phase: 'idle' };
  }

  function openOrCreateConversation(username: string): void {
    if (!username.trim()) return;
    const existing = conversations.find((item) => item.username === username);
    if (!existing) drafts.newChats.add(username);
    selectTarget(existing ? conversationTarget(existing) : { kind: 'draft', id: `draft:${username}`, username });
    if (!existing) void resolveDraftConversation(username, selectionRevision);
  }

  async function resolveDraftConversation(username: string, revision: number): Promise<void> {
    try {
      const existing = await daemonApi.getConversationByPeer(username);
      if (revision !== selectionRevision || target?.kind !== 'draft' || target.username !== username) return;
      targetError = null;
      if (!existing || mutation.phase === 'pending') return;
      conversations = mergeBy(conversations, [existing], item => item.conversationId);
      selectTarget(conversationTarget(existing));
    } catch (cause) {
      if (revision === selectionRevision) targetError = asError(cause);
    }
  }

  async function loadEarlier(): Promise<void> {
    if (!target || target.kind === 'draft' || !messageCursor || messagesLoading) return;
    const selected = target;
    const revision = selectionRevision;
    const request = activation;
    messagesLoading = true;
    try {
      const page = selected.kind === 'conversation'
        ? await daemonApi.getConversationMessages(selected.id, messageCursor)
        : await daemonApi.getRoomMessages(selected.id, messageCursor);
      if (revision !== selectionRevision || request !== activation) return;
      const container = messagesElement;
      const top = container?.getBoundingClientRect().top ?? 0;
      const anchor = container ? Array.from(container.querySelectorAll<HTMLElement>('[data-message-id]'))
        .find(element => element.getBoundingClientRect().bottom > top) : undefined;
      const anchorTop = anchor?.getBoundingClientRect().top;
      historicalMessages = mergeMessages(page.items, historicalMessages);
      messageCursor = page.nextCursor ?? null;
      await tick();
      // Found again by its message: older messages can join its bubble, which then renders anew.
      const anchorId = anchor?.dataset.messageId;
      const moved = anchorId ? container?.querySelector<HTMLElement>(`[data-message-id="${CSS.escape(anchorId)}"]`) : null;
      if (revision === selectionRevision && request === activation && container === messagesElement
          && container && moved && anchorTop !== undefined) {
        container.scrollTop += moved.getBoundingClientRect().top - anchorTop;
      }
    } catch (cause) { if (revision === selectionRevision && request === activation) targetError = asError(cause); }
    finally { if (revision === selectionRevision && request === activation) messagesLoading = false; }
  }

  async function retryChat(): Promise<void> {
    if (listsError) await loadLists(true, failedLists());
    const selected = target;
    if (targetError && selected?.kind === 'draft') {
      await resolveDraftConversation(selected.username, selectionRevision);
    }
    if (targetError && selected && selected.kind !== 'draft') {
      await activate(selected, liveStatus === 'connected', ++activation);
    }
  }

  async function sendMessage(): Promise<void> {
    const text = draft;
    if (!text.trim() || !target || composerDisabled || mutation.phase === 'pending') return;
    // Soulseek messages cannot hold line breaks: each line goes out as its own message, in order.
    const lines = sendLines(text);
    if (lines.length > maximumSendLines) {
      mutation = { phase: 'rejected', label: `Up to ${maximumSendLines} lines can be sent at once.` };
      return;
    }
    const selected = target;
    const revision = selectionRevision;
    const key = draftKey(selected);
    // A retry of an unconfirmed send reuses its identity, so the daemon sends it once.
    const retry = drafts.unconfirmed.get(key);
    let messageId = retry?.text === lines.join('\n') ? retry.id : randomUUID();
    mutation = { phase: 'pending', label: 'Sending…' };
    setDraft('');
    let failed: ChatMessageDto | undefined;
    let last: ChatMessageDto | undefined;
    for (let index = 0; index < lines.length; index++) {
      const line = lines[index]!;
      // Until confirmed, this line and those after it are what a retry sends.
      const unsent = lines.slice(index).join('\n');
      drafts.unconfirmed.set(key, { text: unsent, id: messageId });
      try {
        last = selected.kind === 'room'
          ? await daemonApi.sendRoomMessage(selected.id, line, messageId)
          : selected.kind === 'conversation'
            ? await daemonApi.sendConversationMessage(selected.id, line, messageId)
            : await daemonApi.sendPrivateMessage(selected.username, line, messageId);
      } catch (cause) {
        if (drafts.unconfirmed.get(key)?.id !== messageId) return;
        if (!drafts.text.has(key)) drafts.text.set(key, unsent);
        if (revision === selectionRevision)
          mutation = { phase: 'rejected', label: 'Send unconfirmed', detail: asError(cause).message };
        return;
      }
      if (drafts.unconfirmed.get(key)?.id === messageId) drafts.unconfirmed.delete(key);
      if (last.state === 'Failed') failed ??= last;
      if (revision === selectionRevision) historicalMessages = mergeMessages(historicalMessages, [last]);
      messageId = randomUUID();
    }
    if (revision !== selectionRevision || !last) return;
    const plural = lines.length > 1;
    mutation = failed
      ? { phase: 'rejected', label: plural ? 'A message failed' : 'Message failed', detail: failed.failureReason ?? undefined }
      : { phase: 'succeeded', label: plural ? 'Messages sent' : 'Message sent' };
    if (selected.kind === 'draft') {
      const username = selected.username;
      const targetId = last.targetId;
      await loadLists(true, ['conversations']);
      if (revision !== selectionRevision) return;
      const created = conversations.find((item) => item.conversationId === targetId || item.username === username);
      if (created) selectTarget(conversationTarget(created));
    }
    scheduleScrollToBottom();
  }

  /** Joins the room, or opens it when already joined. Resolves to why it could not. */
  async function joinRoom(name: string): Promise<Error | null> {
    name = name.trim();
    if (!name) return null;
    // A left room stays listed for its history; choosing it joins again.
    const existing = rooms.find(room => room.name === name && room.desired);
    if (existing) {
      browsingRooms = false;
      selectTarget({ kind: 'room', id: existing.roomId });
      showThread();
      return null;
    }
    mutation = { phase: 'pending', label: 'Joining room…' };
    try {
      const room = await daemonApi.joinRoom(name);
      rooms = mergeBy([], [room, ...rooms], (item) => item.roomId);
      // Supersedes a list read from before the join, which would close the room again.
      void loadLists(true, ['rooms']);
      browsingRooms = false;
      selectTarget({ kind: 'room', id: room.roomId });
      showThread();
      mutation = { phase: 'succeeded', label: 'Room joined' };
      return null;
    } catch (cause) {
      const error = asError(cause);
      mutation = { phase: 'rejected', label: 'Join failed', detail: error.message };
      return error;
    }
  }

  function submitAdd(): void {
    if (adding === 'user') { openOrCreateConversation(addDraft); addDraft = ''; adding = null; showThread(); }
  }

  function showThread(open = true): void {
    if (open && !threadOpen && phoneLayout.current) history.pushState({ chatThread: true }, '', location.href);
    if (!open && history.state?.chatThread) { history.back(); return; }
    threadOpen = open;
    if (open) void tick().then(markVisibleMessagesRead);
  }

  function removeConversations(ids: readonly string[]): void {
    const selected = target?.kind === 'conversation' && ids.includes(target.id);
    if (!selected && !listLoading.conversations && !conversations.some(item => ids.includes(item.conversationId))) return;
    conversations = conversations.filter(item => !ids.includes(item.conversationId));
    if (selected) selectTarget(null);
    void loadLists(true, ['conversations']);
  }

  // A message's menu. In a room, a reply names who it answers, as people there do by hand.
  function messageMenu(message: { text: string; sender: string; direction: string }, room: boolean): MenuEntries {
    const theirs = message.direction !== 'Outgoing';
    return [
      room && theirs && !composerDisabled && { label: 'Reply', onselect: () => { setDraft(`${message.sender}: ${draft}`); composerTextarea?.focus(); } },
      copyEntry('Copy message', message.text),
      '-',
      room && theirs && userSubmenu(message.sender, userActions),
    ];
  }

  async function deleteConversation(id = activeConversation?.conversationId): Promise<void> {
    if (!id || mutation.phase === 'pending') return;
    const revision = selectionRevision;
    mutation = { phase: 'pending', label: 'Deleting chat…' };
    try {
      await daemonApi.deleteConversation(id);
      removeConversations([id]);
    } catch (cause) { if (revision === selectionRevision) mutation = { phase: 'rejected', label: 'Delete failed', detail: asError(cause).message }; }
  }

  async function leaveRoom(id = activeRoom?.roomId): Promise<void> {
    if (!id || mutation.phase === 'pending') return;
    const open = target?.kind === 'room' && target.id === id;
    const revision = selectionRevision;
    mutation = { phase: 'pending', label: 'Leaving room…' };
    try {
      await daemonApi.leaveRoom(id);
      rooms = rooms.filter((item) => item.roomId !== id);
      if (revision !== selectionRevision) return;
      if (open) selectTarget(null);
      mutation = { phase: 'succeeded', label: 'Room left' };
      await loadLists(true, ['rooms']);
    } catch (cause) { if (revision === selectionRevision) mutation = { phase: 'rejected', label: 'Leave failed', detail: asError(cause).message }; }
  }

  function updateTargetSummary(value: ChatTargetSnapshotDto | null): void {
    if (value?.conversation) conversations = mergeBy(conversations, [value.conversation], (item) => item.conversationId);
    // Only the room list adds rooms: a snapshot of a room left elsewhere must not bring it back.
    const room = value?.room;
    if (room) rooms = rooms.map(item => item.roomId === room.roomId ? room : item);
  }

  // The current rooms are few enough for one page, so a fresh page is the whole list.
  function keepNewerRooms(fresh: ChatRoomSummaryDto[]): ChatRoomSummaryDto[] {
    const loaded = new Map(rooms.map(item => [item.roomId, item]));
    return fresh.map(item => {
      const previous = loaded.get(item.roomId);
      return previous && wireInteger(previous.revision) > wireInteger(item.revision) ? previous : item;
    });
  }

  // A room left from another client closes here too.
  function leaveUnlistedRoom(): void {
    const current = target;
    if (current?.kind === 'room' && !roomCursor && !rooms.some(item => item.roomId === current.id)) selectTarget(null);
  }

  function atLatestMessage(): boolean {
    return !messagesElement || messagesElement.scrollHeight - messagesElement.scrollTop - messagesElement.clientHeight <= 2;
  }

  function markVisibleMessagesRead(): void {
    const value = targetSnapshot;
    // A list-only phone layout hides the thread; nothing in it has been seen.
    if (!value || !atLatestMessage() || document.visibilityState !== 'visible' || !messagesElement?.checkVisibility()) return;
    const last = value.messages.at(-1);
    const shown = messagesElement?.lastElementChild;
    const lastShown = shown?.hasAttribute('data-message-id') ? shown : [...shown?.querySelectorAll('[data-message-id]') ?? []].at(-1);
    if (!last || lastShown?.getAttribute('data-message-id') !== last.messageId) return;
    if (markedRead.get(value.targetId) === last.messageId) return;
    if (value.conversation && Number(value.conversation.unreadCount) > 0) {
      markedRead.set(value.targetId, last.messageId);
      void daemonApi.markConversationRead(value.targetId, last.messageId).catch(() => markedRead.delete(value.targetId));
    }
    if (value.room && Number(value.room.unreadCount) > 0) {
      markedRead.set(value.targetId, last.messageId);
      void daemonApi.markRoomRead(value.targetId, last.messageId).catch(() => markedRead.delete(value.targetId));
    }
  }

  function preview(message: ChatMessageDto | null | undefined): string { return message?.text.trim() || 'No messages yet'; }
  // Days are headings between messages; a message shows only its time, with the full date on hover.
  const messageTime = new Intl.DateTimeFormat(undefined, { hour: 'numeric', minute: '2-digit' });
  const messageDateTime = new Intl.DateTimeFormat(undefined, { dateStyle: 'full', timeStyle: 'short' });
  function mergeBy<T>(left: T[], right: T[], id: (value: T) => string): T[] { const values = new Map(left.map((item) => [id(item), item])); for (const item of right) values.set(id(item), item); return [...values.values()]; }
  function mergeFirstPage<T extends { revision: number }>(fresh: T[], loaded: T[], id: (value: T) => string): T[] {
    const existing = new Map(loaded.map((item) => [id(item), item]));
    const seen = new Set(fresh.map(id));
    return [
      ...fresh.map((item) => {
        const previous = existing.get(id(item));
        return previous && wireInteger(previous.revision) > wireInteger(item.revision) ? previous : item;
      }),
      ...loaded.filter((item) => !seen.has(id(item))),
    ];
  }
  function scheduleScrollToBottom(): void {
    const revision = selectionRevision;
    const container = messagesElement;
    const scrollTop = container?.scrollTop;
    requestAnimationFrame(() => {
      // A pending follow-to-bottom must not undo scrolling done in the meantime.
      if (revision === selectionRevision && container && container === messagesElement
          && container.scrollTop === scrollTop) {
        container.scrollTop = container.scrollHeight;
        markVisibleMessagesRead();
      }
    });
  }
  $effect(() => {
    draft;
    // On phones the box is hidden, and has no height to measure, until a chat is opened.
    threadOpen;
    resizeComposer();
  });
  function resizeComposer(): void {
    const node = composerTextarea;
    if (!node) return;
    // Measured, not assumed: an empty box (one row) and one line of text are the
    // same height whatever the font size. CSS max-height caps the growth.
    node.style.overflowY = 'hidden';
    node.style.height = 'auto';
    node.style.height = `${node.scrollHeight + node.offsetHeight - node.clientHeight}px`;
    node.style.overflowY = node.scrollHeight > node.clientHeight ? 'auto' : 'hidden';
    // Send stays left of the scrollbar, which runs along the field's edge.
    node.parentElement?.style.setProperty('--composer-scrollbar', `${node.offsetWidth - node.clientWidth}px`);
  }
  // A blank line is never sent, so the box holds none: every line in it is one message.
  // Enter is refused where it would leave a blank line (on an empty line, or at the start of
  // one), and where it would open more lines than one send takes; the line it opens counts.
  function newlineRefusal(input: HTMLTextAreaElement): 'blank' | 'limit' | null {
    const before = input.value.slice(0, input.selectionStart);
    const rest = input.value.slice(input.selectionEnd);
    if (!before.slice(before.lastIndexOf('\n') + 1).trim()) return 'blank';
    const opened = rest.split('\n', 1)[0]!.trim() ? 0 : 1;
    return sendLines(before + '\n' + rest).length + opened > maximumSendLines ? 'limit' : null;
  }
  function pasteComposerText(event: ClipboardEvent & { currentTarget: HTMLTextAreaElement }): void {
    const pasted = event.clipboardData?.getData('text/plain');
    // Text without line breaks, spaces included, goes in as it is.
    if (pasted === undefined || !/[\r\n\v\f\u0085\u2028\u2029]/.test(pasted)) return;
    const lines = sendLines(pasted).join('\n');
    if (lines === pasted) return;
    event.preventDefault();
    const input = event.currentTarget;
    input.setRangeText(lines, input.selectionStart, input.selectionEnd, 'end');
    setDraft(input.value);
  }
  function updateMention(input: HTMLTextAreaElement): void {
    const caret = input.selectionStart;
    const word = activeRoom && caret === input.selectionEnd ? /(?:^|\s)@(\S*)$/u.exec(input.value.slice(0, caret)) : null;
    const next = word ? { start: caret - word[1]!.length - 1, end: caret, query: word[1]! } : null;
    if (next?.query !== mention?.query || next?.start !== mention?.start) mentionIndex = 0;
    mention = next;
  }
  function completeMention(member: RoomMember): void {
    const input = composerTextarea;
    if (!input || !mention) return;
    input.setRangeText(`@${member.username} `, mention.start, mention.end, 'end');
    setDraft(input.value);
    mention = null;
    input.focus();
  }
  /** Moves through or takes the completion shown; true when the key was used for it. */
  function mentionKey(event: KeyboardEvent): boolean {
    if (!mentionMatches.length || event.isComposing) return false;
    const count = mentionMatches.length;
    if (event.key === 'ArrowDown' || event.key === 'ArrowUp') mentionIndex = (mentionIndex + (event.key === 'ArrowDown' ? 1 : count - 1)) % count;
    else if ((event.key === 'Enter' || event.key === 'Tab') && !event.ctrlKey && !event.metaKey && !event.shiftKey && !event.altKey)
      completeMention(mentionMatches[Math.min(mentionIndex, count - 1)]!);
    else if (event.key === 'Escape') mention = null;
    else return false;
    event.preventDefault();
    return true;
  }
  function asError(cause: unknown): Error { return cause instanceof Error ? cause : new Error(String(cause)); }
</script>

{#snippet sendState(message: ChatMessageDto)}
  <span class={`message-send-state ${message.state.toLowerCase()}`} title={message.state === 'Sent' ? 'Sent to the Soulseek server; recipient delivery is not confirmed.' : undefined}>{message.state}{message.failureReason ? ` · ${message.failureReason}` : ''}</span>
{/snippet}

{#snippet daySeparator(index: number)}
  {@const message = activeMessages[index]!}
  {#if startsNewDay(activeMessages[index - 1]?.occurredAtUtc, message.occurredAtUtc)}
    <div class="chat-day-separator" role="separator"><span>{chatDayLabel(message.occurredAtUtc)}</span></div>
  {/if}
{/snippet}

<svelte:document onvisibilitychange={markVisibleMessagesRead} />
<svelte:window onpopstate={() => (threadOpen = history.state?.chatThread === true)}
  onresize={resizeComposer}
  onkeydown={(event) => {
    if (event.isComposing) return;
    if (event.key === 'Escape') adding = null;
  }}
/>

{#if browsingRooms}
  <RoomBrowser joined={joinedRoomNames} onjoin={joinRoom} onclose={() => (browsingRooms = false)}/>
{/if}

<section class="page list-detail-page">
  <div class="list-detail" class:detail-open={threadOpen}>
    <aside class="list-detail-sidebar" aria-label="Chat destinations" bind:this={destinations}
      use:keyboardList={{ scope: 'chat', revision: [shownRooms, shownNewChats, shownConversations], field: 'chat-filter', contained: true }}>
      <div class="chat-filter">
        <ResultFilterControl id="chat-filter" bind:value={destinationFilter} placeholder="Filter rooms and users…"
          ariaLabel="Filter chats" onkeydown={openFirstDestination}/>
      </div>
      <section class="list-detail-section">
        <header class="list-detail-heading">
          <span>Rooms</span>
          <button type="button" class="button quiet icon-button small" data-action="browse-rooms" aria-label="Join room" title="Join room"
            onclick={() => { adding = null; browsingRooms = true; }}><Icon name="plus"/></button>
        </header>
        {#if !shownRooms.length}<p class="chat-sidebar-empty">{rooms.length ? 'No rooms match' : 'No rooms joined'}</p>{/if}
        <div class="list-detail-rows">
          {#each shownRooms as room (room.roomId)}
            <button type="button" class:active={target?.kind === 'room' && target.id === room.roomId} data-keyboard-item={room.roomId}
              class="choice list-detail-row chat-destination room"
              aria-current={target?.kind === 'room' && target.id === room.roomId ? 'page' : undefined}
              use:contextMenu={() => [
                { label: 'Open', onselect: () => { selectTarget({ kind: 'room', id: room.roomId }); showThread(); } },
                copyEntry('Copy room name', room.name),
                '-',
                { label: 'Leave room', danger: true, onselect: () => void leaveRoom(room.roomId) },
              ]}
              onclick={() => { selectTarget({ kind: 'room', id: room.roomId }); showThread(); }}>
              <span class="list-detail-row-copy">
                <strong><span class="room-mark" aria-hidden="true">#</span>{@render matchedText(room.name, destinationHighlight)}</strong>
                <small>{room.phase !== 'Joined' ? room.phase : preview(room.lastMessage)}</small>
              </span>
              {#if Number(room.unreadCount) > 0}<span class="count-badge">{room.unreadCount}</span>{/if}
            </button>
          {/each}
        </div>
      </section>
      <section class="list-detail-section users-section">
        <header class="list-detail-heading">
          <span>Users</span>
          <button type="button" class="button quiet icon-button small" aria-label="Message user" title="Message user"
            onclick={() => { adding = adding === 'user' ? null : 'user'; addDraft = ''; }}><Icon name="plus"/></button>
        </header>
        {#if adding === 'user'}
          <div class="chat-add-row">
            <!-- A Soulseek user to message, not a login: password managers are told to leave it alone. -->
            <input class="field" aria-label="User to message" placeholder="Soulseek user…" bind:value={addDraft}
              autocomplete="off" autocapitalize="none" spellcheck="false" data-1p-ignore data-lpignore="true" data-bwignore data-form-type="other"
              {@attach (node) => node.focus()}
              onkeydown={(event) => {
                if (event.isComposing) return;
                if (event.key === 'Enter') submitAdd();
                else if (event.key === 'Escape') adding = null;
              }}/>
            <button class="button" type="button" disabled={!addDraft.trim()} onclick={submitAdd}>Open</button>
          </div>
        {/if}
        {#if !shownConversations.length && !shownNewChats.length && adding !== 'user'}
          <p class="chat-sidebar-empty">{conversations.length || newChats.length ? 'No users match' : 'No conversations yet'}</p>
        {/if}
        <div class="list-detail-rows">
          {#each shownNewChats as username (username)}
            {@const active = target?.kind === 'draft' && target.username === username}
            <div class:active class="choice list-detail-row chat-destination user draft-target" data-keyboard-item={`new:${username}`}>
              <button type="button" class="chat-destination-open" data-keyboard-focus
                aria-label={`Open new chat with ${username}`} aria-current={active ? 'page' : undefined}
                onclick={() => { if (!active) openOrCreateConversation(username); showThread(); }}></button>
              <span class="list-detail-row-copy">
                <strong>{@render matchedText(username, destinationHighlight)}</strong>
                <small>{active && targetError ? 'History unavailable' : 'New chat'}</small>
              </span>
              <button type="button" class="button quiet icon-button small chat-destination-remove" data-action="remove-new-chat"
                aria-label={`Remove new chat with ${username}`} title="Remove"
                onclick={() => removeNewChat(username)}><Icon name="x"/></button>
            </div>
          {/each}
          {#each shownConversations as conversation (conversation.conversationId)}
            <div class:active={target?.kind === 'conversation' && target.id === conversation.conversationId}
              class="choice list-detail-row chat-destination user" data-keyboard-item={conversation.conversationId}
              use:contextMenu={() => [
                { label: 'Open', onselect: () => { selectTarget(conversationTarget(conversation)); showThread(); } },
                '-',
                { label: 'Profile', onselect: () => userActions.profile(conversation.username) },
                { label: 'Files', onselect: () => userActions.shares(conversation.username) },
                copyEntry('Copy username', conversation.username),
                '-',
                { label: 'Delete chat', danger: true, onselect: () => void deleteConversation(conversation.conversationId) },
              ]}>
              <button type="button" class="chat-destination-open" data-keyboard-focus
                aria-label={`Open conversation with ${conversation.username}`}
                aria-current={target?.kind === 'conversation' && target.id === conversation.conversationId ? 'page' : undefined}
                onclick={() => { selectTarget(conversationTarget(conversation)); showThread(); }}></button>
              <span class="list-detail-row-copy">
                <strong>{@render matchedText(conversation.username, destinationHighlight)}</strong>
                <small>{preview(conversation.lastMessage)}</small>
              </span>
              {#if Number(conversation.unreadCount) > 0}
                <span class="count-badge">{conversation.unreadCount}</span>
              {/if}
            </div>
          {/each}
        </div>
        {#if conversationCursor || roomCursor}
          <LoadMoreButton loading={listsLoading} onclick={() => void loadLists()}/>
        {/if}
      </section>
    </aside>

    <div class="panel chat-thread" class:with-members={activeRoom && membersShown && !membersOver}
      class:members-over={activeRoom && membersShown && membersOver} bind:clientWidth={threadWidth}>
      {#if target}
      <header class="chat-thread-heading">
        <button type="button" class="button quiet icon-button back-button chat-back-button" aria-label="Back to chats"
          onclick={() => showThread(false)}><svg viewBox="0 0 20 20" aria-hidden="true"><path d="M12.5 4.5L7 10l5.5 5.5M7.5 10H16" /></svg></button>
        {#if activeConversation || target?.kind === 'draft'}
          <div class="chat-thread-identity">
            {#if !activeUserBlocked && ['Online', 'Away', 'Offline', 'Checking'].includes(presence.state)}
              <span class={`presence-dot ${presence.state.toLowerCase()}`} aria-hidden="true"></span>
            {/if}
            <UsernameLink username={activeUsername ?? ''} actions={userActions}/>
            <small class:blocked={activeUserBlocked}
              data-presence={presence.state.toLowerCase()}>{activeUserBlocked ? 'Blocked · ' : ''}{presence.label}</small>
          </div>
        {:else if activeRoom}
          <div class="chat-thread-identity">
            <strong>#{activeRoom.name}</strong>
            <small>{activeRoom.kind === 'Private' ? 'Private room' : 'Public room'} · {formatCount(activeRoom.memberCount)} users{activeRoom.rosterComplete ? '' : ' · member list incomplete'}{activeRoom.phase !== 'Joined' ? ` · ${activeRoom.phase}` : ''}</small>
          </div>
        {/if}
        <div class="chat-thread-options">
          {#if activeRoom}
            <button type="button" class="button quiet icon-button chat-options-button" data-action="toggle-members"
              aria-label="Members" title="Members" aria-pressed={membersShown}
              onclick={() => showMembers(!membersShown)}><Icon name="user"/></button>
          {/if}
          {#if activeConversation || activeRoom}
            <MenuButton label="Chat options" icon="more" class="button quiet icon-button chat-options-button">
              {#snippet children(close)}
                {#if activeConversation}
                  <button type="button" role="menuitem" class="menu-item danger"
                    onclick={() => { close(); void deleteConversation(); }}>Delete chat</button>
                {:else if activeRoom}
                  <button type="button" role="menuitem" class="menu-item danger"
                    onclick={() => { close(); void leaveRoom(); }}>Leave room</button>
                {/if}
              {/snippet}
            </MenuButton>
          {/if}
        </div>
      </header>
      {/if}

      <div class="chat-resource-state">
        {#if (listsError || targetError) && !awaitingChat}
          <div class={`resource-state-notice ${liveStatus === 'offline' ? 'offline' : 'unavailable'}`} role="alert">
            <span class="resource-state-dot"></span>
            <span class="resource-state-copy">
              <strong>{liveStatus === 'offline' ? 'Daemon unavailable' : 'Chat unavailable'}</strong>
              <small>{liveStatus === 'offline' ? 'This can’t be loaded while the daemon is offline.' : (targetError ?? listsError)?.message}</small>
            </span>
            {#if liveStatus !== 'offline'}
              <button class="button" type="button" disabled={listsLoading || messagesLoading}
                onclick={() => void retryChat()}>Retry</button>
            {/if}
          </div>
        {/if}
        <MutationStatus state={mutation}/>
      </div>
      <div class="chat-messages" aria-live="polite" bind:this={messagesElement} onscroll={markVisibleMessagesRead}>
        {#if messageCursor}
          <LoadMoreButton loading={messagesLoading}
            onclick={() => void loadEarlier()}/>
        {/if}
        {#if messagesLoading && !activeMessages.length && target?.kind !== 'draft'}
          <LoadingIndicator label="Loading messages" />
        {:else if listsLoading && !target && !listsError}
          <LoadingIndicator label="Loading chat" />
        {:else if activeMessages.length === 0}
          {#if awaitingChat && !target}
            <EmptyState class="chat-empty-thread" title="Chat is not connected" detail="It becomes available once Sockseek is connected to Soulseek." />
          {:else if targetError || (listsError && !target)}
            <div class="chat-empty-thread"><strong>Messages unavailable</strong></div>
          {:else}
            <EmptyState class="chat-empty-thread"
              title={target?.kind === 'draft' ? 'New chat' : target ? 'No messages yet' : 'Choose a room or user'} />
          {/if}
        {:else if activeRoom}
          {#each activeMessages as message, index (message.messageId)}
            {@render daySeparator(index)}
            <!-- A sender's messages close together share one name and time, as in most chat apps. -->
            {@const continued = continuesFrom(activeMessages[index - 1], message, roomGroupWindowMs)}
            <div class:mine={message.direction === 'Outgoing'}
              class:send-failed={message.state === 'Failed'} class:continued
              class="room-message" data-message-id={message.messageId} use:contextMenu={() => messageMenu(message, true)}
              title={continued ? messageDateTime.format(new Date(message.occurredAtUtc)) : undefined}>
              {#if !continued}
                <div class="room-message-meta">
                  {#if message.direction === 'Outgoing'}
                    <span class="room-message-self">{message.sender}</span>
                  {:else}
                    <UsernameLink username={message.sender} actions={userActions}/>
                  {/if}
                  <time datetime={message.occurredAtUtc} title={messageDateTime.format(new Date(message.occurredAtUtc))}>{messageTime.format(new Date(message.occurredAtUtc))}</time>
                  {#if message.direction === 'Outgoing'}{@render sendState(message)}{/if}
                </div>
              {/if}
              <div class="message-body"><LinkifiedText text={message.text}/>{#if continued && message.direction === 'Outgoing' && message.state !== 'Sent'} {@render sendState(message)}{/if}</div>
            </div>
          {/each}
        {:else}
          {#each bursts as burst (burst.messages[0]!.messageId)}
            {@render daySeparator(burst.start)}
            {@const last = burst.messages.at(-1)!}
            <!-- Lines sent together, as a paste split into messages, read as one bubble. -->
            <div class:mine={last.direction === 'Outgoing'}
              class:send-failed={burst.messages.some(message => message.state === 'Failed')}
              class="direct-message-row">
              <div class="direct-message-bubble">
                {#each burst.messages as message (message.messageId)}
                  <div class="message-body" data-message-id={message.messageId} use:contextMenu={() => messageMenu(message, false)}
                    title={burst.messages.length > 1 ? messageDateTime.format(new Date(message.occurredAtUtc)) : undefined}><LinkifiedText text={message.text}/>{#if message !== last && message.direction === 'Outgoing' && message.state !== 'Sent'} {@render sendState(message)}{/if}</div>
                {/each}
                <div class="direct-message-meta">
                  <time datetime={last.occurredAtUtc} title={messageDateTime.format(new Date(last.occurredAtUtc))}>{messageTime.format(new Date(last.occurredAtUtc))}</time>
                  {#if last.direction === 'Outgoing'}{@render sendState(last)}{/if}
                </div>
              </div>
            </div>
          {/each}
        {/if}
      </div>
      {#if activeRoom && membersShown}
        <RoomMembers {roster} over={membersOver} {userActions}
          onclose={() => showMembers(false)}/>
      {/if}
      {#if target}
      <div class="chat-composer">
        {#if liveStatus === 'offline'}
          <span class="composer-state">Chat disabled · Daemon unavailable</span>
        {:else if liveStatus !== 'connected'}
          <span class="composer-state">Chat {liveStatus === 'reconnecting' ? 'reconnecting' : liveStatus === 'connecting' ? 'connecting' : 'unavailable'}</span>
        {:else if runtime?.state !== 'Ready'}
          <span class="composer-state">Chat {(runtime?.state ?? 'Unavailable').toLowerCase()}{runtime?.reason ? ` · ${runtime.reason}` : ''}</span>
        {/if}
        {#if draftLineCount > 1 || draftOverLimit}
          <small class="composer-split" class:over={draftOverLimit} data-testid="composer-split"
            style:visibility={mentionMatches.length ? 'hidden' : null}
            title="Soulseek messages cannot contain line breaks.">
            {draftOverLimit ? `Up to ${maximumSendLines} lines can be sent at once` : `Each line is sent as its own message (${draftLineCount})`}</small>
        {/if}
        <div class="chat-composer-row field-group">
          {#if mentionMatches.length}
            <div class="popover-panel mention-completions" id="mention-completions" role="listbox" aria-label="Room members"
              data-testid="mention-completions">
              {#each mentionMatches as member, index (member.username)}
                <button type="button" class="menu-item" role="option" id={`mention-${index}`} tabindex="-1"
                  aria-selected={index === mentionIndex} class:active={index === mentionIndex} data-username={member.username}
                  onpointerdown={(event) => event.preventDefault()} onclick={() => completeMention(member)}>
                  <bdi>{member.username}</bdi>
                </button>
              {/each}
            </div>
          {/if}
          <textarea rows="1" wrap="soft" aria-label="Message"
            aria-autocomplete={activeRoom ? 'list' : undefined} aria-controls={mentionMatches.length ? 'mention-completions' : undefined}
            aria-activedescendant={mentionMatches.length ? `mention-${mentionIndex}` : undefined}
            placeholder={activeRoom ? `Message #${activeRoom.name}…` : activeUsername ? `Message ${activeUsername}…` : 'Message…'}
            bind:value={() => draft, setDraft} bind:this={composerTextarea} disabled={composerDisabled}
            oninput={(event) => { lineLimitHit = false; updateMention(event.currentTarget); }} onpaste={pasteComposerText}
            onclick={(event) => updateMention(event.currentTarget)} onblur={() => (mention = null)}
            onkeyup={(event) => { if (event.key.startsWith('Arrow') && !mentionMatches.length || event.key === 'Home' || event.key === 'End') updateMention(event.currentTarget); }}
            onkeydown={(event) => {
              if (mentionKey(event)) return;
              // Escape closes a completion first, then leaves the box; the draft stays.
              if (event.key === 'Escape' && !event.isComposing) { event.currentTarget.blur(); return; }
              // Enter starts a new line, which is sent as a message of its own. Ctrl+Enter sends.
              if (event.key !== 'Enter' || event.isComposing) return;
              if (event.ctrlKey || event.metaKey) { event.preventDefault(); void sendMessage(); }
              else {
                const refusal = newlineRefusal(event.currentTarget);
                if (refusal) event.preventDefault();
                if (refusal === 'limit') lineLimitHit = true;
              }
            }}></textarea>
          <button class="button quiet" type="button" title="Send (Ctrl+Enter)" disabled={composerDisabled || !draft.trim() || draftLineCount > maximumSendLines}
            onclick={() => void sendMessage()}>Send</button>
        </div>
      </div>
      {/if}
    </div>
  </div>
</section>
