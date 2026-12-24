import { albumQuery, isGroupSearchMode, searchModeFamily, songQuery, type SearchDraft } from '../search/model';
import type { Schema } from '../../api/types';

export type NewJobChoice = 'song' | 'album' | 'artist' | 'spotify' | 'youtube' | 'bandcamp' | 'soundcloud' | 'musicbrainz' | 'soulseek-link' | 'csv' | 'list' | 'string';

export interface NewJobDraft {
  choice: NewJobChoice;
  artist: string;
  /** The MusicBrainz ID of the artist chosen from the suggestions, for the artist choice. */
  artistId?: string | null;
  title: string;
  album: string;
  source: string;
  expectedLength?: number;
  /** Kept from the request being edited, for a song or an album. */
  downloadAgain: boolean;
  spotifyInput: 'url' | 'likes' | 'albums';
  fileInput: 'upload' | 'path';
  artifactId: string | null;
}

export function createNewJobDraft(): NewJobDraft {
  return { choice: 'song', artist: '', title: '', album: '', source: '', downloadAgain: false, spotifyInput: 'url', fileInput: 'upload', artifactId: null };
}

/** What the automatic download dialog opens with: an input, and the settings it has of its own,
 * which resetting a section there takes back. */
export interface NewJobStart {
  draft: NewJobDraft;
  profileNames: string[];
  settings?: Schema<'DownloadSettingsPatchDto'>;
  /** The song or album job that runs again as changed here, in the place it has in its list or wishlist. */
  replaces?: { jobId: string; /** Its download was wrong. */ wrong?: { deleteFiles: boolean } };
}

/** Where the dialog saves instead of starting a job: a new item of a wishlist, or one of its items. */
export interface WishlistTarget {
  wishlist: Schema<'WishlistDto'>;
  itemId?: string;
  /** What "New releases only" starts as: the item excludes more than it wants, or its next read will exclude what it finds. */
  newOnly?: boolean;
  /** A song or album of a playlist, file or artist: it stays what it is there. */
  listed?: boolean;
}

/** `artistsReady`: the daemon knows every artist's releases (index relations are ready), which the artist choice needs. */
export function newJobStartFromSearch(search: SearchDraft, artistsReady = false): NewJobStart {
  // A grouped search names an artist. With no song or album beside it, it is the artist that is downloaded:
  // their songs from a search for songs, their albums from one for albums.
  if (artistsReady && isGroupSearchMode(search.resultMode)) {
    const album = searchModeFamily(search.resultMode) === 'album';
    const { artist, subject } = album ? (({ artist, album }) => ({ artist, subject: album }))(albumQuery(search))
      : (({ artist, title }) => ({ artist, subject: title }))(songQuery(search));
    if (artist && !subject) {
      const start = songOrAlbumStart(search);
      return { ...start, draft: { ...createNewJobDraft(), choice: 'artist', artist },
        settings: album ? start.settings : { ...start.settings, extraction: { requestedMode: 'Song' } } };
    }
  }
  return songOrAlbumStart(search);
}

function songOrAlbumStart(search: SearchDraft): NewJobStart {
  const album = searchModeFamily(search.resultMode) === 'album';
  const subject = (search.mode === 'split' ? search.title : search.query).trim();
  return {
    draft: { ...createNewJobDraft(), choice: album ? 'album' : 'song',
      artist: search.mode === 'split' ? search.artist.trim() : '',
      title: album ? '' : subject, album: album ? subject : search.albumContext ?? '',
      expectedLength: search.expectedLength },
    profileNames: [...(search.profileNames ?? [])],
    settings: search.searchSettings ? { search: search.searchSettings } : undefined,
  };
}

/** A searched-for song or album as a wishlist item, with the conditions and profiles of the search. */
export function wishlistItemFromSearch(search: SearchDraft): Schema<'WishlistItemRequestDto'> {
  const start = songOrAlbumStart(search);
  return { job: { ...buildJobPreviewRequest(start.draft).job, downloadSettings: start.settings ?? null }, profileNames: start.profileNames };
}

type SourceChoice = Exclude<NewJobChoice, 'song' | 'album' | 'artist'>;
type InputType = Schema<'ServerInputType'>;
const inputTypes: Record<SourceChoice, InputType> = {
  spotify: 'Spotify', youtube: 'YouTube', bandcamp: 'Bandcamp', soundcloud: 'SoundCloud', musicbrainz: 'MusicBrainz',
  'soulseek-link': 'SoulseekLink', csv: 'CSV', list: 'List', string: 'String',
};
const sourceChoice = (type: InputType | null | undefined) =>
  (Object.keys(inputTypes) as SourceChoice[]).find(choice => inputTypes[choice] === type);

/** The artist a request downloads, as the daemon tells an artist's import from other MusicBrainz links. */
export function requestArtistId(job: Schema<'JobDraftDto'>): string | null {
  return job.kind === 'Extract' && /musicbrainz\.org\/artist\/([0-9a-f-]{36})/i.exec(job.input ?? '')?.[1] || null;
}

