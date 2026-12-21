import type { Schema } from '../../api/types';

export function audioAttributes(file?: Partial<Pick<Schema<'FileMetadataDto'>, 'bitrate' | 'sampleRate' | 'bitDepth' | 'length'>> | null): AudioAttributes | undefined {
  if (!file) return undefined;
  const optionalNumber = (value: number | null | undefined): number | undefined => {
    if (value == null) return undefined;
    const parsed = Number(value);
    return Number.isFinite(parsed) && parsed >= 0 ? parsed : undefined;
  };
  const audio = {
    bitrateKbps: optionalNumber(file.bitrate),
    sampleRateHz: optionalNumber(file.sampleRate),
    bitDepth: optionalNumber(file.bitDepth),
    lengthSeconds: optionalNumber(file.length),
  };
  return Object.values(audio).some(value => value !== undefined) ? audio : undefined;
}

export interface AudioAttributes {
  bitrateKbps?: number;
  sampleRateHz?: number;
  bitDepth?: number;
  lengthSeconds?: number;
}

export function basename(path: string): string {
  return path.split(/[\\/]/).at(-1) ?? path;
}

export function parentPath(path: string): string {
  const splitAt = Math.max(path.lastIndexOf('/'), path.lastIndexOf('\\'));
  return path.slice(0, splitAt + 1);
}

