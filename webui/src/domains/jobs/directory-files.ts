import type { JobSummaryDto, Schema, TransferStateDto } from '../../api/types';
import { audioAttributes, basename, type FolderItemFile } from '../presentation/items';
import { jobFileTransfer } from './selected-file';

/** A zero known-byte sum is only a total when the owner confirms no unknown sizes. */
export function directoryKnownSize(directory: Schema<'DirectoryDownloadStateDto'>): number | null {
  if (directory.attemptNumber == null) return null;
  const bytes = Number(directory.totalKnownBytes);
  if (!Number.isFinite(bytes) || bytes < 0) return null;
  if (bytes === 0 && Number(directory.unknownFileSizeCount) > 0) return null;
  return bytes;
}

export function directoryFileRow({ id, relativePath, target, childId, child, file, live, ownerTerminal }: {
  id: string;
  relativePath: string;
  target?: Schema<'PeerFileTargetDto'> | null;
  childId?: string | null;
  child?: JobSummaryDto | null;
  file?: Schema<'FileDownloadStateDto'> | null;
  live?: TransferStateDto;
  ownerTerminal: boolean;
}): FolderItemFile {
  return {
    id, relativePath,
    sizeBytes: Number(target?.size ?? 0),
    sizeUnknown: target?.size == null,
    audio: audioAttributes(target),
    transfer: live || child ? jobFileTransfer(child, file, target, live) : {
      state: ownerTerminal ? childId ? 'Outcome unavailable' : 'Not started' : 'Pending',
      direction: 'download',
    },
  };
}

/** One accepted file of a directory page. */
export function directoryManifestFileRow(entry: Schema<'DirectoryManifestEntryDto'>, {
  child, live, ownerTerminal,
}: { child?: JobSummaryDto | null; live?: TransferStateDto; ownerTerminal: boolean }): FolderItemFile {
  const target = entry.target;
  return { ...directoryFileRow({
    id: String(entry.ordinal), relativePath: [...entry.relativeDirectoryComponents, basename(target.filename)].join('/'),
    target, childId: entry.childJobId, child,
    file: entry.file, live, ownerTerminal,
  }), sourcePath: target.filename };
}

