import { expect, test } from 'vitest';
import type { ChatMessageDto } from '../src/api/types';
import { chatDayLabel, mergeMessages, snapshotNeedsHistory, startsNewDay } from '../src/domains/chat/messages';

function message(messageId: string, sequence: number, state: ChatMessageDto['state'] = 'Sent'): ChatMessageDto {
  return {
    messageId, sequence, state, targetKind: 'Direct', targetId: 'conversation',
    sender: 'Peer', direction: 'Outgoing', text: messageId,
    occurredAtUtc: '2026-09-10T00:00:00Z', recordedAtUtc: '2026-09-10T00:00:00Z', failureReason: null,
  };
}

test('merges history and live updates without rounding sequence numbers or duplicating messages', () => {
  const earlier = message('earlier', 100);
  const later = message('later', 101, 'Failed');
  const updated = { ...later, state: 'Sent' as const };
  expect(mergeMessages([later], [earlier, updated])).toEqual([earlier, updated]);
});

test('identifies a bounded snapshot that begins beyond paged history', () => {
  const boundary = message('known', 100);
  expect(snapshotNeedsHistory(boundary, [message('later', 102)])).toBe(true);
  expect(snapshotNeedsHistory(boundary, [boundary, message('later', 102)])).toBe(false);
  expect(snapshotNeedsHistory(undefined, [message('first', 1)])).toBe(true);
  expect(snapshotNeedsHistory(boundary, [])).toBe(false);
});

test('heads each local day once, naming recent days relative to now', () => {
  const now = new Date(2026, 11, 5, 9, 0);
  const at = (day: number, hour = 12) => new Date(2026, 11, day, hour).toISOString();
  expect(startsNewDay(undefined, at(5))).toBe(true);
  expect(startsNewDay(at(5, 0), at(5, 23))).toBe(false);
  expect(startsNewDay(at(4, 23), at(5, 0))).toBe(true);
  expect(chatDayLabel(at(5), now, 'en-US')).toBe('Today');
  expect(chatDayLabel(at(4), now, 'en-US')).toBe('Yesterday');
  expect(chatDayLabel(at(1), now, 'en-US')).toBe('Tuesday');
  expect(chatDayLabel(new Date(2026, 10, 27, 12).toISOString(), now, 'en-US')).toBe('Fri, Nov 27');
  expect(chatDayLabel(new Date(2025, 11, 1, 12).toISOString(), now, 'en-US')).toBe('Mon, Dec 1, 2025');
});
