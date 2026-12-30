import { test, expect, deferInitialDaemonSnapshot, failedRead } from './fixtures';
import type { Schema } from '../src/api/types';
import type { Request, WebSocketRoute } from '@playwright/test';

test('keeps private-chat presence live without loading the full profile', async ({ page, daemon }) => {
  const seeded = await page.request.post('/api/chat/private-messages', {
    data: { username: 'Presence Peer', text: 'Hello', messageId: crypto.randomUUID() },
  });
  expect(seeded.ok()).toBeTruthy();
  let profileRequests = 0;
  page.on('request', request => {
    if (/\/api\/users\/[^/]+\/profile$/.test(new URL(request.url()).pathname)) profileRequests++;
  });
  await page.goto('/chat/users/Presence%20Peer');
  const presence = page.locator('.chat-thread-identity [data-presence]');
  await expect(presence).toHaveAttribute('data-presence', 'online');
  await daemon.command('presence-away');
  await expect(presence).toHaveAttribute('data-presence', 'away');
  await expect(page.locator('.chat-messages')).toContainText('Hello');
  // Desktop shows the list and conversation together; only phones need a way back.
  await expect(page.getByRole('button', { name: 'Back to chats', exact: true })).toBeHidden();
  for (const width of [1440, 390]) {
    await page.setViewportSize({ width, height: 900 });
    const topGap = await page.locator('.chat-messages').evaluate((messages) =>
      messages.firstElementChild!.getBoundingClientRect().top - messages.getBoundingClientRect().top);
    expect(topGap).toBeLessThan(50);
    const bubbleClearance = await page.locator('.direct-message-row.mine .direct-message-bubble').first().evaluate(bubble => {
      const pane = bubble.closest('.chat-messages')!;
      return pane.getBoundingClientRect().left + pane.clientWidth - bubble.getBoundingClientRect().right;
    });
    expect(bubbleClearance).toBeGreaterThanOrEqual(12);

  }
  const composer = page.getByRole('textbox', { name: 'Message', exact: true });
  const oneLine = await composer.evaluate((node) => node.getBoundingClientRect().height);
  const longText = 'Long text should wrap visually without adding newline characters. '.repeat(12);
  for (const width of [1440, 390]) {
    await page.setViewportSize({ width, height: 900 });
    await composer.fill(longText);
    await expect(composer).toHaveValue(longText);
    const dimensions = await composer.evaluate(node => ({
      height: node.getBoundingClientRect().height, width: node.clientWidth, contentWidth: node.scrollWidth,
    }));
    expect(dimensions.height).toBeGreaterThan(oneLine);
    expect(dimensions.contentWidth).toBeLessThanOrEqual(dimensions.width);
    await composer.clear();
    expect(await composer.evaluate(node => node.getBoundingClientRect().height)).toBe(oneLine);
  }
  // Phones: navigation is a bottom tab bar, and chat shows the list or one conversation.
  await page.setViewportSize({ width: 390, height: 844 });
  const tab = await page.getByRole('navigation', { name: 'Primary navigation' }).getByRole('button', { name: 'Overview' }).boundingBox();
  expect(tab!.y + tab!.height).toBeGreaterThan(844 - 60);
  await page.getByRole('button', { name: 'Back to chats', exact: true }).click();
  await expect(page.locator('.chat-thread')).toBeHidden();
  await page.getByRole('button', { name: 'Open conversation with Presence Peer', exact: true }).click();
  await expect(page.locator('.chat-messages')).toContainText('Hello');
  await expect(page.locator('.list-detail-sidebar')).toBeHidden();
  // The conversation fills the screen: its input sits just above the tab bar.
  const composerBox = await page.locator('.chat-composer').boundingBox();
  expect(composerBox!.y + composerBox!.height).toBeGreaterThan(844 - 100);
  await page.goBack();
  await expect(page.locator('.list-detail-sidebar')).toBeVisible();
  await expect(page.locator('.chat-thread')).toBeHidden();
  await expect(page).toHaveURL(/\/chat/);
  // Loaded on the list, the message box is hidden until a conversation opens.
  await page.goto('/chat');
  await page.getByRole('button', { name: 'Open conversation with Presence Peer', exact: true }).click();
  await expect.poll(() => composer.evaluate(node => node.getBoundingClientRect().height)).toBe(oneLine);
  // The Search tab opens straight into typing.
  await page.getByRole('navigation', { name: 'Primary navigation' }).getByRole('button', { name: 'Searches' }).click();
  await expect(page.locator('#global-search-simple')).toBeFocused();
  await page.setViewportSize({ width: 1440, height: 900 });
  await page.goto('/chat/users/New%20Peer');
  await expect(presence).toHaveAttribute('data-presence', 'online');
  expect(profileRequests).toBe(0);
});

