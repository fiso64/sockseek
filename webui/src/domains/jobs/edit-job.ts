import { actionApi } from '../../api/client';
import type { JobSummaryDto, Schema } from '../../api/types';
import { mergeSettingsPatch } from './download-options';
import { jobName } from './kind';
import { newJobStartFromRerun, type NewJobStart, type WishlistTarget } from './submission';

export interface JobEdit { start: NewJobStart; wishlist?: WishlistTarget }

/**
 * A wishlist item as the automatic download dialog changes it. `source` is the playlist, file or artist a
 * song or album is of: it starts from the settings of that as well.
 */
export function editWishlistItem(wishlist: Schema<'WishlistDto'>, item: Schema<'WishlistItemDto'>,
  source?: Schema<'WishlistItemDto'> | null): JobEdit & { wishlist: WishlistTarget } {
  const { settings } = wishlist;
  const around = !source ? wishlist : { ...wishlist, settings: { ...settings,
    profileNames: [...(settings.profileNames ?? []), ...(source.request.profileNames ?? [])],
    downloadSettings: [source.request.job.downloadSettings, item.sourceSettings]
      .reduce<Schema<'DownloadSettingsPatchDto'> | undefined>((base, patch) => mergeSettingsPatch(base, patch ?? {}), settings.downloadSettings ?? undefined) } };
  return {
    wishlist: { wishlist: around, itemId: item.itemId, listed: Boolean(item.parentItemId), newOnly: item.newOnly || (item.excludedMemberCount ?? 0) > (item.memberCount ?? 0) },
    start: newJobStartFromRerun({ job: item.request.job, profileNames: [...(item.request.profileNames ?? [])],
      downloadSettings: item.request.job.downloadSettings }, item.title ?? jobName(item.job)),
  };
}

/**
 * What a job asked for, to be changed and run in its place: the wishlist item it is the run of, else the
 * job's own request. A song or album stays the entry it is, of its list or wishlist.
 */
export async function editJob(job: JobSummaryDto, item: Schema<'JobWishlistItemDto'> | null | undefined,
  wrong?: { deleteFiles: boolean }): Promise<JobEdit> {
  const edit: JobEdit = item
    ? editWishlistItem(...await Promise.all([actionApi.getWishlist(item.wishlistId), actionApi.getWishlistItem(item.itemId),
      item.parentItemId ? actionApi.getWishlistItem(item.parentItemId) : null]))
    : { start: newJobStartFromRerun(await actionApi.getRerunDraft(job.jobId), jobName(job)) };
  return job.display.kind === 'Song' || job.display.kind === 'Album'
    ? { ...edit, start: { ...edit.start, replaces: { jobId: job.jobId, wrong } } } : edit;
}
