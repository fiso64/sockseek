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
}

/// <summary>
/// Reads jobs from a URL, a list or CSV path, or a free-text query.
/// </summary>
/// <param name="ArtifactId">An uploaded input to read in place of a path.</param>
/// <param name="InputText">
/// The contents of a CSV or list file, for a directly submitted job whose
/// source the daemon cannot read. The source is then never modified.
/// </param>
/// <param name="Input">A link, text, or the path of a CSV or list file on the daemon's machine.</param>
/// <param name="InputType">What the input is. Left out, the daemon recognizes it, except for a list file. What Spotify, YouTube, Bandcamp, SoundCloud and MusicBrainz accept, and which jobs they create, may change in any release.</param>
/// <param name="ResultDownloadBehavior">Whether the jobs that come out of the input download by themselves or wait for a selection.</param>
public sealed record ExtractJobDraftDto(
    string? Input = null,
    ServerInputType? InputType = null,
    DownloadSettingsPatchDto? DownloadSettings = null,
    DownloadBehaviorPolicyDto? ResultDownloadBehavior = null,
    string? ArtifactId = null,
    string? InputText = null) : JobDraftDto;

/// <summary>Searches for any files whose path contains the text.</summary>
/// <param name="QueryText">The text to search for.</param>
public sealed record SearchJobDraftDto(
    string QueryText,
    DownloadSettingsPatchDto? DownloadSettings = null) : JobDraftDto;

/// <summary>Searches for a song without downloading it.</summary>
/// <param name="IncludeFullResults">Also keep results that fail the required conditions.</param>
/// <param name="GroupResults">Group the results into distinct songs.</param>
public sealed record TrackSearchJobDraftDto(
    SongQueryDto SongQuery,
    bool IncludeFullResults = false,
    DownloadSettingsPatchDto? DownloadSettings = null,
    bool GroupResults = false) : JobDraftDto;

/// <summary>Searches for an album without downloading it.</summary>
/// <param name="GroupResults">Group the results into distinct albums.</param>
public sealed record AlbumSearchJobDraftDto(
    AlbumQueryDto AlbumQuery,
    DownloadSettingsPatchDto? DownloadSettings = null,
    bool GroupResults = false) : JobDraftDto;

/// <summary>Searches for a song and downloads the best result.</summary>
/// <param name="DownloadBehavior">Whether to choose a result by itself or wait for a selection.</param>
/// <param name="DownloadAgain">Download the song even if it was downloaded before. Existing files are not replaced.</param>
public sealed record SongJobDraftDto(
    SongQueryDto SongQuery,
    DownloadBehaviorPolicyDto? DownloadBehavior = null,
    DownloadSettingsPatchDto? DownloadSettings = null,
    bool DownloadAgain = false) : JobDraftDto;

/// <summary>Searches for an album and downloads the best folder.</summary>
/// <param name="DownloadBehavior">Whether to choose a folder by itself or wait for a selection.</param>
/// <param name="DownloadAgain">Download the album even if it was downloaded before. Existing files are not replaced.</param>
public sealed record AlbumJobDraftDto(
    AlbumQueryDto AlbumQuery,
    DownloadBehaviorPolicyDto? DownloadBehavior = null,
    DownloadSettingsPatchDto? DownloadSettings = null,
    bool DownloadAgain = false) : JobDraftDto;

/// <summary>Searches for an artist, album or title and downloads every distinct song found.</summary>
/// <param name="DownloadBehavior">Whether to download the songs by itself or wait for a selection.</param>
public sealed record SongGroupsJobDraftDto(
    SongQueryDto SongQuery,
    DownloadBehaviorPolicyDto? DownloadBehavior = null,
    DownloadSettingsPatchDto? DownloadSettings = null) : JobDraftDto;

/// <summary>Searches for an artist and downloads every distinct album found.</summary>
/// <param name="DownloadBehavior">Whether to download the albums by itself or wait for a selection.</param>
public sealed record AlbumGroupsJobDraftDto(
    AlbumQueryDto AlbumQuery,
    DownloadBehaviorPolicyDto? DownloadBehavior = null,
    DownloadSettingsPatchDto? DownloadSettings = null) : JobDraftDto;

/// <summary>Runs several jobs as one.</summary>
/// <param name="Name">The list's title, which also names the folder its downloads go in.</param>
/// <param name="Jobs">The jobs to run, of any kinds.</param>
public sealed record JobListJobDraftDto(
    string? Name,
    IReadOnlyList<JobDraftDto> Jobs,
    DownloadSettingsPatchDto? DownloadSettings = null) : JobDraftDto;

/// <summary>Downloads one exact file from a peer.</summary>
/// <param name="Target">The file.</param>
public sealed record RemoteFileJobDraftDto(
    PeerFileTargetDto Target,
    DownloadSettingsPatchDto? DownloadSettings = null) : JobDraftDto;

/// <summary>Downloads a folder from a peer: every file in it, or the files of a plan.</summary>
/// <param name="Username">The peer. Not with a plan.</param>
/// <param name="FolderPath">The folder's full path as the peer shares it. Not with a plan.</param>
/// <param name="Plan">The exact files to download, for a folder that was read before.</param>
public sealed record RemoteDirectoryJobDraftDto(
    string? Username = null,
    string? FolderPath = null,
    DirectoryTransferPlanDto? Plan = null,
    DownloadSettingsPatchDto? DownloadSettings = null) : JobDraftDto;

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
/// <param name="ProfileContext">
/// Values for the profile-cond variables that describe the client's run:
/// interactive, progress-json and no-progress. Variables left out are false.
/// </param>
/// <param name="WorkflowId">Groups this submission with others of one client session. They do not share their options.</param>
/// <param name="OutputParentDir">The folder downloads are placed in. A relative path is inside the daemon's download folder.</param>
/// <param name="ProfileNames">Profiles to apply, in order.</param>
/// <param name="DownloadSettings">Settings for this submission, over those of the profiles. Each job uses the ones that apply to it.</param>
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
/// <param name="Files">The files picked, by peer and full path.</param>
/// <param name="Folder">The folder picked.</param>
/// <param name="Options">For new downloads: the settings to download with.</param>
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
/// <param name="Files">Take only these files of the folder. Left out, the folder is read from the peer and all of it is taken.</param>
/// <param name="SkipTrackCountVerification">Accept the folder whatever its number of tracks.</param>
public sealed record AlbumFolderDownloadSelectionDto(
    IReadOnlyList<FileCandidateRefDto>? Files = null,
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
/// <param name="Username">The peer that shares the file.</param>
/// <param name="Filename">The file's full path as the peer shares it, with backslashes.</param>
public sealed record FileCandidateRefDto(
    string Username,
    string Filename);

/// <summary>
/// Stable identity for an album folder within an album result view.
/// </summary>
/// <param name="Username">The peer that shares the folder.</param>
/// <param name="FolderPath">The folder's full path as the peer shares it, with backslashes.</param>
public sealed record AlbumFolderRefDto(
    string Username,
    string FolderPath);

/// <summary>Automatic downloads the best result; Manual waits at AwaitingSelection for one to be picked.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<DownloadBehavior>))]
public enum DownloadBehavior
{
    Automatic,
    Manual,
}
