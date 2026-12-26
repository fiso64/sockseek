import { DaemonApiError, DaemonHttpClient, daemonHttp, queryString } from './http';
import type { Schema } from './types';
import type {
  CommitSearchViewSelectionResponseDto,
  TransferAnalyticsDto,
  JobRequest,
  SearchViewRequest,
  JobSummaryDto,
  SearchViewAlbumGroupPageDto,
  SearchViewTrackGroupPageDto,
  SearchViewDirectoryPageDto,
  SearchViewFilePageDto,
  SearchViewSummaryDto,
  SearchViewUpdateDto,
  ServerInfoDto,
  StateSnapshotDto,
  TransferCommandReceiptDto,
  TransferTimelinePageDto,
  UserBrowseDto,
  UserProfileDto,
  BrowseSearchPageDto,
  StartUserShareDownloadsResponseDto,
} from './types';
import {
  albumQuery,
  searchJobDraft,
  networkQuery,
  searchSubmissionOptions,
  isGroupSearchMode,
  searchViewKind,
  defaultSortOrder,
  modeForProjection,
  songQuery,
  type SearchDraft,
  type SearchResultMode,
} from '../domains/search/model';
import { canReplaySearch, canReplaySearchRoot } from '../domains/search/replay';

export interface SubmittedSearch {
  job: JobSummaryDto;
  view: SearchViewSummaryDto;
  draft: SearchDraft;
}

export interface CursorPage<T> {
  items: T[];
  nextCursor?: string | null;
}

export const defaultPageSize = 500;
export const nestedPageSize = __DEFAULT_NESTED_PAGE_SIZE__;
export const jobPageSize = __DEFAULT_JOB_PAGE_SIZE__;
export const searchFilePageSize = 100;
export const searchDirectoryPageSize = 50;

export interface GroupOptionQuery {
  cursor?: string | null;
  limit?: number;
  filterText?: string;
  previousTo?: string;
  nextTo?: string;
}

export class DaemonApiClient {
  constructor(private readonly http = new DaemonHttpClient()) {}

  getServerInfo(signal?: AbortSignal): Promise<ServerInfoDto> {
    return this.http.get('/server/info', signal);
  }

  getDaemonSnapshot(signal?: AbortSignal, detail: Schema<'DaemonStateDetail'> = 'Full'): Promise<StateSnapshotDto> {
    return this.http.get(`/daemon/snapshot?detail=${detail}`, signal);
  }

  getJobListSnapshot(scope: Schema<'JobListScopeDto'>, signal?: AbortSignal): Promise<Schema<'JobListUpdateDto'>> {
    return this.http.post('/jobs/snapshot', scope, signal);
  }

  getJob(jobId: string, signal?: AbortSignal): Promise<Schema<'JobDetailDto'>> {
    return this.http.get(`/jobs/${encodeURIComponent(jobId)}`, signal);
  }

  getJobFailureDetail(jobId: string, signal?: AbortSignal): Promise<string> {
    return this.http.get(`/jobs/${encodeURIComponent(jobId)}/failure-detail`, signal);
  }

  getJobSummaries(jobIds: readonly string[], signal?: AbortSignal): Promise<JobSummaryDto[]> {
    return this.http.post('/jobs/lookup', { jobIds }, signal);
  }

  getDirectoryManifest(jobId: string, attemptNumber?: number | null, afterOrdinal = -1, limit = defaultPageSize, signal?: AbortSignal): Promise<Schema<'DirectoryManifestPageDto'>> {
    return this.http.get(`/jobs/${encodeURIComponent(jobId)}/directory-files${queryString({ attemptNumber, afterOrdinal, limit })}`, signal);
  }

  createJobPreview(request: Schema<'JobRequestDto'>, signal?: AbortSignal): Promise<Schema<'CreateJobPreviewResponseDto'>> {
    return this.http.post('/job-previews', request, signal);
  }

  getProfiles(signal?: AbortSignal): Promise<Schema<'ProfileSummaryDto'>[]> {
    return this.http.get('/profiles', signal);
  }

  resolveUserShareDownloadSettings(options: Schema<'SubmissionOptionsDto'>, signal?: AbortSignal): Promise<Schema<'ResolveEffectiveSettingsResponseDto'>> {
    return this.http.post('/user-browses/download-settings', options, signal);
  }

  resolveEffectiveSettings(request: JobRequest, signal?: AbortSignal): Promise<Schema<'ResolveEffectiveSettingsResponseDto'>> {
    return this.http.post('/jobs/effective-settings', request, signal);
  }

