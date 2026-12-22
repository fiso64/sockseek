using System.Text.Json.Serialization;

namespace Sockseek.Api;

// Completeness of the available source used by this projection. A complete
// live source does not imply its asynchronous history writes have committed.
/// <summary>Whether every result the search found can still be read.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<SearchViewRetentionState>))]
public enum SearchViewRetentionState
{
    Live,
    Complete,
    Incomplete,
    Interrupted,
    Pruned,
}

/// <summary>How to arrange, filter and rank the results of a search.</summary>
/// <param name="Kind">A flat list of files, folders, or groups of the same song or album. Left out, the search decides.</param>
/// <param name="SongQuery">The song to match results against. Left out, the one the search was for.</param>
/// <param name="AlbumQuery">The album to match results against. Left out, the one the search was for.</param>
/// <param name="IncludeFullResults">Also show results that fail the required conditions.</param>
/// <param name="RefinementSettings">Conditions to apply to the results instead of those of the search.</param>
/// <param name="FilterText">Only results whose username or path contains this text.</param>
/// <param name="ProfileNames">Profiles whose conditions apply below refinementSettings.</param>
/// <param name="KeepVisibleFiles">Files to show even when filterText leaves them out.</param>
public sealed record CreateSearchViewRequestDto(
    SearchViewProjectionKind? Kind = null,
    SongQueryDto? SongQuery = null,
    AlbumQueryDto? AlbumQuery = null,
    bool IncludeFullResults = false,
    SearchSettingsPatchDto? RefinementSettings = null,
    string? FilterText = null,
    SearchViewSortOrder? SortOrder = null,
    IReadOnlyList<string>? ProfileNames = null,
    IReadOnlyList<FileCandidateRefDto>? KeepVisibleFiles = null);

/// <summary>Totals of a search view. Observed files are all the search found; projected ones are those the view shows.</summary>
/// <param name="TopLevelItemCount">How many rows the view has: files, folders or groups.</param>
/// <param name="SelectableOptionCount">How many of the options in it can be downloaded.</param>
/// <param name="PreferredFileCount">How many shown files meet the preferred conditions.</param>
/// <param name="OtherFileCount">How many do not.</param>
public sealed record SearchViewCountersDto(
    long PublicFileCount,
    long LockedFileCount,
    long PublicBytes,
    long LockedBytes,
    int ObservedPeerCount,
    long ProjectedFileCount,
    long ProjectedPublicFileCount,
    long ProjectedLockedFileCount,
    long PreferredFileCount,
    long OtherFileCount,
    long TopLevelItemCount,
    long SelectableOptionCount,
    SearchPreferenceMissesDto OtherMisses);

/// <summary>
/// For each preferred condition, how many listed results outside the preferred
/// tier miss it. Properties are named after <see cref="SearchPreferenceCondition"/>.
/// </summary>
public sealed record SearchPreferenceMissesDto(
    long Format,
    long Length,
    long Bitrate,
    long SampleRate,
    long BitDepth,
    long Title,
    long Artist,
    long Album,
    long Username,
    long ExcludeLocked);

/// <summary>A search view and its latest revision.</summary>
/// <param name="SourceJobId">The search it shows.</param>
/// <param name="ExpiresAtUtc">When the view is released, unless it is read before then.</param>
/// <param name="Revision">Grows as results arrive. Pages, refs and selections belong to one revision.</param>
/// <param name="SourceRevision">The search's own revision this one was made from.</param>
/// <param name="ConsumedSequence">How far into the search's results this revision reaches.</param>
/// <param name="IsComplete">No more results will be added.</param>
public sealed record SearchViewSummaryDto(
    Guid ViewId,
    Guid SourceJobId,
    SearchViewProjectionKind Kind,
    DateTimeOffset CreatedAtUtc,
    DateTimeOffset ExpiresAtUtc,
    long Revision,
    int SourceRevision,
    long ConsumedSequence,
    bool IsComplete,
    SearchViewRetentionState RetentionState,
    SearchViewCountersDto Counters,
    SearchViewSortOrder SortOrder = SearchViewSortOrder.Relevance,
    string? FilterText = null);

