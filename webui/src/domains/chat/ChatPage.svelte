<script lang="ts">
  import { phoneLayout } from '../../app/phone.svelte';
  import { userPresence } from '../users/presence.svelte';
  import EmptyState from '../../components/EmptyState.svelte';
  import LoadingIndicator from '../../components/LoadingIndicator.svelte';
  import { randomUUID } from '../../app/uuid';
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
  import LoadMoreButton from '../../components/LoadMoreButton.svelte';
  import MutationStatus, { type MutationState } from '../../components/MutationStatus.svelte';
  import MenuButton from '../../components/MenuButton.svelte';
  import { contextMenu, copyEntry, type MenuEntries } from '../../lib/menu.svelte';
  import { userSubmenu } from '../users/user-menu';
  import { type ChatTarget as Target, type createChatDrafts, mergeMessages, snapshotNeedsHistory, startsNewDay, chatDayLabel } from './messages';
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
  function setDraft(text: string): void {
    if (!target) return;
    const key = draftKey(target);
    if (text) drafts.text.set(key, text);
    else drafts.text.delete(key);
  }
  let composerTextarea = $state<HTMLTextAreaElement | null>(null);
  let adding = $state<'room' | 'user' | null>(null);
  let addDraft = $state('');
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
  let activeUsername = $derived(target && target.kind !== 'room' ? target.username : null);
  let activeUserBlocked = $derived(activeConversation?.privateMessagesBlocked ?? false);
  const presence = userPresence(() => activeUsername, () => liveClient, () => liveStatus);
  let activeMessages = $derived(mergeMessages(historicalMessages, targetSnapshot?.messages ?? []));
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

  $effect(() => {
    const currentTarget = target;
    const status = liveStatus;
    if (!currentTarget || currentTarget.kind === 'draft') return;
    const request = ++activation;
    void activate(currentTarget, status === 'connected', request);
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
          ? await daemonApi.getChatRooms(reset ? null : roomCursor, limit)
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
          const selected = activeRoom;
          rooms = reset
            ? mergeFirstPage(page.items, selected ? [selected] : [], item => item.roomId)
            : mergeBy(rooms, page.items, item => item.roomId);
          roomCursor = page.nextCursor ?? null;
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
        page: kind === 'rooms' ? await daemonApi.getChatRooms(null) : await daemonApi.getConversations(null),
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
          rooms = mergeFirstPage(page.items, rooms, (item) => item.roomId);
          if (!loadedLists.has(kind)) roomCursor = page.nextCursor ?? null;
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
      if (revision === selectionRevision && request === activation && container === messagesElement
          && container && anchor?.isConnected && anchorTop !== undefined) {
        container.scrollTop += anchor.getBoundingClientRect().top - anchorTop;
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
    if (!acceptComposerText(text)) return;
    const selected = target;
    const revision = selectionRevision;
    const key = draftKey(selected);
    const retry = drafts.unconfirmed.get(key);
    const messageId = retry?.text === text ? retry.id : randomUUID();
    drafts.unconfirmed.set(key, { text, id: messageId });
    mutation = { phase: 'pending', label: 'Sending…' };
    setDraft('');
    try {
      const message = selected.kind === 'draft'
        ? await daemonApi.sendPrivateMessage(selected.username, text, messageId)
        : selected.kind === 'conversation'
          ? await daemonApi.sendConversationMessage(selected.id, text, messageId)
          : await daemonApi.sendRoomMessage(selected.id, text, messageId);
      if (drafts.unconfirmed.get(key)?.id === messageId) drafts.unconfirmed.delete(key);
      if (revision !== selectionRevision) return;
      historicalMessages = mergeMessages(historicalMessages, [message]);
      mutation = { phase: message.state === 'Failed' ? 'rejected' : 'succeeded', label: message.state === 'Failed' ? 'Message failed' : 'Message sent', detail: message.failureReason ?? undefined };
      if (selected.kind === 'draft') {
        const username = selected.username;
        await loadLists(true, ['conversations']);
        if (revision !== selectionRevision) return;
        const created = conversations.find((item) => item.conversationId === message.targetId || item.username === username);
        if (created) selectTarget(conversationTarget(created));
      }
      scheduleScrollToBottom();
    } catch (cause) {
      if (drafts.unconfirmed.get(key)?.id !== messageId) return;
      if (!drafts.text.has(key)) drafts.text.set(key, text);
      if (revision !== selectionRevision) return;
      mutation = { phase: 'rejected', label: 'Send unconfirmed', detail: asError(cause).message };
    }
  }

  async function joinRoom(): Promise<void> {
    const name = addDraft.trim();
    if (!name) return;
    mutation = { phase: 'pending', label: 'Joining room…' };
    try {
      const room = await daemonApi.joinRoom(name);
      rooms = mergeBy([], [room, ...rooms], (item) => item.roomId);
      adding = null;
      addDraft = '';
      selectTarget({ kind: 'room', id: room.roomId });
      showThread();
      mutation = { phase: 'succeeded', label: 'Room joined' };
    } catch (cause) { mutation = { phase: 'rejected', label: 'Join failed', detail: asError(cause).message }; }
  }

  function submitAdd(): void {
    if (adding === 'room') void joinRoom();
    else if (adding === 'user') { openOrCreateConversation(addDraft); addDraft = ''; adding = null; showThread(); }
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
    if (value?.room) rooms = mergeBy(rooms, [value.room], (item) => item.roomId);
  }

  function atLatestMessage(): boolean {
    return !messagesElement || messagesElement.scrollHeight - messagesElement.scrollTop - messagesElement.clientHeight <= 2;
  }

  function markVisibleMessagesRead(): void {
    const value = targetSnapshot;
    // A list-only phone layout hides the thread; nothing in it has been seen.
    if (!value || !atLatestMessage() || document.visibilityState !== 'visible' || !messagesElement?.checkVisibility()) return;
    const last = value.messages.at(-1);
    if (!last || messagesElement?.lastElementChild?.getAttribute('data-message-id') !== last.messageId) return;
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
  }
  function pasteComposerText(event: ClipboardEvent & { currentTarget: HTMLTextAreaElement }): void {
    const pasted = event.clipboardData?.getData('text/plain');
    if (pasted === undefined) return;
    const singleLine = pasted.replace(/\r\n|[\r\n\v\f\u0085\u2028\u2029]/g, ' ');
    if (singleLine === pasted) return;
    event.preventDefault();
    const input = event.currentTarget;
    input.setRangeText(singleLine, input.selectionStart ?? input.value.length, input.selectionEnd ?? input.value.length, 'end');
    setDraft(input.value);
  }
  function acceptComposerText(text: string): boolean {
    if (!/[\r\n]/.test(text)) return true;
    mutation = { phase: 'rejected', label: 'Soulseek messages cannot contain line breaks.' };
    return false;
  }
  function asError(cause: unknown): Error { return cause instanceof Error ? cause : new Error(String(cause)); }
</script>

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

<section class="page list-detail-page">
  <div class="list-detail" class:detail-open={threadOpen}>
    <aside class="list-detail-sidebar" aria-label="Chat destinations">
      <section class="list-detail-section">
        <header class="list-detail-heading">
          <span>Rooms</span>
          <button type="button" class="button quiet chat-add-button" aria-label="Join room" title="Join room"
            onclick={() => { adding = adding === 'room' ? null : 'room'; addDraft = ''; }}>+</button>
        </header>
        {#if adding === 'room'}
          <div class="chat-add-row">
            <input class="field" aria-label="Room name" placeholder="Room name…" bind:value={addDraft}
              onkeydown={(event) => {
                if (event.isComposing) return;
                if (event.key === 'Enter') submitAdd();
                else if (event.key === 'Escape') adding = null;
              }}/>
            <button class="button" type="button" disabled={!addDraft.trim()} onclick={submitAdd}>Join</button>
          </div>
        {/if}
        {#if !rooms.length && adding !== 'room'}<p class="chat-sidebar-empty">No rooms joined</p>{/if}
        <div class="list-detail-rows">
          {#each rooms as room (room.roomId)}
            <button type="button" class:active={target?.kind === 'room' && target.id === room.roomId}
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
                <strong><span class="room-mark" aria-hidden="true">#</span>{room.name}</strong>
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
          <button type="button" class="button quiet chat-add-button" aria-label="Message user" title="Message user"
            onclick={() => { adding = adding === 'user' ? null : 'user'; addDraft = ''; }}>+</button>
        </header>
        {#if adding === 'user'}
          <div class="chat-add-row">
            <input class="field" aria-label="Username" placeholder="Username…" bind:value={addDraft}
              onkeydown={(event) => {
                if (event.isComposing) return;
                if (event.key === 'Enter') submitAdd();
                else if (event.key === 'Escape') adding = null;
              }}/>
            <button class="button" type="button" disabled={!addDraft.trim()} onclick={submitAdd}>Open</button>
          </div>
        {/if}
        {#if !conversations.length && !newChats.length && adding !== 'user'}<p class="chat-sidebar-empty">No conversations yet</p>{/if}
        <div class="list-detail-rows">
          {#each newChats as username (username)}
            {@const active = target?.kind === 'draft' && target.username === username}
            <div class:active class="choice list-detail-row chat-destination user draft-target">
              <button type="button" class="chat-destination-open"
                aria-label={`Open new chat with ${username}`} aria-current={active ? 'page' : undefined}
                onclick={() => { if (!active) openOrCreateConversation(username); showThread(); }}></button>
              <span class="list-detail-row-copy">
                <strong>{username}</strong>
                <small>{active && targetError ? 'History unavailable' : 'New chat'}</small>
              </span>
              <button type="button" class="button quiet chat-destination-remove" data-action="remove-new-chat"
                aria-label={`Remove new chat with ${username}`} title="Remove"
                onclick={() => removeNewChat(username)}><Icon name="x"/></button>
            </div>
          {/each}
          {#each conversations as conversation (conversation.conversationId)}
            <div class:active={target?.kind === 'conversation' && target.id === conversation.conversationId}
              class="choice list-detail-row chat-destination user"
              use:contextMenu={() => [
                { label: 'Open', onselect: () => { selectTarget(conversationTarget(conversation)); showThread(); } },
                '-',
                { label: 'Profile', onselect: () => userActions.profile(conversation.username) },
                { label: 'Files', onselect: () => userActions.shares(conversation.username) },
                copyEntry('Copy username', conversation.username),
                '-',
                { label: 'Delete chat', danger: true, onselect: () => void deleteConversation(conversation.conversationId) },
              ]}>
              <button type="button" class="chat-destination-open"
                aria-label={`Open conversation with ${conversation.username}`}
                aria-current={target?.kind === 'conversation' && target.id === conversation.conversationId ? 'page' : undefined}
                onclick={() => { selectTarget(conversationTarget(conversation)); showThread(); }}></button>
              <span class="list-detail-row-copy">
                <strong>{conversation.username}</strong>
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

    <div class="panel chat-thread">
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
          {#if activeConversation || activeRoom}
            <MenuButton label="Chat options" icon="more" class="button quiet chat-options-button">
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
            <div class:mine={message.direction === 'Outgoing'}
              class:send-failed={message.state === 'Failed'}
              class="room-message" data-message-id={message.messageId} use:contextMenu={() => messageMenu(message, true)}>
              <div class="room-message-meta">
                {#if message.direction === 'Outgoing'}
                  <span class="room-message-self">{message.sender}</span>
                {:else}
                  <UsernameLink username={message.sender} actions={userActions}/>
                {/if}
                <time datetime={message.occurredAtUtc} title={messageDateTime.format(new Date(message.occurredAtUtc))}>{messageTime.format(new Date(message.occurredAtUtc))}</time>
                {#if message.direction === 'Outgoing'}
                  <span class={`message-send-state ${message.state.toLowerCase()}`} title={message.state === 'Sent' ? 'Sent to the Soulseek server; recipient delivery is not confirmed.' : undefined}>{message.state}{message.failureReason ? ` · ${message.failureReason}` : ''}</span>
                {/if}
              </div>
              <div class="message-body"><LinkifiedText text={message.text}/></div>
            </div>
          {/each}
        {:else}
          {#each activeMessages as message, index (message.messageId)}
            {@render daySeparator(index)}
            <div class:mine={message.direction === 'Outgoing'}
              class:send-failed={message.state === 'Failed'}
              class="direct-message-row" data-message-id={message.messageId}>
              <div class="direct-message-bubble" use:contextMenu={() => messageMenu(message, false)}>
                <div class="message-body"><LinkifiedText text={message.text}/></div>
                <div class="direct-message-meta">
                  <time datetime={message.occurredAtUtc} title={messageDateTime.format(new Date(message.occurredAtUtc))}>{messageTime.format(new Date(message.occurredAtUtc))}</time>
                  {#if message.direction === 'Outgoing'}
                    <span class={`message-send-state ${message.state.toLowerCase()}`} title={message.state === 'Sent' ? 'Sent to the Soulseek server; recipient delivery is not confirmed.' : undefined}>{message.state}{message.failureReason ? ` · ${message.failureReason}` : ''}</span>
                  {/if}
                </div>
              </div>
            </div>
          {/each}
        {/if}
      </div>
      {#if target}
      <div class="chat-composer">
        {#if liveStatus === 'offline'}
          <span class="composer-state">Chat disabled · Daemon unavailable</span>
        {:else if liveStatus !== 'connected'}
          <span class="composer-state">Chat {liveStatus === 'reconnecting' ? 'reconnecting' : liveStatus === 'connecting' ? 'connecting' : 'unavailable'}</span>
        {:else if runtime?.state !== 'Ready'}
          <span class="composer-state">Chat {(runtime?.state ?? 'Unavailable').toLowerCase()}{runtime?.reason ? ` · ${runtime.reason}` : ''}</span>
        {/if}
        <div class="chat-composer-row field-group">
          <textarea rows="1" wrap="soft" aria-label="Message"
            placeholder={activeRoom ? `Message #${activeRoom.name}…` : activeUsername ? `Message ${activeUsername}…` : 'Message…'}
            bind:value={() => draft, setDraft} bind:this={composerTextarea} disabled={composerDisabled}
            onpaste={pasteComposerText}
            ondrop={(event) => { if (!acceptComposerText(event.dataTransfer?.getData('text/plain') ?? '')) event.preventDefault(); }}
            onkeydown={(event) => {
              if (event.key === 'Enter' && !event.isComposing) {
                event.preventDefault();
                if (event.ctrlKey || event.metaKey) void sendMessage();
              }
            }}></textarea>
          <button class="button quiet" type="button" title="Send (Ctrl+Enter)" disabled={composerDisabled || !draft.trim()}
            onclick={() => void sendMessage()}>Send</button>
        </div>
      </div>
      {/if}
    </div>
  </div>
</section>