test('shows an unread room message while another chat is open and clears it on selection', async ({ page, daemon }) => {
  let roomListReads = 0;
  page.on('request', (request) => {
    if (request.method() === 'GET' && new URL(request.url()).pathname === '/api/chat/rooms') roomListReads++;
  });
  const seeded = await page.request.post('/api/chat/private-messages', {
    data: { username: 'Other Peer', text: 'Stay in this conversation', messageId: crypto.randomUUID() },
  });
  expect(seeded.ok()).toBeTruthy();
  const room = await page.request.post('/api/chat/rooms', { data: { roomName: 'room', remember: true } });
  expect(room.ok(), await room.text()).toBeTruthy();
  await page.goto('/chat');
  await expect(page.locator('.chat-thread-identity')).toContainText('Other Peer');
  await daemon.command('incoming-room-chat');
  const roomRow = page.locator('.chat-destination.room');
  await expect(roomRow.locator('.count-badge')).toHaveText('1');
  // A room message that does not mention you counts only in its room.
  await expect(page.getByRole('navigation', { name: 'Primary navigation' })
    .getByRole('button', { name: /Chat/ }).locator('.count-badge')).toHaveCount(0);
  await expect(page.locator('.chat-thread-identity')).toContainText('Other Peer');
  expect(roomListReads).toBeLessThanOrEqual(2); // Initial page plus one coalesced unread refresh.
  await roomRow.click();
  await expect(page.locator('.chat-messages')).toContainText('anyone heard the new Broadcast archival release?');
  await expect(roomRow.locator('.count-badge')).toHaveCount(0);
  const message = page.locator('.room-message').filter({ hasText: 'anyone heard the new Broadcast archival release?' });
  await expect(message).toBeVisible();
  await expect(message.locator('.room-message-meta')).toContainText('neonrain');
  await expect(message.locator('.message-body')).toHaveText('anyone heard the new Broadcast archival release?');
  // The members stand beside the room and follow the status the server pushes.
  const member = page.getByTestId('room-members').locator('[data-username="neonrain"]');
  await expect(member.locator('.presence-dot')).toHaveClass(/online/);
  await daemon.command('room-member-away');
  await expect(member.locator('.presence-dot')).toHaveClass(/away/);
  await page.getByRole('textbox', { name: 'Filter members' }).focus();
  await page.keyboard.press('ArrowDown');
  await page.keyboard.press('ArrowDown');
  await expect(page.getByTestId('room-members').locator('[data-username="quietfox"] .username-link')).toBeFocused();
  // "@" completes the room's members' names.
  const composer = page.getByRole('textbox', { name: 'Message', exact: true });
  await composer.type('thanks @QUI');
  const completions = page.getByTestId('mention-completions');
  await expect(completions.getByRole('option')).toHaveCount(1);
  await expect(completions.getByRole('option')).toHaveAttribute('data-username', 'quietfox');
  await composer.press('Tab');
  await expect(composer).toHaveValue('thanks @quietfox ');
  await expect(completions).toHaveCount(0);
  await composer.press('Escape');
  await expect(composer).not.toBeFocused();
  await expect(composer).toHaveValue('thanks @quietfox ');
  // The filter narrows rooms and users alike.
  const filter = page.getByRole('textbox', { name: 'Filter chats', exact: true });
  await filter.fill('PEER');
  await expect(roomRow).toHaveCount(0);
  await expect(page.locator('.chat-destination.user')).toHaveCount(1);
  await filter.fill('roo');
  await expect(roomRow).toHaveCount(1);
  await expect(page.locator('.chat-destination.user')).toHaveCount(0);
  // Escape leaves the filter, and F returns to it.
  await filter.press('Escape');
  await expect(filter).not.toBeFocused();
  await page.keyboard.press('f');
  await expect(filter).toBeFocused();
  await filter.fill('');
  await expect(page.locator('.chat-destination.user')).toHaveCount(1);
  // Arrow keys move from the filter through the rooms and users, and back up to it.
  await filter.press('ArrowDown');
  await expect(roomRow).toBeFocused();
  await page.keyboard.press('ArrowDown');
  await expect(page.getByRole('button', { name: 'Open conversation with Other Peer' })).toBeFocused();
  await page.keyboard.press('Enter');
  await expect(page.locator('.chat-thread-identity')).toContainText('Other Peer');
  await filter.focus();
  await page.keyboard.press('ArrowDown');
  await page.keyboard.press('ArrowUp');
  await expect(filter).toBeFocused();
});