/// <summary>What a search view was opened with and the search settings it uses.</summary>
/// <param name="BaseSearchSettings">The settings before refinementSettings, when those differ.</param>
public sealed record SearchViewDefinitionDto(
    Guid ViewId,
    CreateSearchViewRequestDto Projection,
    SearchSettingsPatchDto EffectiveSearchSettings,
    SearchSettingsPatchDto? BaseSearchSettings = null);

/// <summary>How long a revision can still be read.</summary>
public sealed record SearchViewRevisionLifetimeDto(long RemainingMilliseconds);

/// <summary>The revision a page was read from, with its totals.</summary>
public sealed record SearchViewRevisionDto(
    Guid ViewId,
    long Revision,
    int SourceRevision,
    long ConsumedSequence,
    bool IsComplete,
    SearchViewRetentionState RetentionState,
    SearchViewCountersDto Counters);

/// <summary>A file a search found.</summary>
/// <param name="Ref">Names the file in selections of the same revision.</param>
/// <param name="Visibility">Whether the peer lets everyone download the file or has locked it.</param>
/// <param name="PreferenceTier">Whether it meets the preferred conditions.</param>
/// <param name="Username">The peer that shares the file.</param>
/// <param name="Filename">The file's full path as the peer shares it, with backslashes.</param>
public sealed record SearchViewFileDto(
    string Ref,
    SearchResultVisibility Visibility,
    SearchPreferenceTier PreferenceTier,
    ResultRejection NecessaryRejection,
    IReadOnlyList<SearchPreferenceCondition> SatisfiedPreferredConditions,
    IReadOnlyList<SearchPreferenceCondition> UnsatisfiedPreferredConditions,
    string Username,
    string Filename,
    PeerInfoDto Peer,
    FileMetadataDto File);

/// <summary>One page of a search-view listing: the revision it was read from and where the next page starts.</summary>
public interface ISearchViewPage
{
    SearchViewRevisionDto Revision { get; }
    string? NextCursor { get; }
}

/// <summary>A page of a search view.</summary>
public sealed record SearchViewPageDto<T>(
    SearchViewRevisionDto Revision,
    IReadOnlyList<T> Items,
    string? NextCursor) : ISearchViewPage;

/// <summary>Whether the folder shows only what the search found, or was read from the peer.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<SearchViewDirectoryRetrievalState>))]
public enum SearchViewDirectoryRetrievalState
{
    SearchResultsOnly,
    Complete,
    Incomplete,
}

/// <summary>
/// View-scoped opaque reference composed with the exact peer directory
/// identity it resolves to in the bound revision. An empty FolderPath groups
/// observed bare filenames; it cannot be used to retrieve a peer directory.
/// </summary>
/// <param name="Ref">Names the folder in selections of the same revision.</param>
public sealed record PeerDirectoryRefDto(
    string Ref,
    string Username,
    string FolderPath);

/// <summary>A folder a search found files in.</summary>
/// <param name="Ref">Names the folder in selections of the same revision.</param>
/// <param name="Username">The peer that shares the folder.</param>
/// <param name="FolderPath">The folder's full path as the peer shares it, with backslashes. Empty for files
/// shared without a folder, which cannot be read from the peer as one.</param>
/// <param name="PublicMatchingFileCount">Files the search found here that can be downloaded.</param>
/// <param name="LockedMatchingFileCount">Files the search found here that the peer has locked.</param>
/// <param name="RetrievedFileCount">Files in the folder, once it was read from the peer.</param>
/// <param name="AudioFileCount">Audio files among the retrieved files, or among the matching files when none were retrieved.</param>
/// <param name="BestChild">The highest-ranked file here.</param>
/// <param name="InitialFiles">The first files here, so that a short folder needs no second request.</param>
/// <param name="HasFilteredFiles">Whether files here are left out by the conditions or the filter.</param>
public sealed record SearchViewDirectoryDto(
    string Ref,
    string Username,
    string FolderPath,
    ShareVisibility Visibility,
    SearchPreferenceTier PreferenceTier,
    IReadOnlyList<SearchPreferenceCondition> SatisfiedPreferredConditions,
    long PublicMatchingFileCount,
    long LockedMatchingFileCount,
    long PublicMatchingBytes,
    long LockedMatchingBytes,
    long? RetrievedFileCount,
    long? RetrievedBytes,
    long AudioFileCount,
    SearchViewDirectoryRetrievalState RetrievalState,
    PeerInfoDto Peer,
    SearchViewFileDto BestChild,
    SearchViewDirectoryFilePreviewDto? InitialFiles = null,
    bool HasFilteredFiles = false);

