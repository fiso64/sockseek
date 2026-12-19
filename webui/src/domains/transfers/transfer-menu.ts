import type { UserLinkActions } from '../../app/navigation';
import { copyEntry, type MenuEntries } from '../../lib/menu.svelte';
import { showInFolderEntry } from '../desktop/shell.svelte';
import { basename, folderSources, transferLocalPath, type FolderItemFile, type TransferPresentation } from '../presentation/items';
import { inUserFilesEntry, peerFolderLines, userSubmenu } from '../users/user-menu';

// The lines a transferred file or folder offers besides its commands: where it is,
// whose it is, and its names. `peer` is set for what comes from a peer's files.

interface Owner { username?: string | null; userActions: UserLinkActions; peer: boolean }

export function transferFileLines(file: FolderItemFile, owner: Owner, transfer = file.transfer): MenuEntries {
  const remotePath = transfer?.record?.identity.remotePath ?? transfer?.target?.filename ?? file.sourcePath;
  const username = owner.username ?? transfer?.record?.identity.username ?? transfer?.target?.username;
  const localPath = transferLocalPath(transfer);
  return [
    showInFolderEntry(localPath),
    owner.peer && inUserFilesEntry(username, remotePath, false),
    userSubmenu(username, owner.userActions),
    '-',
    copyEntry('Copy file name', basename(remotePath ?? file.relativePath)),
    copyEntry('Copy path', remotePath),
    copyEntry('Copy local path', localPath),
  ];
}

export function transferFolderLines(folder: { path: string; files: readonly FolderItemFile[]; filesComplete: boolean; transfer?: TransferPresentation }, owner: Owner): MenuEntries {
  const sources = folderSources(folder.files, folder.filesComplete);
  const username = owner.username ?? sources.peer;
  const localPath = transferLocalPath(folder.transfer);
  return [
    showInFolderEntry(localPath),
    owner.peer && sources.folders.length === 1 && inUserFilesEntry(username, sources.folders[0], true),
    userSubmenu(username, owner.userActions),
    '-',
    copyEntry('Copy path', folder.path),
    copyEntry('Copy local path', localPath),
  ];
}

/** A folder inside a transferred folder. Our own shared folders have no place among a peer's files. */
export function transferSubfolderLines(remotePath: string | undefined, owner: Owner & { files: readonly FolderItemFile[] }): MenuEntries {
  const username = owner.username ?? folderSources(owner.files, false).peer;
  return owner.peer ? peerFolderLines(username, remotePath, owner.userActions)
    : [userSubmenu(username, owner.userActions), '-', copyEntry('Copy path', remotePath)];
}
