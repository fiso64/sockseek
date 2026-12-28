using System.Text.Json.Serialization;

namespace Sockseek.Api;

/// <summary>Changes a list: replaces it, adds to it, or both.</summary>
/// <param name="Replace">The list's new entries. An empty list clears it.</param>
/// <param name="Append">Entries to add to the list.</param>
public sealed record CollectionPatchDto<T>(
    IReadOnlyList<T>? Replace = null,
    IReadOnlyList<T>? Append = null);

/// <summary>Rewrites a song's or album's names with regular expressions before it is searched for. An empty pattern leaves that name alone.</summary>
/// <param name="Match">The pattern to look for in each name.</param>
/// <param name="Replace">What each match becomes.</param>
public sealed record RegexRuleDto(
    RegexFieldsDto Match,
    RegexFieldsDto Replace);

public sealed record RegexFieldsDto(
    string Title,
    string Artist,
    string Album);

/// <summary>Settings for one job or submission, over the daemon's own and those of the profiles that apply. A field left out keeps the value it has there. Each field is named after an option; the manual describes them by option name.</summary>
/// <param name="RunMode">How far the job goes: download, only search, or only read the input into jobs.</param>
public sealed record DownloadSettingsPatchDto(
    OutputSettingsPatchDto? Output = null,
    SearchSettingsPatchDto? Search = null,
    SkipSettingsPatchDto? Skip = null,
    PreprocessSettingsPatchDto? Preprocess = null,
    ExtractionSettingsPatchDto? Extraction = null,
    TransferSettingsPatchDto? Transfer = null,
    SpotifySettingsPatchDto? Spotify = null,
    YouTubeSettingsPatchDto? YouTube = null,
    YtDlpSettingsPatchDto? YtDlp = null,
    CsvSettingsPatchDto? Csv = null,
    BandcampSettingsPatchDto? Bandcamp = null,
    JobRunMode? RunMode = null,
    SoundCloudSettingsPatchDto? SoundCloud = null);

/// <summary>Where downloads go and what happens around them. In a request, relative paths are inside the daemon's download folder.</summary>
/// <param name="ParentDir">The folder downloads are placed in (output-dir).</param>
/// <param name="NameFormat">How downloaded files and folders are named (name-format).</param>
/// <param name="InvalidReplaceStr">What replaces characters a path cannot hold (invalid-replace-str).</param>
/// <param name="WritePlaylist">Write an m3u playlist of the downloads (write-playlist).</param>
/// <param name="WriteIndex">Keep an index of what was downloaded for an input (write-index).</param>
/// <param name="M3uFilePath">Where the playlist is written (playlist-path).</param>
/// <param name="IndexFilePath">Where the index is written (index-path). Empty for none, read or written.</param>
/// <param name="IncompleteAlbumAction">What happens to the finished files of an album that does not complete (incomplete-album-action).</param>
/// <param name="OnComplete">Commands the daemon runs when a download ends (on-complete).</param>
/// <param name="ClearWriteIndex">Let the input decide again whether to keep an index.</param>
public sealed record OutputSettingsPatchDto(
    string? ParentDir = null,
    string? NameFormat = null,
    string? InvalidReplaceStr = null,
    bool? WritePlaylist = null,
    bool? WriteIndex = null,
    string? M3uFilePath = null,
    string? IndexFilePath = null,
    IncompleteAlbumActionSettingsPatchDto? IncompleteAlbumAction = null,
    CollectionPatchDto<string>? OnComplete = null,
    bool? ClearWriteIndex = null);

/// <summary>What happens to the finished files of an album that does not complete. Without a kind, a folder downloaded from search results or a peer's shares is kept and the rest is moved.</summary>
/// <param name="Path">The folder files are moved to, when the kind is Move. Without one, a failed folder in the output folder.</param>
/// <param name="ClearPath">Go back to the usual folder.</param>
/// <param name="ClearKind">Go back to deciding by how the album was found.</param>
public sealed record IncompleteAlbumActionSettingsPatchDto(
    IncompleteAlbumActionKind? Kind = null,
    string? Path = null,
    bool? ClearPath = null,
    bool? ClearKind = null);