test('joins a typed room from the room list even when the list is unavailable', async ({ page }) => {
  await page.route('**/api/chat/rooms/available*', route => route.fulfill(failedRead));
  await page.goto('/chat');
  await page.locator('[data-action="browse-rooms"]').click();
  const browser = page.getByTestId('room-browser');
  await expect(browser.locator('[role="alert"]')).toBeVisible();
  await browser.getByRole('textbox', { name: 'Filter rooms' }).fill('room');
  await expect(browser.locator('[data-action="join-typed-room"]')).toHaveClass(/result-current/);
  await page.keyboard.press('Enter');
  await expect(browser).toHaveCount(0);
  await expect(page.locator('.chat-destination.room')).toHaveCount(1);
  await expect(page.locator('.chat-thread-identity')).toContainText('#room');
});

test('recovers a silently missed chat batch without a connection transition', async ({ page }) => {
  const seed = await page.request.post('/api/chat/private-messages', {
    data: { username: 'Gap Peer', text: 'Before gap', messageId: crypto.randomUUID() },
  });
  expect(seed.ok()).toBeTruthy();
  const conversationId = ((await seed.json()) as Schema<'ChatMessageDto'>).targetId;
  let snapshotReads = 0;
  let subscribed!: () => void;
  const ready = new Promise<void>(resolve => { subscribed = resolve; });
  page.on('response', response => {
    if (new URL(response.url()).pathname === `/api/chat/conversations/${conversationId}/snapshot`
      && response.ok() && ++snapshotReads >= 2) subscribed();
  });
  let dropped!: () => void;
  const missed = new Promise<void>(resolve => { dropped = resolve; });
  let didDrop = false;
  await page.routeWebSocket('**/api/events?**', route => {
    const server = route.connectToServer();
    server.onMessage(message => {
      if (!didDrop && String(message).includes('Missed while connected')) {
        didDrop = true;
        dropped();
        return;
      }
      route.send(message);
    });
  });
  await page.goto('/chat/users/Gap%20Peer');
  await ready;
  const messages = page.locator('.chat-messages');
  await expect(messages).toContainText('Before gap');
  const status = page.locator('.connection-status').locator('strong').last();
  await expect(status).toContainText('Logged in');
  const send = async (text: string) => {
    const response = await page.request.post('/api/chat/private-messages', {
      data: { username: 'Gap Peer', text, messageId: crypto.randomUUID() },
    });
    expect(response.ok()).toBeTruthy();
  };
  await send('Missed while connected');
  await missed;
  await send('After the gap');
  await expect(messages.getByText('Missed while connected', { exact: true })).toBeAttached();
  await expect(messages.getByText('After the gap', { exact: true })).toBeAttached();
  await expect(messages.locator('[data-message-id]')).toHaveCount(3);
  await expect(status).toContainText('Logged in');
  expect(snapshotReads).toBeGreaterThan(2);
});

