import { SvelteMap, SvelteSet } from 'svelte/reactivity';
import { wireInteger, type ChatMessageDto } from '../../api/types';

/** Later observations replace the same message, including send-state changes. */
export function mergeMessages(left: ChatMessageDto[], right: ChatMessageDto[]): ChatMessageDto[] {
  const values = new Map(left.map((item) => [item.messageId, item]));
  for (const item of right) values.set(item.messageId, item);
  return [...values.values()].sort((a, b) => {
    const first = wireInteger(a.sequence);
    const second = wireInteger(b.sequence);
    return first < second ? -1 : first > second ? 1 : 0;
  });
}

function localDay(date: Date): number {
  return new Date(date.getFullYear(), date.getMonth(), date.getDate()).getTime();
}

/** Whether two instants fall on different local calendar days. */
export function startsNewDay(previous: string | undefined, current: string): boolean {
  return previous === undefined || localDay(new Date(previous)) !== localDay(new Date(current));
}

// Building a formatter costs far more than using one; a long history has a heading per day.
const dayFormats = new Map<string, Intl.DateTimeFormat>();
function dayFormat(locale: string | undefined, style: 'weekday' | 'date' | 'dated-year'): Intl.DateTimeFormat {
  const key = `${locale ?? ''}|${style}`;
  let format = dayFormats.get(key);
  if (!format) {
    format = new Intl.DateTimeFormat(locale, style === 'weekday' ? { weekday: 'long' }
      : { weekday: 'short', month: 'short', day: 'numeric', year: style === 'dated-year' ? 'numeric' : undefined });
    dayFormats.set(key, format);
  }
  return format;
}

/** The heading over a day's messages: Today, Yesterday, a weekday this week, else the date. */
export function chatDayLabel(timestamp: string, now = new Date(), locale?: string): string {
  const date = new Date(timestamp);
  const days = Math.round((localDay(now) - localDay(date)) / 86_400_000);
  if (days === 0) return 'Today';
  if (days === 1) return 'Yesterday';
  if (days > 1 && days < 7) return dayFormat(locale, 'weekday').format(date);
  return dayFormat(locale, date.getFullYear() === now.getFullYear() ? 'date' : 'dated-year').format(date);
}

/** A bounded live snapshot cannot prove continuity beyond this paged boundary. */
export function snapshotNeedsHistory(boundary: ChatMessageDto | undefined, tail: ChatMessageDto[]): boolean {
  if (!tail.length) return false;
  if (!boundary) return true;
  return wireInteger(tail[0]!.sequence) > wireInteger(boundary.sequence);
}

export type ChatTarget =
  | { kind: 'conversation'; id: string; username: string }
  | { kind: 'room'; id: string }
  | { kind: 'draft'; id: string; username: string };

/**
 * Drafts, opened new chats, the selected chat and retry identities belong to
 * the signed-in tab, across route changes. New chats stay until removed
 * explicitly or replaced by their created conversation.
 */
export function createChatDrafts() {
  return {
    text: new SvelteMap<string, string>(),
    unconfirmed: new Map<string, { text: string; id: string }>(),
    newChats: new SvelteSet<string>(),
    selected: null as ChatTarget | null,
  };
}
