using System.Text.Json.Serialization;

namespace Sockseek.Api;

/// <summary>
/// A job and the settings to run it with. The same request submits the job,
/// previews it, or reads the settings it would run with.
/// </summary>
/// <param name="IdempotencyKey">
/// On submit: a key of the caller's choosing. Sending the same request again
/// with the same key returns the job already accepted instead of a second one,
/// and the key becomes the submission's id.
/// </param>
public sealed record JobRequestDto(
    JobDraftDto Job,
    SubmissionOptionsDto? Options = null,
    Guid? IdempotencyKey = null);

public sealed record SourceMutationDto(
    string Kind,
    string Source,
    int LineNumber = 0,
    int ItemNumber = 1,
    int CsvColumnCount = 0,
    string? TrackUri = null,
    string? RecordHash = null);

public sealed record JobProvenanceDto(
    int ItemNumber = 1,
    int LineNumber = 0,
    SourceMutationDto? SourceMutation = null);

/// <summary>
/// What to run, by kind. A job list holds further drafts, so lists can mix kinds.
/// </summary>
[JsonPolymorphic(TypeDiscriminatorPropertyName = "kind")]
[JsonDerivedType(typeof(ExtractJobDraftDto), "Extract")]
[JsonDerivedType(typeof(SearchJobDraftDto), "Search")]
[JsonDerivedType(typeof(TrackSearchJobDraftDto), "TrackSearch")]
[JsonDerivedType(typeof(AlbumSearchJobDraftDto), "AlbumSearch")]
[JsonDerivedType(typeof(SongJobDraftDto), "Song")]
[JsonDerivedType(typeof(AlbumJobDraftDto), "Album")]
[JsonDerivedType(typeof(SongGroupsJobDraftDto), "SongGroups")]
[JsonDerivedType(typeof(AlbumGroupsJobDraftDto), "AlbumGroups")]
[JsonDerivedType(typeof(JobListJobDraftDto), "JobList")]
[JsonDerivedType(typeof(RemoteFileJobDraftDto), "RemoteFile")]
[JsonDerivedType(typeof(RemoteDirectoryJobDraftDto), "RemoteDirectory")]
public abstract record JobDraftDto
{
    public abstract DownloadSettingsPatchDto? DownloadSettings { get; init; }
    public abstract JobProvenanceDto? Provenance { get; init; }
}

/// <summary>
/// Reads jobs from a URL, a list or CSV path, or a free-text query.
/// </summary>
/// <param name="ArtifactId">An uploaded input to read in place of a path.</param>
/// <param name="InputText">
/// The contents of a CSV or list file, for a directly submitted job whose
/// source the daemon cannot read. The source is then never modified.
/// </param>
public sealed record ExtractJobDraftDto(
    string? Input = null,
    string? InputType = null,
    DownloadSettingsPatchDto? DownloadSettings = null,
    DownloadBehaviorPolicyDto? ResultDownloadBehavior = null,
    JobProvenanceDto? Provenance = null,
    string? ArtifactId = null,
    string? InputText = null) : JobDraftDto;

public sealed record SearchJobDraftDto(
    string QueryText,
    DownloadSettingsPatchDto? DownloadSettings = null,
    JobProvenanceDto? Provenance = null) : JobDraftDto;

public sealed record TrackSearchJobDraftDto(
    SongQueryDto SongQuery,
    bool IncludeFullResults = false,
    DownloadSettingsPatchDto? DownloadSettings = null,
    JobProvenanceDto? Provenance = null,
    bool GroupResults = false) : JobDraftDto;

public sealed record AlbumSearchJobDraftDto(
    AlbumQueryDto AlbumQuery,
    DownloadSettingsPatchDto? DownloadSettings = null,
    JobProvenanceDto? Provenance = null,
    bool GroupResults = false) : JobDraftDto;

public sealed record SongJobDraftDto(
    SongQueryDto SongQuery,
    DownloadBehaviorPolicyDto? DownloadBehavior = null,
    DownloadSettingsPatchDto? DownloadSettings = null,
    JobProvenanceDto? Provenance = null) : JobDraftDto;

public sealed record AlbumJobDraftDto(
    AlbumQueryDto AlbumQuery,
    DownloadBehaviorPolicyDto? DownloadBehavior = null,
    DownloadSettingsPatchDto? DownloadSettings = null,
    JobProvenanceDto? Provenance = null) : JobDraftDto;

public sealed record SongGroupsJobDraftDto(
    SongQueryDto SongQuery,
    DownloadBehaviorPolicyDto? DownloadBehavior = null,
    DownloadSettingsPatchDto? DownloadSettings = null,
    JobProvenanceDto? Provenance = null) : JobDraftDto;

public sealed record AlbumGroupsJobDraftDto(
    AlbumQueryDto AlbumQuery,
    DownloadBehaviorPolicyDto? DownloadBehavior = null,
    DownloadSettingsPatchDto? DownloadSettings = null,
    JobProvenanceDto? Provenance = null) : JobDraftDto;

public sealed record JobListJobDraftDto(
    string? Name,
    IReadOnlyList<JobDraftDto> Jobs,
    DownloadSettingsPatchDto? DownloadSettings = null,
    JobProvenanceDto? Provenance = null) : JobDraftDto;