test('preserves reading position and catches up across a multi-page connection outage', async ({ page, daemon }) => {
  await page.clock.install();
  let socket: WebSocketRoute | undefined;
  let outage = false;
  let restoreConnection!: () => void;
  const connectionRestored = new Promise<void>(resolve => { restoreConnection = resolve; });
  await page.route('**/api/events/negotiate?**', async route => {
    if (outage) await connectionRestored;
    await route.continue();
  });
  await page.routeWebSocket('**/api/events?**', route => {
    if (outage) void route.close({ code: 1012, reason: 'E2E network unavailable' });
    else { socket = route; route.connectToServer(); }
  });
  const send = async (text: string, username = 'Reconnect Peer') => {
    const response = await page.request.post('/api/chat/private-messages', {
      data: { username, text, messageId: crypto.randomUUID() },
    });
    expect(response.ok()).toBeTruthy();
  };
  await send(Array.from({ length: 300 }, (_, i) => `Reading line ${i}`).join(' '));
  await page.goto('/chat/users/Reconnect%20Peer');
  const status = page.locator('.connection-status').locator('strong').last();
  await expect(status).toContainText('Logged in');
  const presence = page.locator('.chat-thread-identity [data-presence]');
  await expect(presence).toHaveAttribute('data-presence', 'online');
  const messages = page.locator('.chat-messages');
  await expect(messages).toContainText('Reading line 59');
  await messages.evaluate(async element => {
    await new Promise(requestAnimationFrame);
    element.scrollTop = 0;
  });
  outage = true;
  try {
    await socket!.close({ code: 1012, reason: 'E2E interruption' });
    await expect(status).toHaveText('Daemon reconnecting');
    await expect(presence).toHaveAttribute('data-presence', 'disconnected');
    await send('I found the other recording.', 'Another collector');
    // Cross one history page, not a load test. Recovery must not silently skip
    // the first messages received while the browser's live transport was down.
    await daemon.command('seed-chat-outage');
  } finally {
    outage = false;
    restoreConnection();
  }
  await page.clock.fastForward(2_000); // Resume SignalR without waiting for its retry delay.
  await expect(status).toContainText('Logged in');
  await expect(presence).toHaveAttribute('data-presence', 'online');
  await expect(page.getByRole('button', { name: 'Open conversation with Another collector', exact: true })).toBeVisible();
  await expect(messages.getByText('Offline 502', { exact: true })).toBeAttached();
  await expect(messages.getByText('Offline 000', { exact: true })).toBeAttached();
  await expect(messages.locator('[data-message-id]')).toHaveCount(504);
  await messages.evaluate(() => new Promise(requestAnimationFrame));
  expect(await messages.evaluate(element => element.scrollTop)).toBeLessThanOrEqual(2);
  await expect(messages).toContainText('Reading line 59');
});

test('recovers failed conversation loading without losing a composed draft', async ({ page }) => {
  const seeded = await page.request.post('/api/chat/private-messages', { data: { username: 'Peer', text: 'Retained message', messageId: crypto.randomUUID() } });
  expect(seeded.ok()).toBeTruthy();
  const message = await seeded.json() as Schema<'ChatMessageDto'>;
  const route = `**/api/chat/conversations/${message.targetId}/messages?**`;
  const releaseSnapshot = await deferInitialDaemonSnapshot(page);
  try {
    await page.route(route, (request) => request.fulfill(failedRead));
    await page.goto('/chat');
    await expect(page.getByRole('alert')).toContainText('Chat unavailable');
    await expect(page.locator('.chat-messages')).toContainText('Messages unavailable');
    await expect(page.locator('.chat-messages')).not.toContainText('No messages yet');
    const composer = page.getByRole('textbox', { name: 'Message', exact: true });
    releaseSnapshot();
    await expect(composer).toBeEnabled();
    await expect(page.getByRole('alert')).toContainText('Chat unavailable');
    await composer.fill('Draft survives retry');
    await page.unroute(route);
    await page.getByRole('button', { name: 'Retry', exact: true }).click();
    await expect(page.locator('.chat-messages')).toContainText('Retained message');
    await expect(composer).toHaveValue('Draft survives retry');
    await expect(page.getByRole('alert')).toHaveCount(0);
  } finally { releaseSnapshot(); }
});