/// <summary>A file within a folder.</summary>
/// <param name="RelativePath">The file's path below the folder.</param>
public sealed record SearchViewDirectoryFileDto(
    string Ref,
    string RelativePath,
    SearchViewFileDto File,
    string? DeepestFilteredFolder = null);

/// <summary>Totals over every file below a subfolder, loaded or not.</summary>
public sealed record SearchViewSubfolderTotalsDto(
    string RelativePath,
    long FileCount,
    long Size);

/// <summary>
/// Files come in path order, so only the subfolders a page ends inside continue on the next one.
/// PartialSubfolders gives their totals; every other subfolder seen so far is complete.
/// </summary>
public sealed record SearchViewDirectoryFilePreviewDto(
    IReadOnlyList<SearchViewDirectoryFileDto> Items,
    string? NextCursor,
    IReadOnlyList<SearchViewSubfolderTotalsDto>? PartialSubfolders = null);

/// <summary>A page of the files in a folder.</summary>
public sealed record SearchViewDirectoryFilePageDto(
    SearchViewRevisionDto Revision,
    PeerDirectoryRefDto Directory,
    IReadOnlyList<SearchViewDirectoryFileDto> Items,
    string? NextCursor,
    SearchViewDirectoryDto DirectorySummary,
    IReadOnlyList<SearchViewSubfolderTotalsDto>? PartialSubfolders = null) : ISearchViewPage;

/// <summary>Reads a whole folder from its peer.</summary>
/// <param name="IdempotencyKey">A UUID of the caller's choosing. The same key returns the retrieval already started.</param>
public sealed record RetrieveSearchViewDirectoryRequestDto(
    long Revision,
    PeerDirectoryRefDto Directory,
    Guid IdempotencyKey);

/// <summary>One song and the peers that share it.</summary>
/// <param name="ShareCount">How many peers share it.</param>
/// <param name="OptionCount">How many files of it were found.</param>
/// <param name="SelectableOptionCount">How many of them can be downloaded.</param>
/// <param name="Representative">The highest-ranked one.</param>
public sealed record SearchViewTrackGroupDto(
    string Ref,
    SongQueryDto Query,
    int ShareCount,
    long SelectableOptionCount,
    long OptionCount,
    SearchViewFileDto Representative);

/// <summary>PreviousTo or NextTo returns one neighbor of the exact option in this revision.</summary>
public sealed record SearchViewGroupOptionQuery(string? FilterText = null, string? PreviousTo = null, string? NextTo = null);

/// <summary>A page of the files found for one song, best first.</summary>
/// <param name="Positions">Each file's place among all of the song's, counting from 1.</param>
public sealed record SearchViewTrackGroupOptionPageDto(
    SearchViewRevisionDto Revision,
    string GroupRef,
    IReadOnlyList<SearchViewFileDto> Items,
    string? NextCursor,
    IReadOnlyList<int>? Positions = null) : ISearchViewPage;

/// <summary>One album and the peers that share it.</summary>
/// <param name="ShareCount">How many peers share it.</param>
/// <param name="OptionCount">How many folders of it were found.</param>
/// <param name="SelectableOptionCount">How many of them can be downloaded.</param>
/// <param name="Representative">The highest-ranked one.</param>
public sealed record SearchViewAlbumGroupDto(
    string Ref,
    AlbumQueryDto Query,
    int ShareCount,
    long SelectableOptionCount,
    long OptionCount,
    SearchViewDirectoryDto Representative);