/// <summary>What a search asks for, which results may be downloaded, and which are preferred.</summary>
/// <param name="NecessaryCond">Conditions a file must meet.</param>
/// <param name="PreferredCond">Conditions that rank a file higher.</param>
/// <param name="NecessaryFolderCond">Conditions an album folder must meet, such as its number of tracks.</param>
/// <param name="PreferredFolderCond">Conditions that rank an album folder higher.</param>
/// <param name="SearchTimeout">How long a search goes on without a new response, in milliseconds (search-timeout).</param>
/// <param name="ResponseLimit">The most peers' responses a search takes (response-limit).</param>
/// <param name="DownrankOn">After how many failed downloads within a job a peer's files rank lower (fails-to-downrank).</param>
/// <param name="IgnoreOn">After how many failed downloads within a job a peer's files are left out (fails-to-ignore).</param>
/// <param name="FastSearch">Start downloading a song as soon as a file meets the preferred conditions (fast-search).</param>
/// <param name="FastSearchDelay">How long to wait before that, in milliseconds (fast-search-delay).</param>
/// <param name="FastSearchMinUpSpeed">The upload speed a peer needs for that, in MiB/s (fast-search-min-up-speed).</param>
/// <param name="NoRemoveSpecialChars">Send special characters in search terms as they are (no-remove-special-chars).</param>
/// <param name="RemoveSingleCharSearchTerms">Leave single characters out of the search terms.</param>
/// <param name="NoBrowseFolder">Download the files of an album folder that the search found, without reading the whole folder from the peer. Track counts and strict album quality are then checked against those files alone (no-browse-folder).</param>
/// <param name="Relax">Match less strictly in group searches (relax-filtering).</param>
/// <param name="StrictAlbumQuality">Every audio file of an album folder must meet the required quality conditions (strict-album-quality).</param>
/// <param name="PreferCommonTrackCount">Prefer album folders that hold the number of tracks most of them have (pref-common-track-count).</param>
/// <param name="ArtistMaybeWrong">Also search without the artist's name (artist-maybe-wrong).</param>
/// <param name="GroupResults">Group results into distinct songs or albums (group).</param>
/// <param name="MinGroupShares">How many peers must share a song or album for a group download to take it (min-group-shares).</param>
/// <param name="GroupLengthTol">How many seconds two tracks may differ and still count as the same one (group-length-tol).</param>
/// <param name="FallbackLevel">How far to go in trying other searches when nothing is found, from 0 to 4 (fallback-level).</param>
/// <param name="MaxFallbackAttempts">The most such searches (max-fallback-attempts).</param>
/// <param name="MaxStaleTime">How long a download may go without progress before it is given up, in milliseconds (max-stale-time).</param>
/// <param name="ClearMinGroupShares">Go back to the usual number of peers.</param>
public sealed record SearchSettingsPatchDto(
    FileConditionsPatchDto? NecessaryCond = null,
    FileConditionsPatchDto? PreferredCond = null,
    FolderConditionsPatchDto? NecessaryFolderCond = null,
    FolderConditionsPatchDto? PreferredFolderCond = null,
    int? SearchTimeout = null,
    int? ResponseLimit = null,
    int? DownrankOn = null,
    int? IgnoreOn = null,
    bool? FastSearch = null,
    int? FastSearchDelay = null,
    double? FastSearchMinUpSpeed = null,
    bool? NoRemoveSpecialChars = null,
    bool? RemoveSingleCharSearchTerms = null,
    bool? NoBrowseFolder = null,
    bool? Relax = null,
    bool? StrictAlbumQuality = null,
    bool? PreferCommonTrackCount = null,
    bool? ArtistMaybeWrong = null,
    bool? GroupResults = null,
    int? MinGroupShares = null,
    int? GroupLengthTol = null,
    int? FallbackLevel = null,
    int? MaxFallbackAttempts = null,
    int? MaxStaleTime = null,
    bool? ClearMinGroupShares = null)
{
    /// <summary>Settings that can be reapplied to results already collected.</summary>
    public SearchSettingsPatchDto ForResultRefinement() => new(
        NecessaryCond: NecessaryCond, PreferredCond: PreferredCond,
        NecessaryFolderCond: NecessaryFolderCond, PreferredFolderCond: PreferredFolderCond,
        StrictAlbumQuality: StrictAlbumQuality, PreferCommonTrackCount: PreferCommonTrackCount,
        MinGroupShares: MinGroupShares,
        ClearMinGroupShares: ClearMinGroupShares, GroupLengthTol: GroupLengthTol);
}