  getSearchViewDownloadedGroups(viewId: string, request: Schema<'SearchViewDownloadedGroupsRequestDto'>, signal: AbortSignal): Promise<string[]> {
    return this.http.post(`/search-views/${encodeURIComponent(viewId)}/downloaded-groups`, request, signal);
  }

  resolveSearchViewSelectionSettings(viewId: string, request: Schema<'ResolveSearchViewSelectionSettingsRequestDto'>, signal?: AbortSignal): Promise<Schema<'ResolveSearchViewSelectionSettingsResponseDto'>> {
    return this.http.post(`/search-views/${encodeURIComponent(viewId)}/selection-settings`, request, signal);
  }

  countSearchViewSelection(viewId: string, request: Schema<'CountSearchViewSelectionRequestDto'>, signal?: AbortSignal): Promise<Schema<'CountSearchViewSelectionResponseDto'>> {
    return this.http.post(`/search-views/${encodeURIComponent(viewId)}/selection-counts`, request, signal);
  }

  uploadInputArtifact(file: File, signal?: AbortSignal): Promise<Schema<'InputArtifactDto'>> {
    return this.http.postBlob(`/input-artifacts${queryString({ fileName: file.name })}`, file, signal);
  }

  getJobPreview(previewId: string, signal?: AbortSignal, waitForCompletion = false): Promise<Schema<'JobPreviewSummaryDto'>> {
    return this.http.get(`/job-previews/${encodeURIComponent(previewId)}${queryString({ waitForCompletion: waitForCompletion || undefined })}`, signal);
  }

  getJobPreviewNodes(previewId: string, parentRef?: string | null, cursor?: string | null, limit = jobPageSize, signal?: AbortSignal): Promise<CursorPage<Schema<'JobPreviewNodeDto'>>> {
    return this.http.get(`/job-previews/${encodeURIComponent(previewId)}/nodes${queryString({ parentRef, cursor, limit })}`, signal);
  }

  commitJobPreview(previewId: string, request: Schema<'CommitJobPreviewRequestDto'>, signal?: AbortSignal): Promise<Schema<'CommitJobPreviewResponseDto'>> {
    return this.http.post(`/job-previews/${encodeURIComponent(previewId)}/commit`, request, signal);
  }

  async submitSearch(draft: SearchDraft, signal?: AbortSignal): Promise<SubmittedSearch> {
    // Keep the accepted query/settings together if the composer changes while
    // submission or Search View creation is in flight.
    // These are JSON wire values; serialization also unwraps Svelte proxies,
    // which structuredClone cannot clone.
    draft = JSON.parse(JSON.stringify(draft)) as SearchDraft;
    const query = networkQuery(draft);
    if (!query) throw new Error('Enter a search query.');
    const options = searchSubmissionOptions(draft);

    const request: JobRequest = { job: searchJobDraft(draft), options };
    const job: JobSummaryDto = await this.http.post('/jobs', request, signal);

    if (!job.jobId) throw new Error('The daemon accepted the search without returning a job ID.');
    const create: SearchViewRequest = {
      kind: searchViewKind(draft.resultMode),
      songQuery: draft.resultMode === 'track' || draft.resultMode === 'song-groups'
        ? songQuery(draft)
        : null,
      albumQuery: draft.resultMode === 'album' || draft.resultMode === 'album-groups'
        ? albumQuery(draft)
        : null,
    };
    const view = await this.createSearchView(job.jobId, create, signal);
    return { job, view, draft: { ...draft } };
  }

  createSearchView(jobId: string, request: SearchViewRequest = {}, signal?: AbortSignal): Promise<SearchViewSummaryDto> {
    return this.http.post(
      `/jobs/${encodeURIComponent(jobId)}/search-views`,
      { ...request, sortOrder: request.sortOrder ?? defaultSortOrder(request.kind) },
      signal,
    );
  }

  releaseSearchView(viewId: string): Promise<void> {
    return this.http.delete(`/search-views/${encodeURIComponent(viewId)}`);
  }

  getSearchViewDefinition(viewId: string, signal?: AbortSignal): Promise<Schema<'SearchViewDefinitionDto'>> {
    return this.http.get(`/search-views/${encodeURIComponent(viewId)}/definition`, signal);
  }

