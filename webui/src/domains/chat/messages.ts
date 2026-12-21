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

/** Lines sent as one paste or burst arrive this close together; a private chat shows them in one bubble. */
export const burstWindowMs = 3_000;
/** A room shows a sender's messages this close together under one name and time. */
export const roomGroupWindowMs = 5 * 60_000;
/** The most lines one send splits into, as Nicotine+'s Multi Paste plugin allows in rooms. */
export const maximumSendLines = 4;

/** Whether a message joins the previous one's group: same sender, same day, close in time. */
export function continuesFrom(previous: ChatMessageDto | undefined, current: ChatMessageDto, windowMs: number): boolean {
  return previous !== undefined
    && previous.sender === current.sender
    && previous.direction === current.direction
    && !startsNewDay(previous.occurredAtUtc, current.occurredAtUtc)
    && Math.abs(Date.parse(current.occurredAtUtc) - Date.parse(previous.occurredAtUtc)) <= windowMs;
}

/** The lines a composed text is sent as: Soulseek messages cannot hold line breaks. */
export function sendLines(text: string): string[] {
  return text.split(/\r\n|[\r\n\v\f\u0085\u2028\u2029]/).filter(line => line.trim());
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

const selectedKey = 'sockseek.chat.selected';

function storedSelection(): ChatTarget | null {
  try { return JSON.parse(sessionStorage.getItem(selectedKey) ?? 'null') as ChatTarget | null; }
  catch { return null; }
}

/**
 * Drafts, opened new chats, the selected chat and retry identities belong to
 * the signed-in tab, across route changes; the selected chat also across a reload.
 * New chats stay until removed explicitly or replaced by their created conversation.
 */
export function createChatDrafts() {
  let selected = storedSelection();
  return {
    text: new SvelteMap<string, string>(),
    unconfirmed: new Map<string, { text: string; id: string }>(),
    newChats: new SvelteSet<string>(),
    get selected(): ChatTarget | null { return selected; },
    set selected(value: ChatTarget | null) {
      selected = value;
      try {
        if (value) sessionStorage.setItem(selectedKey, JSON.stringify(value));
        else sessionStorage.removeItem(selectedKey);
      } catch { /* Storage unavailable: the selection lasts until reload. */ }
    },
  };
}