/// <summary>A page of the folders found for one album, best first.</summary>
/// <param name="Positions">Each folder's place among all of the album's, counting from 1.</param>
public sealed record SearchViewAlbumGroupOptionPageDto(
    SearchViewRevisionDto Revision,
    string GroupRef,
    IReadOnlyList<SearchViewDirectoryDto> Items,
    string? NextCursor,
    IReadOnlyList<int>? Positions = null) : ISearchViewPage;

/// <summary>Reads browser-held group choices against one immutable revision; it does not save them.</summary>
public sealed record ResolveSearchViewChosenOptionsRequestDto(
    long Revision,
    IReadOnlyDictionary<string, string> ChosenOptions);

/// <summary>The option chosen in a group. Track and album are null when it is gone.</summary>
/// <param name="Position">Its place among the group's options, counting from 1; null when it left the group.</param>
public sealed record SearchViewChosenOptionDto(
    string GroupRef,
    string OptionRef,
    SearchViewFileDto? Track,
    SearchViewDirectoryDto? Album,
    int? Position = null);

public sealed record ResolveSearchViewChosenOptionsResponseDto(
    SearchViewRevisionDto Revision,
    IReadOnlyList<SearchViewChosenOptionDto> Items);

/// <summary>The view's latest summary and whether it is newer than the client's.</summary>
public sealed record SearchViewUpdateDto(
    SearchViewSummaryDto Summary,
    bool HasNewRevision);

/// <summary>Downloads what was picked in a search view.</summary>
/// <param name="Revision">The revision the refs come from.</param>
/// <param name="Selection">The picked rows, by ref: files, folders or groups.</param>
/// <param name="IdempotencyKey">A UUID of the caller's choosing. The same key returns the submission already accepted.</param>
/// <param name="ExcludedFileRefs">Files to leave out of picked folders.</param>
/// <param name="IncludedFileRefs">Files to download from folders that are not picked.</param>
/// <param name="ChosenOptions">The option to download for a group, by the group's ref. A group left out may use any of its options.</param>
/// <param name="AlbumFileSelections">Which files of an album to download, by the group's ref. An album left out is downloaded whole.</param>
/// <param name="Options">Settings for the downloads.</param>
/// <param name="ExcludedFileIdentities">Excluded files that this revision no longer shows, by ref.</param>
/// <param name="UseRepresentativeWhenUnchosen">For a group without a chosen option, use only its representative instead of trying others.</param>
/// <param name="DirectoryPathRules">Subfolders to download or leave out.</param>
public sealed record CommitSearchViewSelectionRequestDto(
    long Revision,
    RefSelectionExpressionDto Selection,
    Guid IdempotencyKey,
    IReadOnlyList<string>? ExcludedFileRefs = null,
    IReadOnlyList<string>? IncludedFileRefs = null,
    IReadOnlyDictionary<string, string>? ChosenOptions = null,
    IReadOnlyDictionary<string, RefSelectionExpressionDto>? AlbumFileSelections = null,
    SubmissionOptionsDto? Options = null,
    IReadOnlyDictionary<string, FileCandidateRefDto>? ExcludedFileIdentities = null,
    bool? UseRepresentativeWhenUnchosen = null,
    IReadOnlyList<SearchViewDirectoryPathRuleDto>? DirectoryPathRules = null);

/// <summary>A browser-owned selection override for matching files below a directory-relative subfolder.</summary>
public sealed record SearchViewDirectoryPathRuleDto(
    string DirectoryRef,
    string RelativePath,
    bool Selected,
    bool IncludeFilteredFiles = false);

/// <summary>Asks which of these groups the library already holds, under the given download settings.</summary>
public sealed record SearchViewLibraryMatchesRequestDto(long Revision, IReadOnlyList<string> GroupRefs, SubmissionOptionsDto? Options = null);