/** The request of an earlier job, as the daemon reads it back. `name` is what the job is shown as, an artist's name for an artist. */
export function newJobStartFromRerun(rerun: Schema<'JobRerunDraftDto'>, name?: string | null): NewJobStart {
  const job = rerun.job;
  const draft = createNewJobDraft();
  if (job.kind === 'Song' || job.kind === 'Album') draft.downloadAgain = job.downloadAgain;
  if (job.kind === 'Song') {
    Object.assign(draft, { choice: 'song', artist: job.songQuery.artist ?? '', title: job.songQuery.title ?? '',
      album: job.songQuery.album ?? '', expectedLength: job.songQuery.length == null ? undefined : Number(job.songQuery.length) });
  } else if (job.kind === 'Album') {
    Object.assign(draft, { choice: 'album', artist: job.albumQuery.artist ?? '', album: job.albumQuery.album ?? '' });
  } else if (requestArtistId(job)) {
    Object.assign(draft, { choice: 'artist', artist: name ?? '', artistId: requestArtistId(job) });
  } else if (job.kind === 'Extract') {
    const input = job.input ?? '';
    draft.choice = sourceChoice(job.inputType) ?? 'string';
    draft.fileInput = 'path';
    const saved = draft.choice === 'spotify' ? /^spotify-(likes|albums)$/.exec(input)?.[1] as 'likes' | 'albums' | undefined : undefined;
    if (saved) draft.spotifyInput = saved;
    else draft.source = input;
  } else {
    throw new Error('This job cannot be edited in the automatic download dialog.');
  }
  return { draft, profileNames: [...rerun.profileNames], settings: rerun.downloadSettings ?? undefined };
}

export function profileInputDefaults(names: string[], catalog: Schema<'ProfileSummaryDto'>[]) {
  const profiles = [...names].reverse().map(name => catalog.find(item => item.name === name));
  const input = profiles.find(profile => profile?.input != null);
  const type = profiles.find(profile => profile?.inputType != null);
  const resolvedType = type?.inputType && type.inputType !== 'None' ? type.inputType : input?.detectedInputType;
  return { input, type, resolvedType };
}

export function applyProfileInput(draft: NewJobDraft, input: string | undefined, type: InputType | null | undefined): NewJobDraft | null {
  const choice = sourceChoice(type);
  if (!choice) return input ? null : draft;
  const source = input ?? (draft.choice === 'song' ? draft.title : draft.choice === 'album' ? draft.album : draft.source);
  return { ...draft, choice, source,
    fileInput: input !== undefined || source ? 'path' : draft.fileInput,
    artifactId: input === undefined && choice === draft.choice ? draft.artifactId : null,
    spotifyInput: source === 'spotify-likes' ? 'likes' : source === 'spotify-albums' ? 'albums' : 'url' };
}

// Both direct Start and Review consume this exact draft. Planning, extraction,
// settings resolution and child-job construction remain daemon responsibilities.
export function buildJobPreviewRequest(draft: NewJobDraft, options?: Schema<'SubmissionOptionsDto'>): Schema<'JobRequestDto'> {
  return { job: buildJobDraft(draft, true), options };
}

/** The job as far as its settings depend on it, without pretending an upload exists. A song's or album's words are left out: they decide no setting. */
export function buildJobSettingsRequest(draft: NewJobDraft): Schema<'JobRequestDto'> {
  return { job: buildJobDraft({ ...draft, artist: '', title: '', album: '', expectedLength: undefined }, false) };
}

function buildJobDraft(draft: NewJobDraft, requireInput: boolean): Schema<'JobDraftDto'> {
  let job: Schema<'JobDraftDto'>;
  if (draft.choice === 'song') {
    job = { kind: 'Song', songQuery: { artist: draft.artist || null, title: draft.title || null, album: draft.album || null, uri: null, length: draft.expectedLength ?? null, artistMaybeWrong: false }, downloadAgain: draft.downloadAgain };
  } else if (draft.choice === 'album') {
    job = { kind: 'Album', albumQuery: { artist: draft.artist || null, album: draft.album || null, searchHint: null, uri: null, artistMaybeWrong: false }, downloadAgain: draft.downloadAgain };
  } else if (draft.choice === 'artist') {
    if (requireInput && !draft.artistId) throw new Error('Choose an artist from the suggestions before starting or reviewing this job.');
    job = { kind: 'Extract', input: draft.artistId ? `https://musicbrainz.org/artist/${draft.artistId}` : '', inputType: 'MusicBrainz' };
  } else if (draft.choice === 'csv' || draft.choice === 'list') {
    if (draft.fileInput === 'path') {
      if (requireInput && !draft.source.trim()) throw new Error('Enter a file path on the daemon’s machine before starting or reviewing this job.');
      job = { kind: 'Extract', input: draft.source, inputType: inputTypes[draft.choice] };
    } else {
      if (requireInput && !draft.artifactId) throw new Error('Upload a source file before starting or reviewing this job.');
      job = { kind: 'Extract', input: '', inputType: inputTypes[draft.choice], artifactId: draft.artifactId ?? undefined };
    }
  } else {
    const input = draft.choice === 'spotify' && draft.spotifyInput !== 'url'
      ? `spotify-${draft.spotifyInput}` : draft.source;
    job = { kind: 'Extract', input, inputType: inputTypes[draft.choice] };
  }
  return job;
}
