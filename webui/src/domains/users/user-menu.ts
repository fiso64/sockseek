import type { UserLinkActions } from '../../app/navigation';
import { copySoulseekLink, followSoulseekLink, formatSoulseekLink } from './soulseek-link';
import { copyEntry, type MenuEntries, type MenuEntry } from '../../lib/menu.svelte';

/** What can be done with a user, wherever their name appears. */
export function userEntries(username: string, actions: UserLinkActions): MenuEntries {
  return [
    { label: 'Profile', onselect: () => actions.profile(username) },
    { label: 'Files', onselect: () => actions.shares(username) },
    { label: 'Message', onselect: () => actions.message(username) },
    '-',
    copyEntry('Copy username', username),
  ];
}

/** The same, as one line of the menu of something of theirs. */
export function userSubmenu(username: string | null | undefined, actions: UserLinkActions | undefined): MenuEntry | false {
  return Boolean(username && actions) && { label: username!, items: userEntries(username!, actions!) };
}

/** Opens a peer's folder or file where it sits among their files. */
export function inUserFilesEntry(username: string | null | undefined, path: string | null | undefined, folder: boolean): MenuEntry | false {
  return Boolean(username && path) && { label: "Show in user's files", onselect: () => followSoulseekLink(formatSoulseekLink(username!, path!, folder)) };
}

/** What a folder among a peer's files offers: where it is, whose it is, and its names. */
export function peerFolderLines(username: string | null | undefined, path: string | undefined, actions: UserLinkActions | undefined): MenuEntries {
  return [
    inUserFilesEntry(username, path, true),
    userSubmenu(username, actions),
    '-',
    copyEntry('Copy folder name', path?.split(/[\\/]/).filter(Boolean).at(-1)),
    copyEntry('Copy path', path),
    Boolean(username && path) && { label: 'Copy link', onselect: () => void copySoulseekLink(formatSoulseekLink(username!, path!, true)) },
  ];
}