  async openSearchJob(job: JobSummaryDto, signal?: AbortSignal,
    knownDetail?: Schema<'JobDetailDto'>, requestedMode?: SearchResultMode | null,
    refinement?: Omit<SearchViewRequest, 'kind'>): Promise<SubmittedSearch> {
    if (!job.jobId) throw new Error('The search job has no ID.');
    const detail = knownDetail ?? await this.getJob(job.jobId, signal);
    const payload = detail.payload?.kind === 'Search' ? detail.payload : null;
    const display = detail.summary.display;
    const defaultMode: SearchResultMode | null = display.searchDefaultProjection === 'Track'
      ? (display.searchGroupResults ? 'song-groups' : 'track')
      : display.searchDefaultProjection === 'Album'
        ? (display.searchGroupResults ? 'album-groups' : 'album')
      : display.searchDefaultProjection === 'GenericFile' ? 'generic'
      : detail.payload?.kind === 'Song' ? 'track'
      : detail.payload?.kind === 'Album' ? 'album'
      : detail.payload?.kind === 'SongGroups' ? 'song-groups'
      : detail.payload?.kind === 'AlbumGroups' ? 'album-groups' : null;
    // Any search can be viewed in any mode, under its own stored conditions.
    const mode = requestedMode ?? defaultMode;
    const view = await this.createSearchView(job.jobId, {
      ...refinement,
      kind: mode ? searchViewKind(mode) : undefined,
    }, signal);
    return { job: detail.summary, view, draft: searchDraftFromDetail(detail, view.kind) };
  }

  async rerunSearch(job: JobSummaryDto, view: SearchViewSummaryDto, signal?: AbortSignal): Promise<SubmittedSearch> {
    if (!canReplaySearch(job)) {
      throw new Error('This search has no retained submission to replay.');
    }
    const detail = await this.getJob(job.jobId, signal);
    if (detail.payload?.kind !== 'Search') throw new Error('The retained job has no search definition.');
    const endpoint = canReplaySearchRoot(job)
      ? `/submissions/${encodeURIComponent(job.display.submissionId)}/rerun`
      : `/jobs/${encodeURIComponent(job.jobId)}/rerun`;
    const rerun = await this.http.post<JobSummaryDto>(endpoint, undefined, signal);
    if (!rerun.jobId || rerun.display.kind !== 'Search') {
      throw new Error('The daemon did not return a replayed search job.');
    }
    const nextView = await this.createSearchView(rerun.jobId, { kind: view.kind }, signal);
    return { job: rerun, view: nextView, draft: searchDraftFromDetail(detail, nextView.kind) };
  }

  cancelJob(jobId: string, signal?: AbortSignal): Promise<void> {
    return this.http.post(`/jobs/${encodeURIComponent(jobId)}/cancel`, undefined, signal);
  }

  tryNextSource(jobId: string, signal?: AbortSignal): Promise<void> {
    return this.http.post(`/jobs/${encodeURIComponent(jobId)}/next-candidate`, undefined, signal);
  }

  deleteSubmission(submissionId: string, signal?: AbortSignal): Promise<void> {
    return this.http.delete(`/submissions/${encodeURIComponent(submissionId)}`, signal);
  }

  /**
   * Forgets an automatic download that fetched the wrong thing. It is searched for again without the peer it
   * came from, as `edited` when that is given, or with `searchAgain: false` given up.
   */
  markWrongDownload(jobId: string, request: Partial<Schema<'WrongDownloadRequestDto'>> = {}): Promise<Schema<'WrongDownloadResponseDto'>> {
    return this.http.post(`/jobs/${encodeURIComponent(jobId)}/wrong-download`, request);
  }

  getWishlists(signal?: AbortSignal): Promise<Schema<'WishlistDto'>[]> {
    return this.http.get('/wishlists', signal);
  }

  getWishlist(wishlistId: string): Promise<Schema<'WishlistDto'>> {
    return this.http.get(`/wishlists/${encodeURIComponent(wishlistId)}`);
  }

  getWishlistItem(itemId: string): Promise<Schema<'WishlistItemDto'>> {
    return this.http.get(`/wishlists/items/${encodeURIComponent(itemId)}`);
  }

  createWishlist(settings: Schema<'WishlistSettingsDto'>): Promise<Schema<'WishlistDto'>> {
    return this.http.post('/wishlists', settings);
  }

  updateWishlist(wishlistId: string, settings: Schema<'WishlistSettingsDto'>): Promise<Schema<'WishlistDto'>> {
    return this.http.put(`/wishlists/${encodeURIComponent(wishlistId)}`, settings);
  }

  updateWishlistNotes(wishlistId: string, notes: string): Promise<Schema<'WishlistDto'>> {
    return this.http.put(`/wishlists/${encodeURIComponent(wishlistId)}/notes`, { notes });
  }

  deleteWishlist(wishlistId: string): Promise<void> {
    return this.http.delete(`/wishlists/${encodeURIComponent(wishlistId)}`);
  }

  runWishlist(wishlistId: string): Promise<Schema<'RunWishlistResponseDto'>> {
    return this.http.post(`/wishlists/${encodeURIComponent(wishlistId)}/run`);
  }