/// <summary>Conditions on a file: required ones filter results, preferred ones rank them. A clear… field set to true removes a limit that the daemon or a profile sets, which leaving the limit out does not.</summary>
/// <param name="LengthTolerance">How many seconds shorter or longer a file may be than the song, or than the minimum and maximum if set. -1 turns this off (length-tol).</param>
/// <param name="MinLength">In seconds, for songs only (min-length).</param>
/// <param name="MaxLength">In seconds, for songs only (max-length).</param>
/// <param name="MinBitrate">In kbit/s (min-bitrate).</param>
/// <param name="MaxBitrate">In kbit/s (max-bitrate).</param>
/// <param name="MinSampleRate">In Hz (min-samplerate).</param>
/// <param name="MaxSampleRate">In Hz (max-samplerate).</param>
/// <param name="MinBitDepth">In bits (min-bitdepth).</param>
/// <param name="MaxBitDepth">In bits (max-bitdepth).</param>
/// <param name="StrictTitle">The file name contains the song's title (strict-title).</param>
/// <param name="StrictArtist">The path contains the artist (strict-artist).</param>
/// <param name="StrictAlbum">The folder path contains the album (strict-album).</param>
/// <param name="Formats">File extensions without the dot, such as flac (format).</param>
/// <param name="BannedUsers">Peers to leave out, or to rank lower as a preference (banned-users).</param>
/// <param name="AllowedUsers">Peers to take files from, or to prefer (allowed-users).</param>
/// <param name="AcceptNoLength">Files of unknown length pass the length tolerance, minimum and maximum (accept-no-length).</param>
/// <param name="AcceptMissingProps">Files that do not report a bitrate, sample rate or bit depth pass the conditions on it (the opposite of strict-conditions).</param>
/// <param name="ExcludeLocked">Leave out files the peer has locked (exclude-locked).</param>
public sealed record FileConditionsPatchDto(
    int? LengthTolerance = null,
    int? MinBitrate = null,
    int? MaxBitrate = null,
    int? MinSampleRate = null,
    int? MaxSampleRate = null,
    int? MinBitDepth = null,
    int? MaxBitDepth = null,
    bool? StrictTitle = null,
    bool? StrictArtist = null,
    bool? StrictAlbum = null,
    CollectionPatchDto<string>? Formats = null,
    CollectionPatchDto<string>? BannedUsers = null,
    CollectionPatchDto<string>? AllowedUsers = null,
    bool? AcceptNoLength = null,
    bool? AcceptMissingProps = null,
    bool? ClearMinBitrate = null,
    bool? ClearMaxBitrate = null,
    bool? ClearMinSampleRate = null,
    bool? ClearMaxSampleRate = null,
    bool? ClearMinBitDepth = null,
    bool? ClearMaxBitDepth = null,
    bool? ClearLengthTolerance = null,
    bool? ExcludeLocked = null,
    int? MinLength = null,
    int? MaxLength = null,
    bool? ClearMinLength = null,
    bool? ClearMaxLength = null);

/// <summary>Conditions on an album folder.</summary>
/// <param name="MinTrackCount">The fewest tracks the folder holds (min-album-track-count).</param>
/// <param name="MaxTrackCount">The most tracks the folder holds (max-album-track-count).</param>
/// <param name="RequiredTrackTitles">Track titles the folder must hold.</param>
/// <param name="ClearMinTrackCount">Remove a minimum that the daemon or a profile sets.</param>
/// <param name="ClearMaxTrackCount">Remove a maximum that the daemon or a profile sets.</param>
public sealed record FolderConditionsPatchDto(
    int? MinTrackCount = null,
    int? MaxTrackCount = null,
    CollectionPatchDto<string>? RequiredTrackTitles = null,
    bool? ClearMinTrackCount = null,
    bool? ClearMaxTrackCount = null);

/// <summary>Whether something that was already downloaded is skipped.</summary>
/// <param name="SkipExisting">Skip what was already downloaded (skip-existing).</param>
/// <param name="SkipNotFound">Skip songs an earlier run did not find (skip-not-found).</param>
/// <param name="SkipCheck">Which conditions an existing file must meet (skip-check).</param>
public sealed record SkipSettingsPatchDto(
    bool? SkipExisting = null,
    bool? SkipNotFound = null,
    SkipCheck? SkipCheck = null);

