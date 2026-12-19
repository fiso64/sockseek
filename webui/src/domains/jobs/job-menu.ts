import { daemonApi } from '../../api/client';
import type { JobSummaryDto, Schema } from '../../api/types';
import type { MenuEntry } from '../../lib/menu.svelte';
import { notify } from '../../lib/notifications.svelte';
import { desktop, desktopLocal } from '../desktop/shell.svelte';

// Lines of a job's context menu that need more of the job than its row has.

const failed = (title: string) => (cause: unknown) =>
  notify({ key: 'job-menu', tone: 'error', title, details: [cause instanceof Error ? cause.message : String(cause)] });

/** Where a download's file or folder is on the daemon's disk, once it is there. */
export function jobDownloadPath(payload: Schema<'JobDetailDto'>['payload'] | undefined): string | null | undefined {
  return payload?.kind === 'Song' || payload?.kind === 'RemoteFile' ? payload.file.downloadPath
    : payload?.kind === 'Album' || payload?.kind === 'RemoteDirectory' ? payload.directory.downloadPath : undefined;
}

/** Shows a finished download in the file manager of this computer. */
export function jobFolderEntry(job: JobSummaryDto): MenuEntry | false {
  const downloads = ['Song', 'Album', 'RemoteFile', 'RemoteDirectory'].includes(job.display.kind);
  if (!desktop || !desktopLocal.yes || !downloads || job.lifecycle.lifecycleState !== 'Terminal') return false;
  const show = async () => {
    const path = jobDownloadPath((await daemonApi.getJob(job.jobId)).payload);
    if (!path) throw new Error('Nothing of this download is on disk.');
    await desktop!.showInFolder(path);
  };
  return { label: 'Show in folder', onselect: () => void show().catch(failed('Could not show the folder')) };
}

/** Runs a finished job again and opens the new one. */
export function runAgainEntry(job: JobSummaryDto, opened: (job: JobSummaryDto) => void): MenuEntry | false {
  if (job.display.kind === 'Search' || job.lifecycle.lifecycleState !== 'Terminal') return false;
  const run = async () => {
    const options = (await daemonApi.getJob(job.jobId)).repeatOptions;
    if (!options?.canRunAgain) throw new Error('This job cannot be run again as it is.');
    opened(await daemonApi.runAgain(job.jobId, options.canExtractAgain));
  };
  return { label: 'Run again', onselect: () => void run().catch(failed('Could not run the job again')) };
}