  markWishlistSeen(wishlistId: string): Promise<void> {
    return this.http.post(`/wishlists/${encodeURIComponent(wishlistId)}/seen`);
  }

  markWishlistItemSeen(itemId: string): Promise<void> {
    return this.http.post(`/wishlists/items/${encodeURIComponent(itemId)}/seen`);
  }

  getWishlistItems(wishlistId: string, signal?: AbortSignal): Promise<Schema<'WishlistItemDto'>[]> {
    return this.http.get(`/wishlists/${encodeURIComponent(wishlistId)}/items`, signal);
  }

  /**
   * With an ID of the caller's choosing, the item can be shown before the daemon answers.
   * `search: false` leaves it for the next check even when the wishlist searches on add.
   */
  addWishlistItem(wishlistId: string, item: Schema<'WishlistItemRequestDto'>, { itemId, search = true, ...save }: {
    itemId?: string; search?: boolean; review?: Schema<'WishlistReviewDto'> | null; newOnly?: boolean } = {}): Promise<Schema<'WishlistItemDto'>> {
    const query = new URLSearchParams({ ...(itemId ? { itemId } : {}), ...(search ? {} : { search: 'false' }) }).toString();
    return this.http.post(`/wishlists/${encodeURIComponent(wishlistId)}/items${query ? `?${query}` : ''}`, { item, ...save });
  }

  /** The songs and albums of a source item, in its order. */
  getWishlistItemMembers(itemId: string, signal?: AbortSignal): Promise<Schema<'WishlistItemDto'>[]> {
    return this.http.get(`/wishlists/items/${encodeURIComponent(itemId)}/members`, signal);
  }

  /** The rows of a preview of a source item that it excludes now, and with `newOnly` those it does not list yet. Left out, as its next read would have it. */
  getWishlistItemExcludedPreviewRows(itemId: string, previewId: string, revision: number | string, newOnly?: boolean): Promise<string[]> {
    return this.http.get(`/wishlists/items/${encodeURIComponent(itemId)}/previews/${encodeURIComponent(previewId)}/excluded${queryString({ revision: String(revision), newOnly })}`);
  }

  /** Leaves one of a source's songs or albums out, or wants it again. */
  setWishlistItemExcluded(itemId: string, excluded: boolean): Promise<Schema<'WishlistItemDto'>> {
    return this.http.post(`/wishlists/items/${encodeURIComponent(itemId)}/${excluded ? 'exclude' : 'include'}`);
  }

  /** With a review of a source, the item excludes exactly what the review left unchosen. */
  updateWishlistItem(itemId: string, item: Schema<'WishlistItemRequestDto'>,
    save: { review?: Schema<'WishlistReviewDto'> | null; newOnly?: boolean } = {}): Promise<Schema<'WishlistItemDto'>> {
    return this.http.put(`/wishlists/items/${encodeURIComponent(itemId)}`, { item, ...save });
  }

  moveWishlistItem(itemId: string, wishlistId: string): Promise<Schema<'WishlistItemDto'>> {
    return this.http.post(`/wishlists/items/${encodeURIComponent(itemId)}/move`, { wishlistId });
  }

  deleteWishlistItem(itemId: string): Promise<void> {
    return this.http.delete(`/wishlists/items/${encodeURIComponent(itemId)}`);
  }

  runWishlistItem(itemId: string): Promise<void> {
    return this.http.post(`/wishlists/items/${encodeURIComponent(itemId)}/run`);
  }

  /** Run a job again; extractAgain reads its source afresh instead of replaying its saved items. */
  runAgain(jobId: string, extractAgain = false): Promise<JobSummaryDto> {
    return this.http.post(`/jobs/${encodeURIComponent(jobId)}/rerun${queryString({ extractAgain: extractAgain || undefined })}`);
  }

  /** Run a job again as it was changed in the automatic download dialog. */
  runEdited(jobId: string, edited: Schema<'JobRerunDraftDto'>): Promise<JobSummaryDto> {
    return this.http.post(`/jobs/${encodeURIComponent(jobId)}/rerun`, edited);
  }

  getSearchDraft(jobId: string): Promise<Schema<'JobSearchDraftDto'>> {
    return this.http.get(`/jobs/${encodeURIComponent(jobId)}/search-draft`);
  }

  /** A job's request read back as a draft for the automatic download dialog. */
  getRerunDraft(jobId: string): Promise<Schema<'JobRerunDraftDto'>> {
    return this.http.get(`/jobs/${encodeURIComponent(jobId)}/rerun-draft`);
  }

