import { daemonApi } from '../../api/client';
import type { Schema } from '../../api/types';

export type RoomMember = Schema<'RoomMemberDto'>;

const collator = new Intl.Collator(undefined, { sensitivity: 'base', numeric: true });
// The owner and operators first, as the room's staff; everyone else by name.
const rank = (member: RoomMember) => member.isOwner ? 0 : member.isOperator ? 1 : 2;
// A busy room changes many times a second; read the roster at most every two seconds.
const minimumInterval = 2_000;

/**
 * The open room's members, for its member list and for completing names in the composer.
 * It follows the room's roster revision while something shows it, and otherwise reads it
 * only when asked again.
 */
export class RoomRoster {
  members = $state<RoomMember[]>([]);
  complete = $state(true);
  error = $state<Error | null>(null);
  /** Lowercased names, in the members' order, for matching as one types. */
  #names: string[] = [];
  #room = '';
  #loaded = -1;
  #wanted = -1;
  #lastLoad = -Infinity;
  #timer: ReturnType<typeof setTimeout> | null = null;
  #controller: AbortController | null = null;

  /** Keeps `room` at `revision` while `live`; a roster that is not live is left as last read. */
  update(room: string, revision: number, live: boolean): void {
    if (room !== this.#room) {
      this.dispose();
      this.#room = room;
      this.#loaded = -1;
      this.members = [];
      this.#names = [];
      this.complete = true;
      this.error = null;
    }
    this.#wanted = revision;
    if (!live || revision === this.#loaded || this.#timer) return;
    this.#timer = setTimeout(() => { this.#timer = null; void this.#load(); },
      this.#loaded < 0 ? 0 : Math.max(0, minimumInterval - (performance.now() - this.#lastLoad)));
  }

  /** Up to `limit` members whose name starts with `query`, then those containing it. */
  match(query: string, limit: number): RoomMember[] {
    const members = this.members; // Read reactively, so a completion made before the roster arrives updates.
    const needle = query.toLocaleLowerCase();
    const found: RoomMember[] = [];
    for (let index = 0; index < this.#names.length && found.length < limit; index++)
      if (this.#names[index]!.startsWith(needle)) found.push(members[index]!);
    for (let index = 0; index < this.#names.length && found.length < limit; index++) {
      const name = this.#names[index]!;
      if (!name.startsWith(needle) && name.includes(needle)) found.push(members[index]!);
    }
    return found;
  }

  dispose(): void {
    if (this.#timer) clearTimeout(this.#timer);
    this.#timer = null;
    this.#controller?.abort();
  }

  async #load(): Promise<void> {
    this.#controller?.abort();
    const controller = this.#controller = new AbortController();
    const room = this.#room;
    this.#lastLoad = performance.now();
    this.#loaded = this.#wanted;
    try {
      const page = await daemonApi.getRoomMembers(room, controller.signal);
      if (controller.signal.aborted || room !== this.#room) return;
      const members = page.items.sort((left, right) => rank(left) - rank(right) || collator.compare(left.username, right.username));
      this.#names = members.map(member => member.username.toLocaleLowerCase());
      this.members = members;
      this.complete = page.complete && !page.nextCursor;
      this.#loaded = Number(page.revision);
      this.error = null;
    } catch (cause) {
      if (controller.signal.aborted) return;
      this.#loaded = -1;
      this.error = cause instanceof Error ? cause : new Error(String(cause));
    }
  }
}