test('does not pull a reader to the bottom when a peer message arrives', async ({ page, daemon }) => {
  await page.clock.install();
  await page.goto('/chat/users/Scroll%20Peer');
  const composer = page.getByRole('textbox', { name: 'Message', exact: true });
  await composer.fill(Array.from({ length: 300 }, (_, index) => `History line ${index}`).join(' '));
  await page.getByRole('button', { name: 'Send', exact: true }).click();
  const messages = page.locator('.chat-messages');
  await expect(messages).toContainText('History line 59');
  await messages.evaluate(async element => {
    await new Promise(requestAnimationFrame);
    element.scrollTop = element.scrollHeight;
  });
  expect(await messages.evaluate(element => element.scrollHeight > element.clientHeight)).toBe(true);
  await page.clock.pauseAt(await page.evaluate(() => Date.now() + 1_000));
  await daemon.command('incoming-chat');
  await expect(messages).toContainText('Incoming while reading');
  // Move away while the incoming message's follow-to-bottom frame is pending.
  await messages.evaluate(element => { element.scrollTop = 0; });
  await page.clock.runFor(16);
  expect(await messages.evaluate(element => element.scrollTop)).toBeLessThanOrEqual(2);
  const unread = async () => (await (await page.request.get('/api/chat/conversations/by-peer?username=Scroll%20Peer')).json()).unreadCount;
  await expect.poll(unread).toBe(1);
  await messages.evaluate(element => { element.scrollTop = element.scrollHeight; });
  await daemon.command('incoming-chat');
  await expect(messages).toContainText('Incoming while reading 502');
  await page.clock.runFor(16);
  expect(await messages.evaluate(element => element.scrollHeight - element.clientHeight - element.scrollTop)).toBeLessThanOrEqual(2);
  await expect.poll(unread).toBe(0);
});

test('keeps the first visible message anchored when loading an older page', async ({ page, daemon }) => {
  // Cross the real 500-message history page in one retained domain batch.
  // Separate send/live journeys cover transport; this case tests anchoring.
  await daemon.command('seed-chat-history');
  await page.goto('/chat/users/History%20Peer');
  const messages = page.locator('.chat-messages');
  await expect(messages).toContainText('History 502');
  // History renders before initial live-subscription setup finishes. Wait for
  // the paging action to be ready, then drain its queued initial scroll before
  // choosing the reading position; visibility alone does not mean on-screen.
  const loadMore = page.getByRole('button', { name: 'Load more', exact: true });
  await expect(page.getByLabel('Connection status')).toContainText('Logged in');
  await expect(loadMore).toBeEnabled();
  await messages.evaluate(async element => {
    await new Promise(requestAnimationFrame);
    element.scrollTop = 0;
  });
  const anchor = messages.getByText('History 003', { exact: true });
  await expect(anchor).toBeInViewport();
  const before = await anchor.boundingBox();
  await loadMore.click();
  await expect(messages.getByText('History 000', { exact: true })).toBeAttached();
  await messages.evaluate(() => new Promise(requestAnimationFrame));
  await expect(anchor).toBeInViewport();
  const after = await anchor.boundingBox();
  expect(before).not.toBeNull();
  expect(after).not.toBeNull();
  expect(Math.abs(after!.y - before!.y)).toBeLessThanOrEqual(1);
});