  retryDirectory(jobId: string, memberJobId?: string): Promise<JobSummaryDto> {
    return this.http.post(`/jobs/${encodeURIComponent(jobId)}/retry-directory${queryString({ memberJobId })}`);
  }

  retryTransfer(transferId: string): Promise<JobSummaryDto> {
    return this.http.post(`/transfers/${encodeURIComponent(transferId)}/retry`, undefined);
  }

  cancelTransfer(transferId: string, signal?: AbortSignal): Promise<Schema<'TransferStateDto'>> {
    return this.http.post(`/transfers/${encodeURIComponent(transferId)}/cancel`, undefined, signal);
  }

  getTransferTimeline(scope: Schema<'TransferTimelineScopeDto'>, signal?: AbortSignal): Promise<Schema<'TransferTimelineUpdateDto'>> {
    return this.http.post('/transfers/timeline', scope, signal);
  }

  cancelTransfers(direction: 'Download' | 'Upload', scope: Schema<'TransferCancellationScope'>, filter?: Pick<Schema<'BulkCancelTransfersRequestDto'>, 'username' | 'groupRef' | 'filterText'>, signal?: AbortSignal): Promise<TransferCommandReceiptDto> {
    const request: Schema<'BulkCancelTransfersRequestDto'> = { direction, scope, ...filter };
    return this.http.post('/transfers/cancel', request, signal);
  }

  removeTransfer(transferId: string, signal?: AbortSignal): Promise<void> {
    return this.http.delete(`/transfers/${encodeURIComponent(transferId)}`, signal);
  }

  removeTransfers(direction: Schema<'TransferDirection'>, filter: Pick<Schema<'RemoveTransfersRequestDto'>, 'username' | 'groupRef' | 'filterText'>, signal?: AbortSignal): Promise<TransferCommandReceiptDto> {
    const request: Schema<'RemoveTransfersRequestDto'> = { direction, ...filter };
    return this.http.post('/transfers/remove', request, signal);
  }

  getTransferAnalytics(range: '24h' | '7d' | '30d' | '90d' | '1y' | 'all', signal?: AbortSignal): Promise<TransferAnalyticsDto> {
    return this.http.get(`/transfers/analytics${queryString({ range })}`, signal);
  }

  /** What the standard and full suggestion indexes cost to download and keep. */
  getSearchIndexSizes(signal?: AbortSignal): Promise<Schema<'SearchIndexSizesDto'>> {
    return this.http.get('/search-completions/index', signal);
  }

  /** Checks the suggestion index again, retrying a failed download. */
  retrySearchIndex(): Promise<void> {
    return this.http.post('/search-completions/index/retry');
  }

  /** Stores daemon settings, as the Settings page does. Saved settings that no longer apply go with any change, even none. */
  changeSettings(changes: { name: string; text: string }[]): Promise<Schema<'DaemonSettingsDto'>> {
    return this.http.patch('/settings', { changes });
  }

  /** Album, track or artist suggestions for search text from the daemon's index, when web-search-completions is on.
   *  With split search fields, q is the title and artist the artist. */
  getSearchCompletions(kind: Schema<'SearchCompletionKind'>, q: string, artist: string | null, signal?: AbortSignal, offset = 0): Promise<Schema<'SearchCompletionPageDto'>> {
    return this.http.get(`/search-completions${queryString({ kind, q, artist, offset: offset || null })}`, signal);
  }

  getUserProfile(username: string, refresh = false, signal?: AbortSignal, partial = false): Promise<UserProfileDto> {
    return this.http.get(`/users/${encodeURIComponent(username)}/profile${queryString(partial ? { partial } : { refresh })}`, signal);
  }

  /** The users opened by name, newest first. */
  getUserHistory(signal?: AbortSignal): Promise<Schema<'UserHistoryEntryDto'>[]> {
    return this.http.get('/users/history', signal);
  }

  recordUserHistory(username: string): Promise<void> {
    return this.http.put(`/users/history/${encodeURIComponent(username)}`, undefined);
  }

  removeUserHistory(username: string): Promise<void> {
    return this.http.delete(`/users/history/${encodeURIComponent(username)}`);
  }

  startUserBrowse(username: string, refresh = false, signal?: AbortSignal): Promise<UserBrowseDto> {
    const request: Schema<'StartUserBrowseRequestDto'> = { refresh };
    return this.http.post(`/users/${encodeURIComponent(username)}/browses`, request, signal);
  }

  cancelUserBrowse(browseId: string): Promise<UserBrowseDto> {
    return this.http.post(`/user-browses/${encodeURIComponent(browseId)}/cancel`);
  }

  getUserBrowse(browseId: string, signal?: AbortSignal): Promise<UserBrowseDto> {
    return this.http.get(`/user-browses/${encodeURIComponent(browseId)}`, signal);
  }

