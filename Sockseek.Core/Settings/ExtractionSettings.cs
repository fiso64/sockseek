using Sockseek.Api;
using System.ComponentModel.DataAnnotations;
using System.Text.Json.Serialization;
using Sockseek.Core.Extractors;
using Sockseek.Core.Models;

namespace Sockseek.Core.Settings;

/// Controls what is extracted and how.
public class ExtractionSettings
{
    [SettingOption("-i", "--input", AllowMultiple = false, PerInvocation = true)]
    public string? Input { get; set; }

    [SettingOption("--it", "--input-type", Parser = nameof(ParseInputType), PerInvocation = true)]
    public InputType InputType { get; set; } = InputType.None;

    private static InputType ParseInputType(string value, string flag)
        => InputTypes.TryParse(value, out var parsed)
            ? parsed : throw new ArgumentException($"Input error: Invalid input type '{value}'");

    [SettingOption("-n", "--number", PerInvocation = true)]
    [Range(1, int.MaxValue)]
    public int MaxTracks { get; set; } = int.MaxValue;

    [SettingOption("--offset", PerInvocation = true)]
    [Range(0, int.MaxValue)]
    public int Offset { get; set; }

    [SettingOption("-r", "--reverse", PerInvocation = true)]
    public bool Reverse { get; set; }

    [SettingOption("--rfp", "--rfs", "--remove-from-playlist", "--remove-from-source")]
    public bool RemoveTracksFromSource { get; set; }

    // Null means the input source decides. Ambiguous string/list inputs default to album mode,
    // while concrete sources such as CSV, Spotify, YouTube, and Soulseek links keep their own shape.
    [SettingOption("-a", "--album", Parser = nameof(ParseAlbumMode), ValueKind = OptionValueKind.Boolean, PerInvocation = true)]
    [SettingOption("-s", "--song", Parser = nameof(ParseSongMode), ValueKind = OptionValueKind.Boolean, PerInvocation = true)]
    public ExtractionMode? RequestedMode { get; set; }

    private static ExtractionMode ParseAlbumMode(string value, string flag)
        => (bool)SettingParser.Parse(value, typeof(bool), flag)! ? ExtractionMode.Album : ExtractionMode.Song;

    private static ExtractionMode ParseSongMode(string value, string flag)
        => (bool)SettingParser.Parse(value, typeof(bool), flag)! ? ExtractionMode.Song : ExtractionMode.Album;

    // When true, song-shaped extractor results are converted into album jobs where possible.
    // This is deliberately separate from RequestedMode: --album controls ambiguous string
    // interpretation, while --upgrade-to-album opts into source-result conversion.
    [SettingOption("--uta", "--upgrade-to-album", PerInvocation = true)]
    public bool UpgradeToAlbum { get; set; }

    /// For an artist: what to get of their songs that are on none of their own releases.
    [SettingOption("--appearances", Parser = nameof(ParseAppearances), ValueKind = OptionValueKind.Boolean, PerInvocation = true)]
    [SettingOption("--song-appearances", Parser = nameof(ParseSongAppearances), ValueKind = OptionValueKind.Boolean, PerInvocation = true)]
    public ArtistAppearances Appearances { get; set; }

    private static ArtistAppearances ParseAppearances(string value, string flag)
        => (bool)SettingParser.Parse(value, typeof(bool), flag)! ? ArtistAppearances.Releases : ArtistAppearances.None;

    private static ArtistAppearances ParseSongAppearances(string value, string flag)
        => (bool)SettingParser.Parse(value, typeof(bool), flag)! ? ArtistAppearances.Songs : ArtistAppearances.None;

    /// For an artist: which of the releases to get.
    [SettingOption("--release-types", ListSyntax = OptionListSyntax.PlainCommaSeparated, Parser = nameof(ParseReleaseType), PerInvocation = true)]
    public List<ArtistReleaseType> ReleaseTypes { get; set; } = [ArtistReleaseType.Albums, ArtistReleaseType.Eps, ArtistReleaseType.Singles];