test('opens an exact peer conversation outside the loaded sidebar page', async ({ page }) => {
  for (const username of ['Peer', 'peer']) {
    const response = await page.request.post('/api/chat/private-messages', {
      data: { username, text: `Retained for ${username}`, messageId: crypto.randomUUID() },
    });
    expect(response.ok()).toBeTruthy();
  }
  const releaseSnapshot = await deferInitialDaemonSnapshot(page);
  let releaseList!: () => void;
  const listReleased = new Promise<void>(resolve => { releaseList = resolve; });
  let firstPage = true;
  // Hold a real one-item page until the exact-peer lookup has opened its
  // out-of-page target. A late list must not erase that fetched conversation.
  await page.route('**/api/chat/conversations?*', async route => {
    const url = new URL(route.request().url());
    url.searchParams.set('limit', '1');
    if (!firstPage) { await route.continue({ url: url.toString() }); return; }
    firstPage = false;
    const response = await route.fetch({ url: url.toString() });
    await listReleased;
    await route.fulfill({ response });
  });
  try {
    await page.goto('/chat/users/Peer');
    await expect(page.locator('.chat-messages')).toContainText('Retained for Peer');
    await expect(page.getByRole('textbox', { name: 'Message', exact: true })).toHaveAttribute('placeholder', 'Message Peer…');
    const selected = page.locator('.chat-destination.user.active');
    await expect(selected.locator('strong')).toHaveText('Peer');
    releaseList();
    await expect(page.getByRole('button', { name: 'Open conversation with peer', exact: true })).toBeVisible();
    await expect(selected.locator('strong')).toHaveText('Peer');
    const continuedReads: Request[] = [];
    const recordContinuation = (request: Request) => {
      const path = new URL(request.url()).pathname;
      if (request.method() === 'GET' && ['/api/chat/conversations', '/api/chat/rooms'].includes(path)) continuedReads.push(request);
    };
    page.on('request', recordContinuation);
    await page.getByRole('button', { name: 'Load more', exact: true }).click();
    await expect(page.getByRole('button', { name: 'Load more', exact: true })).toHaveCount(0);
    await expect(page.locator('.chat-destination.user')).toHaveCount(2);
    await expect(page.locator('.chat-messages')).toContainText('Retained for Peer');
    page.off('request', recordContinuation);
    expect(continuedReads.map(request => new URL(request.url()).pathname)).toEqual(['/api/chat/conversations']);
    for (const request of continuedReads) await (await request.response())?.finished();
    const observer = await page.context().newPage();
    await observer.goto('/chat/users/Peer');
    await expect(observer.locator('.chat-messages')).toContainText('Retained for Peer');
    await expect(observer.getByRole('textbox', { name: 'Message', exact: true })).toBeEnabled();
    await page.getByRole('button', { name: 'Chat options', exact: true }).click();
    await expect(page.getByRole('menuitem')).toHaveCount(1);
    await page.getByRole('menuitem', { name: 'Delete chat', exact: true }).click();
    await expect(page.getByRole('button', { name: 'Open conversation with Peer', exact: true })).toHaveCount(0);
    await expect(page.locator('.chat-thread-heading')).toContainText('peer');
    await expect(page.locator('.chat-messages')).toContainText('Retained for peer');
    await expect(observer.locator('.chat-thread-heading')).toContainText('peer');
    await expect(observer.getByRole('button', { name: 'Open conversation with Peer', exact: true })).toHaveCount(0);
    await observer.close();
    releaseSnapshot();
    await page.goto('/chat');
    await expect(page.getByRole('button', { name: 'Open conversation with Peer', exact: true })).toHaveCount(0);
    await expect(page.locator('.chat-messages')).toContainText('Retained for peer');
  } finally { releaseList(); releaseSnapshot(); }
});

test('sends each line as its own message, at most four, and shows them in one bubble', async ({ page }) => {
  const username = ' Peer ';
  const sends: string[] = [];
  page.on('request', request => {
    if (new URL(request.url()).pathname === '/api/chat/private-messages' && request.method() === 'POST')
      sends.push((request.postDataJSON() as { text: string }).text);
  });
  await page.goto('/chat');
  await page.getByRole('button', { name: 'Message user', exact: true }).click();
  const recipient = page.getByRole('textbox', { name: 'User to message', exact: true });
  await expect(recipient).toBeFocused();
  await recipient.fill(username);
  await page.getByRole('button', { name: 'Open', exact: true }).click();
  const composer = page.getByRole('textbox', { name: 'Message', exact: true });
  await expect(composer).toHaveAttribute('wrap', 'soft');
  await composer.fill('  first  ');
  await composer.press('Enter');
  await expect(composer).toHaveValue('  first  \n');
  // A blank line is never sent, so the box holds none.
  await composer.press('Shift+Enter');
  await expect(composer).toHaveValue('  first  \n');
  await composer.fill('');
  await composer.evaluate(node => {
    const clipboardData = new DataTransfer();
    clipboardData.setData('text/plain', 'x\r\n\n\ny');
    node.dispatchEvent(new ClipboardEvent('paste', { clipboardData, bubbles: true, cancelable: true }));
  });
  await expect(composer).toHaveValue('x\ny');
  // Four lines are as many as one send takes: Enter opens no fifth.
  await composer.fill('a\nb\nc\nd');
  await composer.press('Enter');
  await expect(composer).toHaveValue('a\nb\nc\nd');
  await expect(page.getByTestId('composer-split')).toHaveClass(/over/);
  await composer.fill('1\n2\n3\n4\n5');
  await composer.press('Control+Enter');
  await expect(composer).toHaveValue('1\n2\n3\n4\n5');
  expect(sends).toEqual([]);
  // Blank lines are skipped; every other line keeps its spacing.
  await composer.fill('  first  \n\nsecond\r\nthird');
  await expect(page.getByTestId('composer-split')).toBeVisible();
  const third = page.waitForResponse(response => new URL(response.url()).pathname === '/api/chat/private-messages'
    && (response.request().postDataJSON() as { text: string }).text === 'third');
  await composer.press('Control+Enter');
  expect((await third).ok()).toBeTruthy();
  expect(sends).toEqual(['  first  ', 'second', 'third']);
  const bubbles = page.locator('.direct-message-row.mine');
  await expect(bubbles).toHaveCount(1);
  await expect(bubbles.locator('[data-message-id]')).toHaveCount(3);
  await page.reload();
  await expect(bubbles).toHaveCount(1);
  await expect(bubbles.locator('[data-message-id]')).toHaveCount(3);
});