const discNumber = /(?<![\p{L}\p{N}])(dis[ck]|cd)[\s._#-]*(\d{1,2}|one|two|three|four|i{1,3})(?![\p{L}\p{N}])/giu;
const words = (name: string) => name.toLowerCase().replace(/[^\p{L}\p{N}]+/gu, ' ').trim();

// Matches Core's disc folders (SearchResultProjector.IsDiscOf).
function isDiscOf(name: string, parent: string): boolean {
  return [...name.matchAll(discNumber)].some(disc => {
    const before = words(name.slice(0, disc.index)), after = words(name.slice(disc.index + disc[0].length));
    return !(before && after) && (!(before || after) || ` ${words(parent)} `.includes(` ${before}${after} `));
  });
}

/** Where a folder path's highlighted name starts: at its last folder, or at the album above a disc folder. */
export function folderNameStart(path: string): number {
  const start = parentPath(path).length;
  if (start === 0) return start;
  const parent = path.slice(0, start - 1), album = parentPath(parent).length;
  return isDiscOf(path.slice(start), parent.slice(album)) ? album : start;
}

export { formatBytes } from '../../app/format';

export function formatLength(seconds?: number): string {
  if (seconds === undefined) return '—';
  const minutes = Math.floor(seconds / 60);
  return `${minutes}:${String(seconds % 60).padStart(2, '0')}`;
}

export function sampleRateLabel(hz?: number): string {
  if (!hz) return '—';
  return hz % 1000 === 0 ? `${hz / 1000} kHz` : `${(hz / 1000).toFixed(1)} kHz`;
}

export function audioSummary(audio?: AudioAttributes): string {
  if (!audio) return '—';
  const parts: string[] = [];
  if (audio.bitDepth) parts.push(`${audio.bitDepth}-bit`);
  if (audio.sampleRateHz) parts.push(sampleRateLabel(audio.sampleRateHz));
  if (audio.bitrateKbps) parts.push(`${audio.bitrateKbps} kbps`);
  return parts.length ? parts.join(' · ') : '—';
}

export interface TransferPresentation {
  // Keep the canonical facts for on-demand details; do not reformat every row
  // into a second detail model on each progress update.
  record?: Readonly<Schema<'TransferStateDto'>>;
  job?: Readonly<Schema<'JobSummaryDto'>>;
  file?: Readonly<Schema<'FileDownloadStateDto'>>;
  directory?: Readonly<Schema<'DirectoryDownloadStateDto'>>;
  target?: Readonly<Schema<'PeerFileTargetDto'>>;
  fallback?: Readonly<Schema<'FallbackSourceDto'>>;
  group?: Readonly<Schema<'TransferGroupSummaryDto'>>;
  state: string;
  /** The live transfer phase while the transfer, not its job, owns the state. */
  phase?: Schema<'TransferPhase'>;
  /** Place in the peer's upload queue, when the peer has reported one. */
  queuePosition?: number;
  /** The running attempt number, from the second attempt on. */
  attempt?: number;
  tone?: 'active' | 'queued' | 'complete' | 'partial' | 'failed' | 'cancelled';
  cancellable?: boolean;
  progressPercent?: number;
  progressText?: string;
  speed?: string;
  eta?: string;
  detail?: string;
  direction?: 'download' | 'upload';
  createdAt?: string;
  completedAt?: string;
}

/** Where a transfer's file or folder is on the daemon's disk, once it is known. */
export function transferLocalPath(transfer?: TransferPresentation): string | undefined {
  return transfer?.file?.downloadPath ?? transfer?.directory?.downloadPath ?? transfer?.record?.status.localPath ?? undefined;
}

export function isTerminalTransfer(transfer?: TransferPresentation): boolean {
  return transfer?.tone === 'complete' || transfer?.tone === 'partial'
    || transfer?.tone === 'failed' || transfer?.tone === 'cancelled'
    || transfer?.job?.lifecycle.lifecycleState === 'Terminal';
}

/** One immutable file presentation. Replace it when data changes; selection is separate. */
export interface FolderItemFile {
  readonly id: string;
  readonly relativePath: string;
  readonly sourcePath?: string;
  readonly locked?: boolean;
  readonly sizeBytes: number;
  readonly sizeUnknown?: boolean;
  readonly audio?: Readonly<AudioAttributes>;
  readonly transfer?: Readonly<TransferPresentation>;
}

/** Exact containing folders of the available files; display roots describe placement instead. */
export function folderSources(files: readonly FolderItemFile[], filesComplete: boolean) {
  const folders = new Set<string>();
  let peer: string | undefined;
  let complete = filesComplete;
  for (const member of files) {
    const source = member.transfer;
    peer ??= source?.target?.username ?? source?.record?.identity.username ?? undefined;
    const remote = source?.target?.filename ?? source?.record?.identity.filename ?? member.sourcePath;
    if (remote == null) { complete = false; continue; }
    const separator = Math.max(remote.lastIndexOf('\\'), remote.lastIndexOf('/'));
    folders.add(separator < 0 ? '(peer root)' : remote.slice(0, separator) || remote.slice(0, 1));
  }
  return { folders: [...folders], peer, complete };
}

/** The job that can give up on a download's source for another: the album its folder belongs to, or else its own song. */
export function nextSourceJob(transfer: TransferPresentation | undefined, of: 'album' | 'song'): string | undefined {
  if (!transfer?.record?.status.canTryNext) return undefined;
  const { groupRef, groupKind, jobId } = transfer.record.identity;
  const album = groupKind === 'Directory' ? groupRef : null;
  return (of === 'album' ? album : album ? null : jobId) ?? undefined;
}

/** Active without moving bytes: connecting to the peer, finalizing the output, or retrying. */
export function isBusyTransfer(transfer?: TransferPresentation): boolean {
  return transfer?.phase != null && transfer.tone === 'active' && transfer.phase !== 'InProgress';
}

/** The one web label per transfer phase. Rows say only "Queued"; `detailed`, as in the
 *  transfer details, says whose queue. An upload waits only in our own queue. */
export function transferPhaseLabel(phase: Schema<'TransferPhase'>, direction: 'download' | 'upload', fallback = false, detailed = false): string {
  switch (phase) {
    case 'QueuedRemotely': return detailed ? 'Queued remotely' : 'Queued';
    case 'QueuedForPeer': return 'Waiting for peer';
    case 'QueuedLocally': return detailed && direction === 'download' ? 'Queued locally' : 'Queued';
    // An upload is finished by the peer: it closes the connection once it has every byte.
    case 'Finalizing': return direction === 'upload' ? 'Finishing' : 'Finalizing';
    case 'Retrying': return 'Retrying';
  }
  if (fallback) return 'Running fallback';
  if (phase !== 'InProgress') return 'Connecting';
  return direction === 'upload' ? 'Uploading' : 'Downloading';
}
