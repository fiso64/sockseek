using System.Text.Json.Serialization;

namespace Sockseek.Api;

public sealed record CollectionPatchDto<T>(
    IReadOnlyList<T>? Replace = null,
    IReadOnlyList<T>? Append = null);

public sealed record RegexRuleDto(
    RegexFieldsDto Match,
    RegexFieldsDto Replace);

public sealed record RegexFieldsDto(
    string Title,
    string Artist,
    string Album);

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
    ServerPrintOption? PrintOption = null,
    SoundCloudSettingsPatchDto? SoundCloud = null);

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
    bool? AlbumArtOnly = null,
    AlbumArtOption? AlbumArtOption = null,
    bool? ClearWriteIndex = null);

public sealed record IncompleteAlbumActionSettingsPatchDto(
    IncompleteAlbumActionKind? Kind = null,
    string? Path = null,
    bool? ClearPath = null,
    bool? ClearKind = null);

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
    // Omitted means inherit; true explicitly removes an inherited bound.
    bool? ClearMinBitrate = null,
    bool? ClearMaxBitrate = null,
    bool? ClearMinSampleRate = null,
    bool? ClearMaxSampleRate = null,
    bool? ClearMinBitDepth = null,
    bool? ClearMaxBitDepth = null,
    bool? ClearLengthTolerance = null,
    bool? ExcludeLocked = null);

public sealed record FolderConditionsPatchDto(
    int? MinTrackCount = null,
    int? MaxTrackCount = null,
    CollectionPatchDto<string>? RequiredTrackTitles = null,
    bool? ClearMinTrackCount = null,
    bool? ClearMaxTrackCount = null);

public sealed record SkipSettingsPatchDto(
    bool? SkipExisting = null,
    bool? SkipNotFound = null,
    CollectionPatchDto<string>? SkipMusicDirs = null,
    SkipMatch? SkipMatch = null,
    SkipCheck? SkipCheck = null);

public sealed record PreprocessSettingsPatchDto(
    bool? RemoveFt = null,
    bool? RemoveBrackets = null,
    bool? ExtractArtist = null,
    string? ParseTitleTemplate = null,
    CollectionPatchDto<RegexRuleDto>? Regex = null);

public sealed record ExtractionSettingsPatchDto(
    string? Input = null,
    ServerInputType? InputType = null,
    int? MaxTracks = null,
    int? Offset = null,
    bool? Reverse = null,
    bool? RemoveTracksFromSource = null,
    // Nullable by design: null lets the input source decide. String input and string
    // lines inside list files then use the 3.0 album default; explicit Song/Album
    // only affects ambiguous string interpretation.
    ExtractionMode? RequestedMode = null,
    bool? UpgradeToAlbum = null,
    bool? SetAlbumMinTrackCount = null,
    bool? SetAlbumMaxTrackCount = null,
    bool? ClearRequestedMode = null);

public sealed record TransferSettingsPatchDto(
    int? MaxDownloadRetries = null,
    int? UnknownErrorRetries = null,
    bool? NoIncompleteExt = null,
    int? AlbumTrackCountMaxRetries = null);

public sealed record SpotifySettingsPatchDto(
    string? ClientId = null,
    string? ClientSecret = null,
    string? Refresh = null);

public sealed record YouTubeSettingsPatchDto(
    string? ApiKey = null,
    bool? GetDeleted = null,
    bool? DeletedOnly = null);

public sealed record YtDlpSettingsPatchDto(
    bool? UseYtdlp = null,
    string? YtdlpArgument = null);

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

public sealed record BandcampSettingsPatchDto(
    string? HtmlFromFile = null);

public sealed record SoundCloudSettingsPatchDto(string? AuthToken = null);

public sealed record AppliedProfileDto(string Name, string Source);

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

public sealed record ResolveEffectiveSettingsResponseDto(
    SearchSettingsBaselineKind Baseline,
    EffectiveDownloadSettingsDto Settings,
    IReadOnlyList<AppliedProfileDto> AppliedProfiles,
    IReadOnlyDictionary<string, string> Provenance,
    bool IsProvisional = false);

public enum ServerPrintOption
{
    None = 0,
    Jobs = 1,
    Results = 2,
    Full = 4,
    Link = 8,
    Json = 16,
    Index = 32,
    IndexFailed = 64,
}

[JsonConverter(typeof(JsonStringEnumConverter<IncompleteAlbumActionKind>))]
public enum IncompleteAlbumActionKind
{
    Move,
    Delete,
    Keep,
}

/// <summary>How files in a music folder are matched against what would be downloaded.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<SkipMatch>))]
public enum SkipMatch
{
    Name = 0,
    Tag = 1,
}

/// <summary>Which conditions an existing file must meet to count as already downloaded.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<SkipCheck>))]
public enum SkipCheck
{
    Off = 0,
    Required = 1,
    Preferred = 2,
}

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

[JsonConverter(typeof(JsonStringEnumConverter<ExtractionMode>))]
public enum ExtractionMode
{
    Song = 0,
    Album = 1,
    General = 2,
}

[JsonConverter(typeof(JsonStringEnumConverter<AlbumArtOption>))]
public enum AlbumArtOption
{
    Default = 0,
    Most = 1,
    Largest = 2,
}

[JsonConverter(typeof(JsonStringEnumConverter<SearchSettingsBaselineKind>))]
public enum SearchSettingsBaselineKind
{
    Generic = 0,
    Music = 1,
}

/// <summary>A setting's value in configuration-file syntax: text, or the items of a list.</summary>
public sealed record SettingValueDto(string? Text = null, IReadOnlyList<string>? Items = null, bool Append = false);

/// <summary>
/// One daemon setting. Group is the category it is listed under and Section
/// its heading within that category. Source is where the effective value comes from:
/// default, file, stored, profile or command-line. Locked says why a stored
/// value cannot take effect: operator, command-line or configured. Secret
/// values are never returned; Source still says whether one is set.
/// </summary>
public sealed record SettingDto(
    string Name,
    string Group,
    string Section,
    string Description,
    string Type,
    IReadOnlyList<string>? Choices,
    bool RestartRequired,
    bool Secret,
    string Source,
    string? Locked,
    SettingValueDto? Value,
    SettingValueDto? Default,
    SettingValueDto? Configured,
    SettingValueDto? Stored);

/// <summary>Every daemon setting with its effective value. Policy is prefer-ui, prefer-config or disabled.</summary>
public sealed record DaemonSettingsDto(string Policy, int Revision, IReadOnlyList<SettingDto> Settings);

/// <summary>Stores a value for one setting, or removes the stored value when Unset.</summary>
public sealed record SettingChangeDto(string Name, string? Text = null, IReadOnlyList<string>? Items = null, bool Unset = false);

public sealed record DaemonSettingsUpdateDto(IReadOnlyList<SettingChangeDto> Changes);