test('keeps a delayed send response in its original conversation', async ({ page }) => {
  const conversations: string[] = [];
  for (const username of ['FirstPeer', 'SecondPeer']) {
    const response = await page.request.post('/api/chat/private-messages', { data: { username, text: `Hello ${username}`, messageId: crypto.randomUUID() } });
    expect(response.ok()).toBeTruthy();
    conversations.push((await response.json() as Schema<'ChatMessageDto'>).targetId);
  }
  let release!: () => void;
  let received!: () => void;
  const held = new Promise<void>((resolve) => release = resolve);
  const requestReceived = new Promise<void>((resolve) => received = resolve);
  const path = `/api/chat/conversations/${conversations[0]}/messages`;
  await page.route(`**${path}`, async (route) => {
    if (route.request().method() !== 'POST') return route.continue();
    const response = await route.fetch();
    received();
    await held;
    await route.fulfill({ response });
  });
  try {
    await page.goto('/chat');
    await page.getByRole('button', { name: 'Open conversation with FirstPeer', exact: true }).click();
    const composer = page.getByRole('textbox', { name: 'Message', exact: true });
    await composer.fill('Delayed first response');
    await page.getByRole('button', { name: 'Send', exact: true }).click();
    await requestReceived;
    await page.getByRole('button', { name: 'Open conversation with SecondPeer', exact: true }).click();
    await expect(page.locator('.chat-messages')).toContainText('Hello SecondPeer');
    await composer.fill('Unsent second draft');
    const nav = page.getByRole('navigation', { name: 'Primary navigation' });
    await nav.getByRole('button', { name: 'Downloads', exact: true }).click();
    await page.getByRole('tab', { name: 'Files', exact: true }).click();
    await nav.getByRole('button', { name: 'Chat', exact: true }).click();
    await page.getByRole('button', { name: 'Open conversation with SecondPeer', exact: true }).click();
    const returned = page.waitForResponse((response) => new URL(response.url()).pathname === path && response.request().method() === 'POST');
    release();
    await (await returned).finished();
    // Let the browser commit the response-driven render before inspecting it.
    await page.evaluate(() => new Promise<void>((resolve) => requestAnimationFrame(() => resolve())));
    await expect(composer).toHaveValue('Unsent second draft');
    await expect(page.locator('.chat-messages')).not.toContainText('Delayed first response');
    await page.getByRole('button', { name: 'Open conversation with FirstPeer', exact: true }).click();
    await expect(page.locator('.chat-messages')).toContainText('Delayed first response');
    await expect(composer).toHaveValue('');
    await page.getByRole('button', { name: 'Open conversation with SecondPeer', exact: true }).click();
    await composer.press('Control+Enter');
    await expect(page.locator('.chat-messages')).toContainText('Unsent second draft');
    const second = await page.request.get(`/api/chat/conversations/${conversations[1]}/messages`);
    expect((await second.json()).items.filter((item: Schema<'ChatMessageDto'>) => item.text === 'Unsent second draft')).toHaveLength(1);
  } finally { release(); }
});
