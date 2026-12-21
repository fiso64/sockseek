import { daemonApi } from '../../api/client';
import type { JobSummaryDto } from '../../api/types';
import type { MenuEntry } from '../../lib/menu.svelte';
import { notify } from '../../lib/notifications.svelte';

// Lines of a job's context menu that need more of the job than its row has.

const failed = (title: string) => (cause: unknown) =>
  notify({ key: 'job-menu', tone: 'error', title, details: [cause instanceof Error ? cause.message : String(cause)] });

/** Gives up on the source a song or album is downloading from, while it has another. */
export function tryNextEntry(job: JobSummaryDto): MenuEntry | false {
  return job.lifecycle.canTryNext && { label: 'Try next source', testId: 'menu-try-next',
    onselect: () => void daemonApi.tryNextSource(job.jobId).catch(failed('Could not try the next source')) };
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