  getUserBrowseSnapshot(browseId: string, signal?: AbortSignal): Promise<StateSnapshotDto> {
    return this.http.get(`/user-browses/${encodeURIComponent(browseId)}/snapshot`, signal);
  }

  getUserShareDirectories(browseId: string, parentId?: number | string | null, cursor?: string | null, limit = nestedPageSize, signal?: AbortSignal): Promise<Schema<'PageDtoOfBrowseDirectoryEntryDto'>> {
    return this.http.get(`/user-browses/${encodeURIComponent(browseId)}/directories${queryString({ parentId, recursive: false, cursor, limit })}`, signal);
  }

  getUserShareFiles(browseId: string, directoryId: number | string, cursor?: string | null, limit = defaultPageSize, signal?: AbortSignal): Promise<Schema<'PageDtoOfBrowseFileEntryDto'>> {
    return this.http.get(`/user-browses/${encodeURIComponent(browseId)}/directories/${directoryId}/files${queryString({ cursor, limit })}`, signal);
  }

  searchUserShares(browseId: string, query: string, cursor?: string | null, limit = nestedPageSize, signal?: AbortSignal): Promise<BrowseSearchPageDto> {
    return this.http.get(`/user-browses/${encodeURIComponent(browseId)}/search${queryString({ query, cursor, limit })}`, signal);
  }

  startUserShareDownloads(
    browseId: string,
    requestId: string,
    selections: Schema<'UserShareSelectionDto'>[],
    signal?: AbortSignal,
    excludedFileIds?: string[],
    excludedDirectoryIds?: string[],
    options?: Schema<'SubmissionOptionsDto'>,
  ): Promise<StartUserShareDownloadsResponseDto> {
    const request: Schema<'StartUserShareDownloadsRequestDto'> = { idempotencyKey: requestId, selections, excludedFileIds: excludedFileIds?.map(Number), excludedDirectoryIds: excludedDirectoryIds?.map(Number), options };
    return this.http.post(`/user-browses/${encodeURIComponent(browseId)}/downloads`, request, signal);
  }

  getConversations(cursor?: string | null, limit = defaultPageSize, signal?: AbortSignal): Promise<Schema<'PageDtoOfConversationSummaryDto'>> {
    return this.http.get(`/chat/conversations${queryString({ cursor, limit })}`, signal);
  }

  getAvailableRooms(refresh = false, signal?: AbortSignal): Promise<Schema<'AvailableRoomPageDto'>> {
    // The daemon keeps the whole server room list; one page holds all of it.
    return this.http.get(`/chat/rooms/available${queryString({ limit: 20_000, refresh })}`, signal);
  }

  /** Everyone in a joined room: the daemon keeps the whole roster, and one page holds it. */
  getRoomMembers(roomId: string, signal?: AbortSignal): Promise<Schema<'RoomMemberPageDto'>> {
    return this.http.get(`/chat/rooms/${encodeURIComponent(roomId)}/members${queryString({ limit: 20_000 })}`, signal);
  }

  /** The rooms kept or occupied now, not those left. */
  getCurrentChatRooms(cursor?: string | null, limit = defaultPageSize, signal?: AbortSignal): Promise<Schema<'PageDtoOfChatRoomSummaryDto'>> {
    return this.http.get(`/chat/rooms${queryString({ state: 'Current', cursor, limit })}`, signal);
  }

  getConversationSnapshot(conversationId: string, signal?: AbortSignal): Promise<StateSnapshotDto> {
    return this.http.get(`/chat/conversations/${encodeURIComponent(conversationId)}/snapshot`, signal);
  }

  async getConversationByPeer(username: string, signal?: AbortSignal): Promise<Schema<'ConversationSummaryDto'> | null> {
    try {
      return await this.http.get(`/chat/conversations/by-peer${queryString({ username })}`, signal);
    } catch (cause) {
      if (cause instanceof DaemonApiError && cause.status === 404) return null;
      throw cause;
    }
  }

  getRoomSnapshot(roomId: string, signal?: AbortSignal): Promise<StateSnapshotDto> {
    return this.http.get(`/chat/rooms/${encodeURIComponent(roomId)}/snapshot`, signal);
  }

  getConversationMessages(conversationId: string, cursor?: string | null, limit = defaultPageSize, signal?: AbortSignal): Promise<Schema<'PageDtoOfChatMessageDto'>> {
    return this.http.get(`/chat/conversations/${encodeURIComponent(conversationId)}/messages${queryString({ cursor, limit })}`, signal);
  }