public sealed record RemoteFileJobDraftDto(
    PeerFileTargetDto Target,
    IReadOnlyList<string>? OutputPathComponents = null,
    DownloadSettingsPatchDto? DownloadSettings = null,
    JobProvenanceDto? Provenance = null) : JobDraftDto;

public sealed record RemoteDirectoryJobDraftDto(
    string? Username = null,
    string? FolderPath = null,
    DirectoryTransferPlanDto? Plan = null,
    DownloadSettingsPatchDto? DownloadSettings = null,
    JobProvenanceDto? Provenance = null) : JobDraftDto;

/// <summary>
/// Controls automatic versus caller-selected downloads for download-capable jobs.
/// Automatic jobs continue into transfer. Manual jobs collect candidates and enter AwaitingSelection
/// until the caller resumes with a selection or completes the manual step.
/// Null per-kind values inherit Default.
/// </summary>
public sealed record DownloadBehaviorPolicyDto(
    DownloadBehavior Default = DownloadBehavior.Automatic,
    DownloadBehavior? Song = null,
    DownloadBehavior? Album = null,
    DownloadBehavior? SongGroups = null,
    DownloadBehavior? AlbumGroups = null);

/// <summary>
/// Submission-time settings layered over the daemon defaults.
/// </summary>
public sealed record SubmissionOptionsDto(
    Guid? WorkflowId = null,
    string? OutputParentDir = null,
    IReadOnlyList<string>? ProfileNames = null,
    IReadOnlyDictionary<string, bool>? ProfileContext = null,
    DownloadSettingsPatchDto? DownloadSettings = null);

/// <summary>
/// Starts a folder retrieval job for an album result folder.
/// </summary>
public sealed record RetrieveFolderRequestDto(
    AlbumFolderRefDto Folder,
    AlbumQueryDto? AlbumQuery = null);

/// <summary>
/// Files, or one folder, picked from a job's own results. Exactly one of Files
/// and Folder is set. Posted to a job's selection, it is the answer a job
/// awaiting a selection resumes with; posted to its downloads, it starts new
/// jobs in the same workflow.
/// </summary>
/// <param name="FolderSelection">Which of the folder's files to take, and how strictly to check it.</param>
/// <param name="AlbumQuery">The album the folder is taken as, when the job did not search for one.</param>
/// <param name="RequestedMode">For new downloads: take the results as music or as plain files.</param>
public sealed record JobResultSelectionDto(
    IReadOnlyList<FileCandidateRefDto>? Files = null,
    AlbumFolderRefDto? Folder = null,
    AlbumFolderDownloadSelectionDto? FolderSelection = null,
    AlbumQueryDto? AlbumQuery = null,
    SubmissionOptionsDto? Options = null,
    ExtractionMode? RequestedMode = null);

/// <summary>
/// Describes how a selected album/folder should be downloaded.
/// </summary>
public sealed record AlbumFolderDownloadSelectionDto(
    IReadOnlyList<FileCandidateRefDto>? Files = null,
    bool ExactFiles = false,
    bool SkipTrackCountVerification = false);

/// <summary>
/// Song query shape used by search, download, and song payloads.
/// </summary>
/// <param name="Artist">Expected artist name, or null when unknown.</param>
/// <param name="Title">Expected track title, or null for artist-level searches.</param>
/// <param name="Album">Optional album hint used for matching/filtering.</param>
/// <param name="Uri">Optional source URI/ID metadata, such as Spotify or YouTube identity.</param>
/// <param name="Length">Expected track length in seconds, or null when unknown.</param>
/// <param name="ArtistMaybeWrong">True when the artist came from weak metadata and should be treated as a hint rather than a strict identity.</param>
public sealed record SongQueryDto(
    string? Artist = null,
    string? Title = null,
    string? Album = null,
    string? Uri = null,
    int? Length = null,
    bool ArtistMaybeWrong = false);

/// <summary>
/// Album query shape used by album search/download jobs.
/// </summary>
/// <param name="Artist">Expected album artist, or null when unknown.</param>
/// <param name="Album">Expected album/folder name, or null for artist-level album searches.</param>
/// <param name="SearchHint">Optional track-title hint used to find albums by a song they contain.</param>
/// <param name="Uri">Optional source URI/ID metadata, such as Spotify or MusicBrainz identity.</param>
/// <param name="ArtistMaybeWrong">True when the artist came from weak metadata and should be treated as a hint rather than a strict identity.</param>
public sealed record AlbumQueryDto(
    string? Artist = null,
    string? Album = null,
    string? SearchHint = null,
    string? Uri = null,
    bool ArtistMaybeWrong = false);

/// <summary>
/// Stable identity for a file candidate within a search result.
/// </summary>
public sealed record FileCandidateRefDto(
    string Username,
    string Filename);

/// <summary>
/// Stable identity for an album folder within an album result view.
/// </summary>
public sealed record AlbumFolderRefDto(
    string Username,
    string FolderPath);

[JsonConverter(typeof(JsonStringEnumConverter<DownloadBehavior>))]
public enum DownloadBehavior
{
    Automatic,
    Manual,
}