/// <summary>Changes to titles and artists before they are searched for.</summary>
/// <param name="RemoveFt">Remove "feat." and what follows it (remove-ft).</param>
/// <param name="RemoveBrackets">Remove text in square brackets from titles (remove-brackets).</param>
/// <param name="ExtractArtist">Split a title such as "Artist - Title" (extract-artist).</param>
/// <param name="ParseTitleTemplate">Read fields out of the title, such as "{artist} - {title}" (parse-title).</param>
/// <param name="Regex">Regular expressions to apply (regex).</param>
public sealed record PreprocessSettingsPatchDto(
    bool? RemoveFt = null,
    bool? RemoveBrackets = null,
    bool? ExtractArtist = null,
    string? ParseTitleTemplate = null,
    CollectionPatchDto<RegexRuleDto>? Regex = null);

/// <summary>How an Extract job reads its input. The job's own input and inputType say what it reads.</summary>
/// <param name="Input">For profiles, which may name an input; a request uses the job's input.</param>
/// <param name="InputType">For profiles; a request uses the job's inputType.</param>
/// <param name="MaxTracks">The most items to read (number).</param>
/// <param name="Offset">How many items to skip (offset).</param>
/// <param name="Reverse">Read the items from last to first (reverse).</param>
/// <param name="RemoveTracksFromSource">Remove downloaded songs from the source playlist or CSV file (remove-from-source).</param>
/// <param name="RequestedMode">Read plain text as a song, an album or a file search. Left out, the input decides; plain text is then an album.</param>
/// <param name="UpgradeToAlbum">Download the albums of the songs in a playlist or CSV file (upgrade-to-album).</param>
/// <param name="SetAlbumMinTrackCount">Use the track count a source reports as the minimum (extract-min-tracks).</param>
/// <param name="SetAlbumMaxTrackCount">Use the track count a source reports as the maximum (extract-max-tracks).</param>
/// <param name="ClearRequestedMode">Let the input decide again.</param>
/// <param name="Appearances">For an artist, what to download of their songs that are on other artists' releases only (appearances, song-appearances).</param>
/// <param name="ReleaseTypes">Which releases of an artist to download (release-types). Left out, albums, EPs and singles.</param>
public sealed record ExtractionSettingsPatchDto(
    string? Input = null,
    ServerInputType? InputType = null,
    int? MaxTracks = null,
    int? Offset = null,
    bool? Reverse = null,
    bool? RemoveTracksFromSource = null,
    ExtractionMode? RequestedMode = null,
    bool? UpgradeToAlbum = null,
    bool? SetAlbumMinTrackCount = null,
    bool? SetAlbumMaxTrackCount = null,
    bool? ClearRequestedMode = null,
    ArtistAppearances? Appearances = null,
    CollectionPatchDto<ArtistReleaseType>? ReleaseTypes = null);

/// <summary>How often downloads are tried.</summary>
/// <param name="MaxDownloadRetries">The most files or folders to try for one song or album (max-retries).</param>
/// <param name="UnknownErrorRetries">How often to retry a download that fails for a passing reason (unknown-error-retries).</param>
/// <param name="NoIncompleteExt">Download straight to the final file name (no-incomplete-ext).</param>
/// <param name="AlbumTrackCountMaxRetries">How many folders to try when a chosen one has the wrong number of tracks (album-track-count-max-retries).</param>
public sealed record TransferSettingsPatchDto(
    int? MaxDownloadRetries = null,
    int? UnknownErrorRetries = null,
    bool? NoIncompleteExt = null,
    int? AlbumTrackCountMaxRetries = null);

/// <summary>The Spotify account to read playlists with.</summary>
/// <param name="ClientId">spotify-id.</param>
/// <param name="ClientSecret">spotify-secret. Never returned.</param>
/// <param name="Refresh">spotify-refresh. Never returned.</param>
public sealed record SpotifySettingsPatchDto(
    string? ClientId = null,
    string? ClientSecret = null,
    string? Refresh = null);

/// <summary>How YouTube playlists are read.</summary>
/// <param name="ApiKey">youtube-key. Never returned.</param>
/// <param name="GetDeleted">Look up the titles of deleted videos (get-deleted).</param>
/// <param name="DeletedOnly">Download only deleted videos' songs (deleted-only).</param>
public sealed record YouTubeSettingsPatchDto(
    string? ApiKey = null,
    bool? GetDeleted = null,
    bool? DeletedOnly = null);

/// <summary>The yt-dlp fallback for songs that Soulseek does not have.</summary>
/// <param name="UseYtdlp">Use it (yt-dlp-fallback).</param>
/// <param name="YtdlpArgument">The arguments yt-dlp is run with (yt-dlp-argument).</param>
public sealed record YtDlpSettingsPatchDto(
    bool? UseYtdlp = null,
    string? YtdlpArgument = null);

