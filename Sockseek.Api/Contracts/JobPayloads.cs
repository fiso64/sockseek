using System.Text.Json.Serialization;

namespace Sockseek.Api;

/// <summary>
/// Typed job-specific payload carried by JobDetailDto. Switch on the JSON "kind" discriminator
/// or the concrete DTO type.
/// </summary>
[JsonPolymorphic(TypeDiscriminatorPropertyName = "kind")]
[JsonDerivedType(typeof(ExtractJobPayloadDto), nameof(ServerJobKind.Extract))]
[JsonDerivedType(typeof(SearchJobPayloadDto), nameof(ServerJobKind.Search))]
[JsonDerivedType(typeof(SongJobPayloadDto), nameof(ServerJobKind.Song))]
[JsonDerivedType(typeof(AlbumJobPayloadDto), nameof(ServerJobKind.Album))]
[JsonDerivedType(typeof(SongGroupsJobPayloadDto), nameof(ServerJobKind.SongGroups))]
[JsonDerivedType(typeof(AlbumGroupsJobPayloadDto), nameof(ServerJobKind.AlbumGroups))]
[JsonDerivedType(typeof(JobListPayloadDto), nameof(ServerJobKind.JobList))]
[JsonDerivedType(typeof(RetrieveFolderJobPayloadDto), nameof(ServerJobKind.RetrieveFolder))]
[JsonDerivedType(typeof(RemoteFileJobPayloadDto), nameof(ServerJobKind.RemoteFile))]
[JsonDerivedType(typeof(RemoteDirectoryJobPayloadDto), nameof(ServerJobKind.RemoteDirectory))]
[JsonDerivedType(typeof(GenericJobPayloadDto), nameof(ServerJobKind.Generic))]
public closed record JobPayloadDto;

public sealed record DirectoryTransferEntryDto(
    PeerFileTargetDto Target,
    IReadOnlyList<string> RelativeDirectoryComponents);

public sealed record DirectoryTransferPlanDto(
    string DisplayRoot,
    IReadOnlyList<DirectoryTransferEntryDto> Entries,
    long TotalKnownBytes);

/// <summary>
/// One accepted file. Child/File may be absent before child registration or
/// after independent child-history pruning; parent totals do not infer its outcome.
/// </summary>
public sealed record DirectoryManifestEntryDto(
    int Ordinal,
    PeerFileTargetDto Target,
    IReadOnlyList<string> RelativeDirectoryComponents,
    Guid? ChildJobId,
    JobSummaryDto? Child = null,
    FileDownloadStateDto? File = null);

/// <summary>
/// Files in one directory attempt, in the order they were accepted. Pin AttemptNumber while paging.
/// </summary>
/// <param name="EntryCount">Number of accepted files.</param>
/// <param name="TotalKnownBytes">Known bytes of the accepted files.</param>
public sealed record DirectoryManifestPageDto(
    int AttemptNumber,
    string DisplayRoot,
    int EntryCount,
    long TotalKnownBytes,
    bool ChildrenMaterialized,
    long JobRevision,
    IReadOnlyList<DirectoryManifestEntryDto> Items,
    int? NextOrdinal);

[JsonConverter(typeof(JsonStringEnumConverter<ServerExistingFileSource>))]
public enum ServerExistingFileSource { CompletionHistory, Library, Destination, DownloadRecord }

/// <param name="ExistingFileSource">What said a skipped file exists: a list's index, a music folder, the destination, or the server's record of its downloads.</param>
/// <param name="RecordedAt">When the server's record says a skipped file was downloaded.</param>
public sealed record FileDownloadStateDto(
    string? DownloadPath,
    long BytesTransferred,
    long? FileSize,
    double? ProgressPercent,
    ServerExistingFileSource? ExistingFileSource = null,
    bool Reused = false,
    DateTimeOffset? RecordedAt = null);

public sealed record DirectoryDownloadStateDto(
    string Phase,
    int? AttemptNumber,
    string? DownloadPath,
    int FileCount,
    int TerminalFileCount,
    int SuccessfulFileCount,
    int FailedFileCount,
    long BytesTransferred,
    long TotalKnownBytes,
    double? ProgressPercent,
    int UnknownFileSizeCount,
    ServerExistingFileSource? ExistingFileSource = null,
    int SkippedFileCount = 0,
    int DownloadedFileCount = 0,
    int ReusedFileCount = 0,
    DateTimeOffset? RecordedAt = null);

/// <summary>
/// Payload for extract jobs.
/// </summary>
/// <param name="ResultJobId">Semantic job produced and automatically processed by extraction.</param>
public sealed record ExtractJobPayloadDto(
    string Input,
    string? InputType,
    Guid? ResultJobId) : JobPayloadDto;

/// <summary>
/// Payload for search jobs. Use a revision-bound Search View for result items;
/// the default projection and result counts are in the job summary.
/// </summary>
/// <param name="QueryText">Raw text submitted to Soulseek.</param>
/// <param name="SongQuery">Immutable file/track query, when applicable.</param>
/// <param name="AlbumQuery">Immutable album query, when applicable.</param>
/// <param name="IncludeFullResults">Whether the accepted file projection includes rows that fail necessary conditions.</param>
/// <param name="Revision">Current raw observation revision.</param>
public sealed record SearchJobPayloadDto(
    string QueryText,
    SongQueryDto? SongQuery,
    AlbumQueryDto? AlbumQuery,
    bool IncludeFullResults,
    int Revision,
    bool IsComplete) : JobPayloadDto;

