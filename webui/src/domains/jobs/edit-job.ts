import { actionApi } from '../../api/client';
import type { JobSummaryDto, Schema } from '../../api/types';
import { jobName } from './kind';
import { newJobStartFromRerun, type NewJobStart, type WishlistTarget } from './submission';

export interface JobEdit { start: NewJobStart; wishlist?: WishlistTarget }

/** A wishlist item as the automatic download dialog changes it. */
export function editWishlistItem(wishlist: Schema<'WishlistDto'>, item: Schema<'WishlistItemDto'>): JobEdit & { wishlist: WishlistTarget } {
  return {
    wishlist: { wishlist, itemId: item.itemId, newOnly: item.newOnly || (item.excludedMemberCount ?? 0) > (item.memberCount ?? 0) },
    start: newJobStartFromRerun({ job: item.request.job, profileNames: [...(item.request.profileNames ?? [])],
      downloadSettings: item.request.job.downloadSettings }, item.title ?? jobName(item.job)),
  };
}

/**
 * What a job asked for, to be changed and run in its place: the wishlist item it is the run of when that was
 * added by itself, else the job's own request. A song or album stays the entry it is, of its list or wishlist.
 */
export async function editJob(job: JobSummaryDto, item: Schema<'JobWishlistItemDto'> | null | undefined,
  wrong?: { deleteFiles: boolean }): Promise<JobEdit> {
  const edit: JobEdit = item && !item.parentItemId
    ? editWishlistItem(...await Promise.all([actionApi.getWishlist(item.wishlistId), actionApi.getWishlistItem(item.itemId)]))
    : { start: newJobStartFromRerun(await actionApi.getRerunDraft(job.jobId), jobName(job)) };
  return job.display.kind === 'Song' || job.display.kind === 'Album'
    ? { ...edit, start: { ...edit.start, replaces: { jobId: job.jobId, wrong } } } : edit;
}