  getRoomMessages(roomId: string, cursor?: string | null, limit = defaultPageSize, signal?: AbortSignal): Promise<Schema<'PageDtoOfChatMessageDto'>> {
    return this.http.get(`/chat/rooms/${encodeURIComponent(roomId)}/messages${queryString({ cursor, limit })}`, signal);
  }

  sendPrivateMessage(username: string, text: string, messageId: string, signal?: AbortSignal): Promise<Schema<'ChatMessageDto'>> {
    const request: Schema<'SendPrivateMessageRequestDto'> = { username, text, messageId };
    return this.http.post('/chat/private-messages', request, signal);
  }

  sendConversationMessage(conversationId: string, text: string, messageId: string, signal?: AbortSignal): Promise<Schema<'ChatMessageDto'>> {
    const request: Schema<'SendChatMessageRequestDto'> = { text, messageId };
    return this.http.post(`/chat/conversations/${encodeURIComponent(conversationId)}/messages`, request, signal);
  }

  sendRoomMessage(roomId: string, text: string, messageId: string, signal?: AbortSignal): Promise<Schema<'ChatMessageDto'>> {
    const request: Schema<'SendChatMessageRequestDto'> = { text, messageId };
    return this.http.post(`/chat/rooms/${encodeURIComponent(roomId)}/messages`, request, signal);
  }

  markConversationRead(conversationId: string, throughMessageId: string, signal?: AbortSignal): Promise<Schema<'ConversationSummaryDto'>> {
    const request: Schema<'MarkChatReadRequestDto'> = { throughMessageId };
    return this.http.post(`/chat/conversations/${encodeURIComponent(conversationId)}/read`, request, signal);
  }

  markRoomRead(roomId: string, throughMessageId: string, signal?: AbortSignal): Promise<Schema<'ChatRoomSummaryDto'>> {
    const request: Schema<'MarkChatReadRequestDto'> = { throughMessageId };
    return this.http.post(`/chat/rooms/${encodeURIComponent(roomId)}/read`, request, signal);
  }

  joinRoom(roomName: string, signal?: AbortSignal): Promise<Schema<'ChatRoomSummaryDto'>> {
    const request: Schema<'JoinRoomRequestDto'> = { roomName, remember: true };
    return this.http.post('/chat/rooms', request, signal);
  }

  leaveRoom(roomId: string, signal?: AbortSignal): Promise<Schema<'ChatRoomSummaryDto'>> {
    return this.http.delete(`/chat/rooms/${encodeURIComponent(roomId)}`, signal);
  }

  deleteConversation(conversationId: string, signal?: AbortSignal): Promise<void> {
    return this.http.delete(`/chat/conversations/${encodeURIComponent(conversationId)}`, signal);
  }

  getSearchViewRevisionLifetime(viewId: string, revision: number, signal: AbortSignal): Promise<Schema<'SearchViewRevisionLifetimeDto'>> {
    return this.http.get(`/search-views/${encodeURIComponent(viewId)}/revisions/${revision}/lifetime`, signal);
  }

  getSearchViewUpdate(viewId: string, afterRevision: number, signal?: AbortSignal,
    waitForChange = String(afterRevision) === '0'): Promise<SearchViewUpdateDto> {
    return this.http.get(
      `/search-views/${encodeURIComponent(viewId)}/updates${queryString({ afterRevision,
        waitForChange: waitForChange ? true : undefined })}`,
      signal,
    );
  }

  getSearchViewFiles(viewId: string, revision: number, cursor?: string | null, limit = searchFilePageSize, sortOrder?: Schema<'SearchViewSortOrder'>, signal?: AbortSignal): Promise<SearchViewFilePageDto> {
    return this.http.get(
      `/search-views/${encodeURIComponent(viewId)}/files${queryString({ revision, cursor, limit, sortOrder })}`,
      signal,
    );
  }

  getSearchViewDirectories(viewId: string, revision: number, cursor?: string | null, limit = searchDirectoryPageSize, sortOrder?: Schema<'SearchViewSortOrder'>, signal?: AbortSignal): Promise<SearchViewDirectoryPageDto> {
    return this.http.get(
      `/search-views/${encodeURIComponent(viewId)}/directories${queryString({ revision, cursor, limit, sortOrder })}`,
      signal,
    );
  }

  getSearchViewTrackGroups(viewId: string, revision: number, cursor?: string | null, limit = searchFilePageSize, signal?: AbortSignal): Promise<SearchViewTrackGroupPageDto> {
    return this.http.get(
      `/search-views/${encodeURIComponent(viewId)}/track-groups${queryString({ revision, cursor, limit })}`,
      signal,
    );
  }