/// <summary>Which columns of a CSV file hold what. Common names are recognized without this.</summary>
/// <param name="ArtistCol">artist-col.</param>
/// <param name="AlbumCol">album-col.</param>
/// <param name="TitleCol">title-col.</param>
/// <param name="YtIdCol">yt-id-col.</param>
/// <param name="DescCol">yt-desc-col.</param>
/// <param name="TrackCountCol">album-track-count-col.</param>
/// <param name="LengthCol">length-col.</param>
/// <param name="TimeUnit">How lengths are written, such as h:m:s (time-format).</param>
/// <param name="YtParse">Read artists and titles out of YouTube video titles (yt-parse).</param>
public sealed record CsvSettingsPatchDto(
    string? ArtistCol = null,
    string? AlbumCol = null,
    string? TitleCol = null,
    string? YtIdCol = null,
    string? DescCol = null,
    string? TrackCountCol = null,
    string? LengthCol = null,
    string? TimeUnit = null,
    bool? YtParse = null);

/// <summary>How Bandcamp pages are read.</summary>
/// <param name="HtmlFromFile">A saved page on the daemon's machine to read instead (from-html).</param>
public sealed record BandcampSettingsPatchDto(
    string? HtmlFromFile = null);

/// <summary>How SoundCloud is read.</summary>
/// <param name="AuthToken">soundcloud-token. Never returned.</param>
public sealed record SoundCloudSettingsPatchDto(string? AuthToken = null);

/// <summary>A profile that applied to a job.</summary>
public sealed record AppliedProfileDto(string Name, ProfileSource Source);

/// <summary>Why a profile applies to a job.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<ProfileSource>))]
public enum ProfileSource
{
    /// <summary>The configuration's default profile.</summary>
    Default,
    /// <summary>Its condition matched the job.</summary>
    Automatic,
    /// <summary>Its condition matched the list or album the job came from.</summary>
    Inherited,
    /// <summary>Named when the daemon was started.</summary>
    Startup,
    /// <summary>Named in the request.</summary>
    Selected,
}

/// <summary>
/// A fully materialized, UI-safe settings document. Section types are shared
/// with request patches, but every non-redacted scalar and collection is
/// populated here; null credential/command fields are deliberate redactions.
/// </summary>
public sealed record EffectiveDownloadSettingsDto(
    DownloadSettingsPatchDto Values,
    int OnCompleteCommandCount,
    int RegexRuleCount,
    bool SpotifyClientIdConfigured,
    bool SpotifyClientSecretConfigured,
    bool SpotifyRefreshConfigured,
    bool YouTubeApiKeyConfigured,
    bool YtDlpArgumentConfigured,
    bool BandcampHtmlFileConfigured,
    bool SoundCloudTokenConfigured = false);

/// <summary>The settings a job would run with, after the daemon's own, profiles and the request.</summary>
/// <param name="AppliedProfiles">The profiles that applied, in order.</param>
/// <param name="Provenance">Where each value came from, by setting.</param>
/// <param name="IsProvisional">The input has not been read yet, so its jobs may match other profiles.</param>
public sealed record ResolveEffectiveSettingsResponseDto(
    SearchSettingsBaselineKind Baseline,
    EffectiveDownloadSettingsDto Settings,
    IReadOnlyList<AppliedProfileDto> AppliedProfiles,
    IReadOnlyDictionary<string, string> Provenance,
    bool IsProvisional = false);

/// <summary>How far a job goes with what it finds.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<JobRunMode>))]
public enum JobRunMode
{
    /// <summary>Search and download.</summary>
    Download,
    /// <summary>Read the input into jobs without searching.</summary>
    PlanOnly,
    /// <summary>Search and keep the results without downloading.</summary>
    SearchOnly,
}

/// <summary>What happens to the finished files of an album that does not complete.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<IncompleteAlbumActionKind>))]
public enum IncompleteAlbumActionKind
{
    Move,
    Delete,
    Keep,
}

/// <summary>Which conditions an existing file must meet to count as already downloaded.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<SkipCheck>))]
public enum SkipCheck
{
    Off = 0,
    Required = 1,
    Preferred = 2,
}

/// <summary>What an input is. None lets the daemon recognize it.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<ServerInputType>))]
public enum ServerInputType
{
    CSV = 0,
    YouTube = 1,
    Spotify = 2,
    Bandcamp = 3,
    String = 4,
    List = 5,
    SoulseekLink = 6,
    MusicBrainz = 7,
    SoundCloud = 8,
    None = -1,
}