/// <summary>Read-only effective defaults for the job kinds in a client-owned selection.</summary>
public sealed record ResolveSearchViewSelectionSettingsRequestDto(
    long Revision,
    RefSelectionExpressionDto Selection,
    IReadOnlyList<string>? IncludedFileRefs = null,
    IReadOnlyList<SearchViewDirectoryPathRuleDto>? DirectoryPathRules = null,
    SubmissionOptionsDto? Options = null);

/// <summary>The settings one kind of job in the selection would run with.</summary>
public sealed record SearchViewSelectionSettingsVariantDto(
    ServerJobKind JobKind,
    EffectiveDownloadSettingsDto Settings,
    IReadOnlyList<AppliedProfileDto> AppliedProfiles);

/// <summary>The settings the selection's jobs would run with, by kind.</summary>
public sealed record ResolveSearchViewSelectionSettingsResponseDto(
    long Revision,
    IReadOnlyList<SearchViewSelectionSettingsVariantDto> Variants);

/// <summary>Counts files visible in the bound revision, not files a future folder browse might discover.</summary>
public sealed record CountSearchViewSelectionRequestDto(
    long Revision,
    RefSelectionExpressionDto Selection,
    IReadOnlyList<string>? ExcludedFileRefs = null,
    IReadOnlyList<string>? IncludedFileRefs = null,
    IReadOnlyDictionary<string, string>? ChosenOptions = null,
    IReadOnlyDictionary<string, RefSelectionExpressionDto>? AlbumFileSelections = null,
    IReadOnlyDictionary<string, FileCandidateRefDto>? ExcludedFileIdentities = null,
    IReadOnlyList<SearchViewDirectoryPathRuleDto>? DirectoryPathRules = null);

/// <summary>How many files a selection holds.</summary>
/// <param name="MissingRefs">Chosen top-level refs this revision no longer holds; they count as nothing.</param>
public sealed record CountSearchViewSelectionResponseDto(
    long Revision,
    long PublicFileCount,
    long LockedFileCount,
    long SelectedItemCount,
    IReadOnlyList<string>? MissingRefs = null);

/// <summary>What came of a selection. Each picked row is resolved on its own, so some may be rejected.</summary>
/// <param name="JobId">The job that holds the downloads.</param>
public sealed record CommitSearchViewSelectionResponseDto(
    Guid ViewId,
    long ViewRevision,
    Guid? SubmissionId,
    Guid? WorkflowId,
    long RequestedCount,
    long ResolvedCount,
    long SubmittedCount,
    long SkippedCount,
    long RejectedCount,
    IReadOnlyList<ReasonCountDto> RejectionReasons,
    Guid? JobId = null);

/// <summary>How a search's results are arranged unless a search view asks otherwise.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<SearchDefaultProjectionKind>))]
public enum SearchDefaultProjectionKind
{
    GenericFile,
    Track,
    Album,
}

/// <summary>How a search view arranges results.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<SearchViewProjectionKind>))]
public enum SearchViewProjectionKind
{
    Files,
    GenericDirectories,
    AlbumDirectories,
    TrackGroups,
    AlbumGroups,
}

/// <summary>How a search view orders its rows.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<SearchViewSortOrder>))]
public enum SearchViewSortOrder
{
    Relevance,
    UploadSpeed,
    QueueDepth,
    ItemSizeAscending,
    ItemSizeDescending,
    DirectorySizeAscending,
    DirectorySizeDescending,
    FileCountAscending,
    FileCountDescending,
    DirectoryNameAscending,
    DirectoryNameDescending,
}

/// <summary>Whether a file can be downloaded or the peer has locked it.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<SearchResultVisibility>))]
public enum SearchResultVisibility
{
    Public,
    Locked,
}

/// <summary>Preferred meets the preferred conditions; Other does not.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<SearchPreferenceTier>))]
public enum SearchPreferenceTier
{
    Preferred,
    Other,
}

/// <summary>A preferred condition.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<SearchPreferenceCondition>))]
public enum SearchPreferenceCondition
{
    Format = 0,
    Length = 1,
    Bitrate = 2,
    SampleRate = 3,
    BitDepth = 4,
    Title = 5,
    Artist = 6,
    Album = 7,
    Username = 8,
    ExcludeLocked = 9,
}