    private static ArtistReleaseType ParseReleaseType(string value, string flag)
        => Enum.GetValues<ArtistReleaseType>().Cast<ArtistReleaseType?>().FirstOrDefault(type => type.ToString()!.Equals(value.Trim(), StringComparison.OrdinalIgnoreCase))
            ?? throw new ArgumentException($"Input error: Option '{flag}' does not know '{value}'. The types are {string.Join(", ", Enum.GetNames<ArtistReleaseType>()).ToLowerInvariant()}.");

    [SettingOption("--extract-min-tracks")]
    public bool SetAlbumMinTrackCount { get; set; } = true;

    [SettingOption("--extract-max-tracks")]
    public bool SetAlbumMaxTrackCount { get; set; } = true;

    /// Folder track-count bounds from an album track count reported by the source.
    public FolderConditionPatch AlbumTrackCountCondition(int? trackCount) => new()
    {
        MinTrackCount = SetAlbumMinTrackCount ? trackCount : null,
        MaxTrackCount = SetAlbumMaxTrackCount ? trackCount : null,
    };
}

/// Controls Bandcamp extraction behaviour.
public class BandcampSettings
{
    /// When set, read the page HTML from this local file instead of fetching it from the URL.
    [SettingOption("--from-html", PerInvocation = true)]
    public string? HtmlFromFile { get; set; }
}

public class CsvSettings
{
    [SettingOption("--ac", "--artist-col", PerInvocation = true)]
    public string ArtistCol { get; set; } = "";

    [SettingOption("--alc", "--album-col", PerInvocation = true)]
    public string AlbumCol { get; set; } = "";

    [SettingOption("--tc", "--track-col", "--title-col", PerInvocation = true)]
    public string TitleCol { get; set; } = "";

    [SettingOption("--yic", "--yt-id-col", PerInvocation = true)]
    public string YtIdCol { get; set; } = "";

    [SettingOption("--ydc", "--yt-desc-col", PerInvocation = true)]
    public string DescCol { get; set; } = "";

    [SettingOption("--atcc", "--album-track-count-col", PerInvocation = true)]
    public string TrackCountCol { get; set; } = "";

    [SettingOption("--lc", "--length-col", PerInvocation = true)]
    public string LengthCol { get; set; } = "";

    [SettingOption("--tf", "--time-format", PerInvocation = true)]
    [SettingValidation(typeof(CsvExtractor), nameof(CsvExtractor.ValidateTimeFormat))]
    public string TimeUnit { get; set; } = CsvExtractor.AutoTimeFormat;

    [SettingOption("--yp", "--yt-parse", PerInvocation = true)]
    public bool YtParse { get; set; }
}

/// Controls SoundCloud extraction behaviour.
public class SoundCloudSettings
{
    /// OAuth token sent to the SoundCloud api-v2 endpoints.
    [SettingOption("--soundcloud-token", Secret = true)]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWriting)]
    public string? AuthToken { get; set; }
}

public class SpotifySettings
{
    [SettingOption("--si", "--spotify-id")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWriting)]
    public string? ClientId { get; set; }

    [SettingOption("--ss", "--spotify-secret", Secret = true)]
    [SettingOption("--spotify-secret-file", CredentialFile = true)]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWriting)]
    public string? ClientSecret { get; set; }

    [SettingOption("--str", "--spotify-refresh", Secret = true)]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWriting)]
    public string? Refresh { get; set; }
}

/// Controls YouTube playlist/video extraction.
public class YouTubeSettings
{
    [SettingOption("--yk", "--youtube-key", Secret = true)]
    [SettingOption("--youtube-key-file", CredentialFile = true)]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWriting)]
    public string? ApiKey { get; set; }

    /// When true, also fetch deleted tracks from an archive service.
    [SettingOption("--gd", "--get-deleted")]
    public bool GetDeleted { get; set; }

    /// When true, only return deleted tracks (skip live ones).
    [SettingOption("--do", "--deleted-only", PerInvocation = true)]
    public bool DeletedOnly { get; set; }
}