  getSearchViewDirectoryFiles(viewId: string, directoryRef: string, revision: number, cursor?: string | null, limit = nestedPageSize, signal?: AbortSignal): Promise<Schema<'SearchViewDirectoryFilePageDto'>> {
    return this.http.get(
      `/search-views/${encodeURIComponent(viewId)}/directories/${encodeURIComponent(directoryRef)}/files${queryString({ revision, cursor, limit })}`,
      signal,
    );
  }

  getSearchViewAlbumGroups(viewId: string, revision: number, cursor?: string | null, limit = searchDirectoryPageSize, signal?: AbortSignal): Promise<SearchViewAlbumGroupPageDto> {
    return this.http.get(
      `/search-views/${encodeURIComponent(viewId)}/album-groups${queryString({ revision, cursor, limit })}`,
      signal,
    );
  }

  retrieveSearchViewDirectory(viewId: string, revision: number, directory: Schema<'PeerDirectoryRefDto'>, idempotencyKey: string): Promise<Schema<'JobSummaryDto'>> {
    return this.http.post(`/search-views/${encodeURIComponent(viewId)}/directories/retrieve`, { revision, directory, idempotencyKey });
  }

  getSearchViewTrackGroupOptions(viewId: string, groupRef: string, revision: number,
    query: GroupOptionQuery = {}, signal?: AbortSignal): Promise<Schema<'SearchViewTrackGroupOptionPageDto'>> {
    return this.http.get(`/search-views/${encodeURIComponent(viewId)}/track-groups/${encodeURIComponent(groupRef)}/options${queryString({ revision, limit: searchFilePageSize, ...query })}`, signal);
  }

  getSearchViewAlbumGroupOptions(viewId: string, groupRef: string, revision: number,
    query: GroupOptionQuery = {}, signal?: AbortSignal): Promise<Schema<'SearchViewAlbumGroupOptionPageDto'>> {
    return this.http.get(`/search-views/${encodeURIComponent(viewId)}/album-groups/${encodeURIComponent(groupRef)}/options${queryString({ revision, limit: searchDirectoryPageSize, ...query })}`, signal);
  }

  resolveSearchViewChosenOptions(viewId: string, request: Schema<'ResolveSearchViewChosenOptionsRequestDto'>, signal?: AbortSignal): Promise<Schema<'ResolveSearchViewChosenOptionsResponseDto'>> {
    return this.http.post(`/search-views/${encodeURIComponent(viewId)}/chosen-options/resolve`, request, signal);
  }

  commitSearchView(
    viewId: string,
    request: Schema<'CommitSearchViewSelectionRequestDto'>,
    signal?: AbortSignal,
  ): Promise<CommitSearchViewSelectionResponseDto> {
    return this.http.post(`/search-views/${encodeURIComponent(viewId)}/commit`, request, signal);
  }

}

function searchDraftFromDetail(
  detail: Schema<'JobDetailDto'>,
  kind: SearchViewSummaryDto['kind'],
): SearchDraft {
  const payload = detail.payload?.kind === 'Search' ? detail.payload : null;
  const song = payload?.songQuery ?? (detail.payload?.kind === 'Song' || detail.payload?.kind === 'SongGroups'
    ? detail.payload.query : null);
  const album = payload?.albumQuery ?? (detail.payload?.kind === 'Album' || detail.payload?.kind === 'AlbumGroups'
    ? detail.payload.query : null);
  const resultMode = modeForProjection(kind);
  const group = isGroupSearchMode(resultMode);
  const split = group
    ? Boolean(song?.title || album?.album || album?.searchHint)
    : Boolean(song?.artist || album?.artist || (album?.album && album?.searchHint));
  return {
    mode: split ? 'split' : 'simple',
    resultMode,
    query: split ? '' : (group ? song?.artist ?? album?.artist : song?.title ?? album?.album ?? album?.searchHint) ?? payload?.queryText ?? detail.summary.display.queryText ?? detail.summary.display.itemName ?? '',
    artist: song?.artist ?? album?.artist ?? '',
    title: song?.title ?? album?.album ?? '',
    expectedLength: song?.length != null && Number(song.length) >= 0 ? Number(song.length) : undefined,
    albumContext: song?.album ?? undefined,
    sourceUri: song?.uri ?? album?.uri ?? undefined,
    artistMaybeWrong: song?.artistMaybeWrong ?? album?.artistMaybeWrong,
    albumSearchHint: album?.searchHint ?? undefined,
  };
}

export const daemonApi = new DaemonApiClient(daemonHttp);
/** For what an action reads first: it fails at once, as the action would, instead of acting once the daemon is back. */
export const actionApi = new DaemonApiClient();
