import type { JobSummaryDto, Schema } from '../../api/types';
import { humanizeStateValue } from '../../app/format';
import type { AppIconName } from '../../app/icons';
import { searchModeLabel, type SearchResultMode } from '../search/model';

export function searchJobMode(job: JobSummaryDto): SearchResultMode | null {
  if (job.display.kind !== 'Search' || job.display.searchDefaultProjection == null || job.display.searchGroupResults == null) return null;
  switch (job.display.searchDefaultProjection) {
    case 'GenericFile': return 'generic';
    case 'Track': return job.display.searchGroupResults ? 'song-groups' : 'track';
    case 'Album': return job.display.searchGroupResults ? 'album-groups' : 'album';
  }
}

/** The mode a job's results belong in: a search's own, or that of a download job that only printed what it found. */
export function resultsMode(job: JobSummaryDto): SearchResultMode | null {
  switch (job.display.kind) {
    case 'Song': return 'track';
    case 'Album': return 'album';
    case 'SongGroups': return 'song-groups';
    case 'AlbumGroups': return 'album-groups';
    default: return searchJobMode(job);
  }
}

export function jobKindLabel(kind: Schema<'ServerJobKind'> | null | undefined): string {
  switch (kind) {
    case 'Extract': return 'Import';
    case 'JobList': return 'Job List';
    case 'RemoteFile': return 'Remote File';
    case 'RemoteDirectory': return 'Remote Directory';
    case 'RetrieveFolder': return 'Retrieve Folder';
    case 'SongGroups': return 'Song Groups';
    case 'AlbumGroups': return 'Album Groups';
    default: return humanizeStateValue(kind ?? 'Job');
  }
}

/** The name a job is shown by, when it has one. */
export function jobName(job: JobSummaryDto | null | undefined): string | null {
  return job?.display.itemName ?? job?.display.queryText ?? null;
}

/**
 * What a job is, as shown under its name. An import or a batch describes itself;
 * a song or album picked by hand adds the peer it came from.
 */
export function jobTypeLine(job: JobSummaryDto): string {
  const { kind, sourceDetail } = job.display;
  if (kind === 'Extract') return sourceDetail ?? 'Import';
  const searchMode = searchJobMode(job);
  if (searchMode) return searchModeLabel(searchMode);
  const label = jobKindLabel(kind);
  if (kind === 'JobList') return sourceDetail ?? label;
  return (kind === 'Song' || kind === 'Album') && sourceDetail ? `${label} · ${sourceDetail}` : label;
}

export function jobKindIcon(kind: Schema<'ServerJobKind'> | undefined): AppIconName {
  switch (kind) {
    case 'Search': return 'search';
    case 'Song': return 'track';
    case 'Album': return 'album';
    case 'SongGroups': return 'group-job';
    case 'AlbumGroups': return 'album-groups-job';
    case 'Extract':
    case 'JobList': return 'job-list';
    case 'RemoteFile': return 'file';
    case 'RemoteDirectory': return 'folder';
    case 'RetrieveFolder': return 'retrieve-folder';
    default: return 'jobs';
  }
}

export type JobKindTone = 'song' | 'album' | 'song-groups' | 'album-groups' | 'files' | 'list' | 'import';

/** The short coloured word a job row leads with; one colour per kind of thing, shared by searches and downloads.
 * A folder retrieval only appears under its album, where every row is one, so it has none. */
export const ARTIST_MARK = { word: 'ARTIST', tone: 'album-groups' } as const satisfies { word: string; tone: JobKindTone };
export function jobKindMark(job: JobSummaryDto): { word: string; tone: JobKindTone } | null {
  return kindMark(searchJobMode(job) ?? job.display.kind, job.display.sourceArtist);
}

/** The mark of a kind of job, or of the results a search shows. `artist`: the job is an artist's releases. */
export function kindMark(kind: Schema<'ServerJobKind'> | SearchResultMode | undefined, artist = false): { word: string; tone: JobKindTone } | null {
  // An artist's releases, as an import or as the list it read: the colour is the album groups'.
  if (artist && (kind === 'Extract' || kind === 'JobList')) return ARTIST_MARK;
  switch (kind) {
    case 'track': case 'Song': return { word: 'TRACK', tone: 'song' };
    case 'album': case 'Album': return { word: 'ALBUM', tone: 'album' };
    case 'song-groups': case 'SongGroups': return { word: 'SONGS', tone: 'song-groups' };
    case 'album-groups': case 'AlbumGroups': return { word: 'ALBUMS', tone: 'album-groups' };
    case 'RemoteFile': return { word: 'FILE', tone: 'files' };
    case 'RemoteDirectory': return { word: 'FOLDER', tone: 'files' };
    case 'RetrieveFolder': return null;
    case 'JobList': return { word: 'LIST', tone: 'list' };
    case 'Extract': return { word: 'IMPORT', tone: 'import' };
    case 'generic': case 'Search': return { word: 'FILES', tone: 'files' };
    default: return { word: 'JOB', tone: 'import' };
  }
}