/// <summary>
/// The first required condition a search result fails, in this order. None
/// means it satisfies them all.
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter<ResultRejection>))]
public enum ResultRejection : byte
{
    None,
    // Files.
    Format,
    Length,
    Bitrate,
    SampleRate,
    BitDepth,
    StrictTitle,
    StrictArtist,
    StrictAlbum,
    User,
    Locked,
    /// <summary>The peer is ignored after earlier failed downloads in this workflow.</summary>
    IgnoredPeer,
    // Album folders.
    FolderBelowMinimumTracks,
    FolderAboveMaximumTracks,
    FolderMissingRequiredTracks,
    FolderQuality,
}

/// <summary>How many results one condition rejected.</summary>
public sealed record ResultRejectionCount(ResultRejection Reason, int Count);

/// <summary>
/// Payload for song jobs. The job's own state is in its summary.
/// </summary>
/// <param name="Resolved">The file chosen for download, once one is.</param>
/// <param name="ExactTarget">The file the job was asked for by identity, when it was not searched for.</param>
/// <param name="LastAttemptedFile">
/// The file most recently tried, when it is not the resolved file; an observation, not a download instruction.
/// </param>
/// <param name="Rejections">
/// Present only when the job failed because no result matched: how many results each condition rejected.
/// </param>
public sealed record SongJobPayloadDto(
    SongQueryDto Query,
    int? CandidateCount,
    FileDownloadStateDto File,
    PeerFileDto? Resolved = null,
    SongDownloadSource DownloadSource = SongDownloadSource.None,
    PeerFileTargetDto? ExactTarget = null,
    PeerFileDto? LastAttemptedFile = null,
    FallbackSourceDto? Fallback = null,
    IReadOnlyList<ResultRejectionCount>? Rejections = null,
    int? LengthTolerance = null) : JobPayloadDto;

public sealed record FallbackSourceDto(string Provider, string? Title = null, string? Reference = null);

/// <summary>
/// Payload for album search/download jobs.
/// </summary>
/// <param name="ResolvedFolderUsername">
/// Username of the folder selected/downloaded by the album job, when known.
/// </param>
/// <param name="ResolvedFolderPath">
/// Folder path selected/downloaded by the album job, when known.
/// </param>
public sealed record AlbumJobPayloadDto(
    AlbumQueryDto Query,
    int ResultCount,
    DirectoryDownloadStateDto Directory,
    string? ResolvedFolderUsername,
    string? ResolvedFolderPath,
    IReadOnlyList<ResultRejectionCount>? Rejections = null,
    int? MinTrackCount = null,
    int? MaxTrackCount = null) : JobPayloadDto;

public sealed record RemoteFileJobPayloadDto(
    PeerFileTargetDto Target,
    IReadOnlyList<string> OutputPathComponents,
    FileDownloadStateDto File) : JobPayloadDto;

[JsonConverter(typeof(JsonStringEnumConverter<RemoteDirectorySourceKindDto>))]
public enum RemoteDirectorySourceKindDto
{
    PeerDirectory,
    Resolved,
}

/// <summary>Typed state for a peer-directory or exact resolved directory plan.</summary>
/// <param name="SourceUsername">Exact peer for either source kind when known; null for plans without a single peer.</param>
/// <param name="SourceFolderPath">Exact original remote folder path when an explicit peer directory or a resolved plan with known directory origin owns the selection; null for independent-file logical plans without a directory origin.</param>
public sealed record RemoteDirectoryJobPayloadDto(
    RemoteDirectorySourceKindDto SourceKind,
    string? SourceUsername,
    string? SourceFolderPath,
    DirectoryDownloadStateDto Directory,
    string? DisplayRoot = null) : JobPayloadDto;

/// <summary>
/// Payload for group track download jobs.
/// </summary>
public sealed record SongGroupsJobPayloadDto(
    SongQueryDto Query,
    int SongCount,
    int CompletedSongCount,
    int SucceededSongCount,
    int FailedSongCount,
    int SkippedSongCount = 0) : JobPayloadDto;

/// <summary>
/// Payload for album-groups jobs, which search for distinct album candidates.
/// </summary>
public sealed record AlbumGroupsJobPayloadDto(
    AlbumQueryDto Query,
    int ResultCount,
    int CompletedAlbumCount,
    int SucceededAlbumCount,
    int FailedAlbumCount,
    int SkippedAlbumCount = 0) : JobPayloadDto;

/// <summary>
/// Payload for job-list jobs. Direct children are listed through the jobs collection.
/// </summary>
public sealed record JobListPayloadDto(
    int Count,
    int ActiveJobCount,
    int CompletedJobCount,
    int SucceededJobCount,
    int FailedJobCount,
    int SkippedJobCount = 0) : JobPayloadDto;

/// <summary>
/// Payload for full-folder retrieval jobs started from album result views.
/// </summary>
public sealed record RetrieveFolderJobPayloadDto(
    string FolderPath,
    string Username,
    int NewFilesFoundCount,
    ServerFolderRetrievalOutcome RetrievalOutcome) : JobPayloadDto;

/// <summary>
/// Fallback payload for job kinds without a specialized DTO.
/// </summary>
public sealed record GenericJobPayloadDto(
    string Text) : JobPayloadDto;

/// <summary>Source that produced a terminal song download.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<SongDownloadSource>))]
public enum SongDownloadSource
{
    None = 0,
    Soulseek = 1,
    Fallback = 2,
}

/// <summary>
/// Outcome of a retrieve-folder job.
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter<ServerFolderRetrievalOutcome>))]
public enum ServerFolderRetrievalOutcome
{
    /// <summary>Folder retrieval has not finished yet.</summary>
    None,
    /// <summary>Folder retrieval completed successfully.</summary>
    Completed,
    /// <summary>Folder retrieval was cancelled.</summary>
    Cancelled,
    /// <summary>Folder retrieval failed for a non-cancellation reason.</summary>
    Failed,
}