/// <summary>What plain text names: a song, an album, or General for any files whose path contains it.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<ExtractionMode>))]
public enum ExtractionMode
{
    Song = 0,
    Album = 1,
    General = 2,
}

/// <summary>
/// Types of an artist's releases. Albums, Eps, Singles and Other are formats; Remixes, Live, Compilations,
/// Demos and Other are kinds. A release counts when its format and every kind it is of are chosen. Other is
/// what no other type names, such as DJ mixes, interviews and broadcasts. All is every type.
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter<ArtistReleaseType>))]
public enum ArtistReleaseType
{
    Albums = 0,
    Eps = 1,
    Singles = 2,
    Remixes = 3,
    Live = 4,
    Compilations = 5,
    Demos = 6,
    Other = 7,
    All = 8,
}

/// <summary>
/// What to download of an artist's songs that are on other artists' releases only: nothing,
/// the whole releases, or just the songs.
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter<ArtistAppearances>))]
public enum ArtistAppearances
{
    None = 0,
    Releases = 1,
    Songs = 2,
}

/// <summary>The defaults a job starts from: Music for songs and albums, Generic for any files.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<SearchSettingsBaselineKind>))]
public enum SearchSettingsBaselineKind
{
    Generic = 0,
    Music = 1,
}

/// <summary>A setting's value in configuration-file syntax: text, or the items of a list.</summary>
public sealed record SettingValueDto(string? Text = null, IReadOnlyList<string>? Items = null, bool Append = false);

/// <summary>One daemon setting.</summary>
/// <param name="Group">The category the setting is listed under.</param>
/// <param name="Section">Its heading within that category.</param>
/// <param name="Choices">The values it takes, when they are fixed.</param>
/// <param name="RestartRequired">A change takes effect when the daemon restarts.</param>
/// <param name="Secret">The value is never returned; source still says whether one is set.</param>
/// <param name="Source">Where the effective value comes from.</param>
/// <param name="Locked">Why a stored value cannot take effect, if it cannot.</param>
/// <param name="Value">The effective value.</param>
/// <param name="Configured">The value from the configuration file or a profile.</param>
/// <param name="Stored">The value set in the web UI, over the API or with sockseek settings.</param>
public sealed record SettingDto(
    string Name,
    string Group,
    string Section,
    string Description,
    SettingType Type,
    IReadOnlyList<string>? Choices,
    bool RestartRequired,
    bool Secret,
    SettingSource Source,
    SettingLock? Locked,
    SettingValueDto? Value,
    SettingValueDto? Default,
    SettingValueDto? Configured,
    SettingValueDto? Stored);

/// <summary>Every daemon setting with its effective value.</summary>
public sealed record DaemonSettingsDto(SettingsPolicy Policy, int Revision, IReadOnlyList<SettingDto> Settings);

/// <summary>Stores a value for one setting, or removes the stored value when Unset.</summary>
public sealed record SettingChangeDto(string Name, string? Text = null, IReadOnlyList<string>? Items = null, bool Unset = false);

public sealed record DaemonSettingsUpdateDto(IReadOnlyList<SettingChangeDto> Changes);

[JsonConverter(typeof(JsonStringEnumConverter<SettingType>))]
public enum SettingType { String, Int, Number, Bool, List }

/// <summary>What set a setting's current value.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<SettingSource>))]
public enum SettingSource
{
    /// <summary>Nothing: this is the built-in value.</summary>
    Default,
    /// <summary>The configuration file.</summary>
    File,
    /// <summary>A change made in the web UI, over the API or with sockseek settings.</summary>
    Stored,
    /// <summary>A named profile the daemon was started with.</summary>
    Profile,
    CommandLine,
}

/// <summary>Why a setting cannot be changed over the API.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<SettingLock>))]
public enum SettingLock
{
    /// <summary>Only the configuration file or the command line can set it.</summary>
    Operator,
    /// <summary>The daemon's command line sets it.</summary>
    CommandLine,
    /// <summary>The configuration file or a profile sets it and takes precedence.</summary>
    Configured,
}

/// <summary>How stored settings and the configuration file combine.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<SettingsPolicy>))]
public enum SettingsPolicy
{
    /// <summary>A stored setting replaces the configured one.</summary>
    PreferUi,
    /// <summary>A stored setting applies only where the configuration file sets nothing.</summary>
    PreferConfig,
    /// <summary>Stored settings are ignored and cannot be read or changed remotely.</summary>
    Disabled,
}
