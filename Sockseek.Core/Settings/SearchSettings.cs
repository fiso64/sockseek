using System.ComponentModel.DataAnnotations;
using Sockseek.Core.Services;
using Sockseek.Core.Models;

namespace Sockseek.Core.Settings;

/// Controls how files are searched for and ranked.
public class SearchSettings
{
    public const int DefaultMinShares = 2;

    // No tolerance and -1 both disable the length check.
    private static string FormatLengthTolerance(int? tolerance)
        => (tolerance ?? -1).ToString(System.Globalization.CultureInfo.InvariantCulture);

    // ── Conditions ────────────────────────────────────────────────────────────

    [SettingOption("--af", "--format", Member = "Formats", ListSyntax = OptionListSyntax.PlainCommaSeparated, Parser = nameof(ParseFormat))]
    [SettingOption("--lt", "--tolerance", "--length-tolerance", "--length-tol", Member = "LengthTolerance", Formatter = nameof(FormatLengthTolerance))]
    [SettingOption("--mbr", "--min-bitrate", Member = "MinBitrate")]
    [SettingOption("--Mbr", "--max-bitrate", Member = "MaxBitrate")]
    [SettingOption("--msr", "--min-samplerate", Member = "MinSampleRate")]
    [SettingOption("--Msr", "--max-samplerate", Member = "MaxSampleRate")]
    [SettingOption("--mbd", "--min-bitdepth", Member = "MinBitDepth")]
    [SettingOption("--Mbd", "--max-bitdepth", Member = "MaxBitDepth")]
    [SettingOption("--stt", "--strict-title", Member = "StrictTitle")]
    [SettingOption("--sar", "--strict-artist", Member = "StrictArtist")]
    [SettingOption("--sal", "--strict-album", Member = "StrictAlbum")]
    [SettingOption("--anl", "--accept-no-length", Member = "AcceptNoLength")]
    [SettingOption("--bu", "--banned-users", Member = "BannedUsers", ListSyntax = OptionListSyntax.CommaSeparated)]
    [SettingOption("--au", "--allowed-users", Member = "AllowedUsers", ListSyntax = OptionListSyntax.CommaSeparated)]
    [SettingOption("--exclude-locked", Member = "ExcludeLocked")]
    public FileConditions NecessaryCond { get; set; } = new()
    {
        Formats = [.. SearchDefaults.Formats],
    };

    [SettingOption("--paf", "--pf", "--pref-format", Member = "Formats", ListSyntax = OptionListSyntax.PlainCommaSeparated, Parser = nameof(ParseFormat))]
    [SettingOption("--plt", "--pref-tolerance", "--pref-length-tolerance", "--pref-length-tol", Member = "LengthTolerance", Formatter = nameof(FormatLengthTolerance))]
    [SettingOption("--pmbr", "--pref-min-bitrate", Member = "MinBitrate")]
    [SettingOption("--pMbr", "--pref-max-bitrate", Member = "MaxBitrate")]
    [SettingOption("--pmsr", "--pref-min-samplerate", Member = "MinSampleRate")]
    [SettingOption("--pMsr", "--pref-max-samplerate", Member = "MaxSampleRate")]
    [SettingOption("--pmbd", "--pref-min-bitdepth", Member = "MinBitDepth")]
    [SettingOption("--pMbd", "--pref-max-bitdepth", Member = "MaxBitDepth")]
    [SettingOption("--pst", "--pstt", "--pref-strict-title", Member = "StrictTitle")]
    // When string ranking is active, artist-in-path matching still acts as a late
    // tie-breaker with this option off, after quality preferences, free slots and
    // coarse upload speed. Enabling it promotes artist matching ahead of those
    // factors and requires it for a result to count as preferred.
    [SettingOption("--psar", "--pref-strict-artist", Member = "StrictArtist")]
    [SettingOption("--psal", "--pref-strict-album", Member = "StrictAlbum")]
    [SettingOption("--panl", "--pref-accept-no-length", Member = "AcceptNoLength")]
    [SettingOption("--pbu", "--pref-banned-users", Member = "BannedUsers", ListSyntax = OptionListSyntax.CommaSeparated)]
    [SettingOption("--pau", "--pref-allowed-users", Member = "AllowedUsers", ListSyntax = OptionListSyntax.CommaSeparated)]
    [SettingOption("--pref-exclude-locked", Member = "ExcludeLocked")]
    public FileConditions PreferredCond { get; set; } = new()
    {
        ExcludeLocked     = true,
        LengthTolerance  = 3,
        StrictTitle      = true,
        StrictAlbum      = true,
        // TODO: Revisit pref-strict-artist's default and priority in ResultSorter.
        // Searches send artist + title/album; most peers require all whitespace-separated
        // terms somewhere in the path. Strict artist adds word contiguity/order with
        // space/symbol normalization, not performer detection; any semicolon-delimited artist suffices.
        // Already a late tie-breaker; enabling promotes strict/fuzzy matches above duration,
        // format, quality, slots/speed, and affects fast-search preferred-condition checks.
        // Usually neutral for standard paths; helps reject scattered-word matches, especially
        // in broad fallbacks. But "Johann Sebastian Bach" beats "Bach, Johann Sebastian"
        // regardless of duration/quality, and "Tribute to David Bowie" also matches Bowie.
        // Uploader/channel names can favor video rips; ArtistMaybeWrong does not suppress it.
        // Should contiguity outrank duration/quality, or remain a late tie-breaker?
    };

    [SettingOption("--matc", "--min-album-track-count", Member = "MinTrackCount")]
    [SettingOption("--Matc", "--max-album-track-count", Member = "MaxTrackCount")]
    public FolderConditions NecessaryFolderCond { get; set; } = new();
    public FolderConditions PreferredFolderCond { get; set; } = new();

    private static string ParseFormat(string value, string flag)
        => value.Trim().TrimStart('.').ToLowerInvariant();

    [SettingOption("--atc", "--album-track-count", Shorthand = true)]
    private static void ConfigureAlbumTrackCount(SettingWriter changes, string value)
    {
        if (value == "-1")
        {
            changes.Set("NecessaryFolderCond.MinTrackCount", null);
            changes.Set("NecessaryFolderCond.MaxTrackCount", null);
        }
        else if (value.EndsWith('-'))
            changes.Set("NecessaryFolderCond.MaxTrackCount", SettingParser.Integer(value[..^1], changes.Flag));
        else if (value.EndsWith('+'))
            changes.Set("NecessaryFolderCond.MinTrackCount", SettingParser.Integer(value[..^1], changes.Flag));
        else
        {
            int count = SettingParser.Integer(value, changes.Flag);
            changes.Set("NecessaryFolderCond.MinTrackCount", count);
            changes.Set("NecessaryFolderCond.MaxTrackCount", count);
        }
    }

    [SettingOption("--sc", "--strict", "--strict-conditions")]
    private static void ConfigureStrictConditions(SettingWriter changes, bool value)
    {
        changes.Set("NecessaryCond.AcceptMissingProps", !value);
        changes.Set("PreferredCond.AcceptMissingProps", !value);
    }

    [SettingOption("--conditions", "--cond", Shorthand = true)]
    private static void ConfigureConditions(SettingWriter changes, string value)
    {
        ConfigureConditions(changes, value, preferred: false);
    }

    [SettingOption("--pc", "--preferred-conditions", "--pref", Shorthand = true)]
    private static void ConfigurePreferredConditions(SettingWriter changes, string value)
    {
        ConfigureConditions(changes, value, preferred: true);
    }

    private static void ConfigureConditions(SettingWriter changes, string value, bool preferred)
    {
        var folder = new FolderConditionPatch();
        var file = ConditionParser.ParseFileConditions(value, folder);
        changes.Merge(preferred ? nameof(PreferredCond) : nameof(NecessaryCond), file);
        string path = preferred ? nameof(PreferredFolderCond) : nameof(NecessaryFolderCond);
        if (folder.MinTrackCount != null) changes.Set(path + ".MinTrackCount", folder.MinTrackCount);
        if (folder.MaxTrackCount != null) changes.Set(path + ".MaxTrackCount", folder.MaxTrackCount);
        if (folder.RequiredTrackTitles is { Count: > 0 })
            changes.Append(path + ".RequiredTrackTitles", folder.RequiredTrackTitles, distinct: true);
    }

    /// When required album-track conditions are set (format, bitrate, sample
    /// rate, or bit depth), require every visible audio file in the
    /// candidate folder to satisfy them. When false, mixed-quality album folders
    /// are allowed and ranked by quality coverage.
    [SettingOption("--saq", "--strict-album-quality")]
    public bool StrictAlbumQuality { get; set; }

    /// Rank album folders holding fewer tracks than most matching folders share
    /// after the others. Manual searches default to off: an underspecified query
    /// matches several releases, whose track counts say nothing about each other.
    [SettingOption("--pctc", "--pref-common-track-count")]
    [SettingOption("--no-pref-common-track-count", FixedValue = "false")]
    public bool PreferCommonTrackCount { get; set; } = true;

    // ── Timing ────────────────────────────────────────────────────────────────

    [SettingOption("--st", "--search-time", "--search-timeout")]
    public int SearchTimeout { get; set; } = 5_000;

    [SettingOption("--response-limit")]
    [Range(1, int.MaxValue)]
    public int ResponseLimit { get; set; } = 250;

    [SettingOption("--Mst", "--stale-time", "--max-stale-time")]
    public int MaxStaleTime { get; set; } = 30_000;

    // ── Ranking ───────────────────────────────────────────────────────────────

    /// After this many failures, downrank the candidate.
    [SettingOption("--ftd", "--fails-to-downrank")]
    public int DownrankOn { get; set; } = 2;

    /// After this many failures, ignore the candidate entirely.
    [SettingOption("--fti", "--fails-to-ignore")]
    public int IgnoreOn { get; set; } = 3;

    public int EffectiveIgnoreOn => Math.Max(IgnoreOn, DownrankOn);

    // ── Fast search ───────────────────────────────────────────────────────────

    [SettingOption("--fs", "--fast-search")]
    public bool FastSearch { get; set; }

    [SettingOption("--fsd", "--fast-search-delay")]
    public int FastSearchDelay { get; set; } = 300;

    [SettingOption("--fsmus", "--fast-search-min-up-speed")]
    public double FastSearchMinUpSpeed { get; set; } = 1.0;

    // ── Search strategy ───────────────────────────────────────────────────────

    /// Fallbacks: 0 normal, 1 first artist without credits, 2 other artists,
    /// 3 legacy desperate searches.
    [SettingOption("--fallback-level")]
    [Range(0, 3, ErrorMessage = "{0} must be between 0 and 3.")]
    public int FallbackLevel { get; set; } = 2;

    [SettingOption("-d", "--desperate", Shorthand = true)]
    private static void ConfigureDesperate(SettingWriter changes, bool value)
    {
        if (value) changes.Set(nameof(FallbackLevel), 3);
    }

    /// Maximum additional searches after deduplication; normal searches do not count.
    [SettingOption("--max-fallback-attempts")]
    [Range(0, int.MaxValue)]
    public int MaxFallbackAttempts { get; set; } = 8;

    [SettingOption("--nrsc", "--no-remove-special-chars")]
    [SettingOption("--rsc", "--remove-special-chars", FixedValue = "false")]
    public bool NoRemoveSpecialChars { get; set; }

    public bool RemoveSingleCharSearchTerms { get; set; }

    [SettingOption("--nbf", "--no-browse-folder", FixedValue = "true")]
    [SettingOption("--bf", "--browse-folder", FixedValue = "false")]
    public bool NoBrowseFolder { get; set; }

    [SettingOption("--rf", "--relax", "--relax-filtering")]
    public bool Relax { get; set; }

    // ── Artist handling ───────────────────────────────────────────────────────

    /// When true, the artist field of a query is treated as potentially incorrect.
    /// Affects how the Searcher relaxes matching and builds fallback queries.
    [SettingOption("--amw", "--artist-maybe-wrong")]
    public bool ArtistMaybeWrong { get; set; }

    // ── Grouped search ──────────────────────────────────────────────────────

    /// When true, search all matching sources and download from each.
    /// Applies to both songs and albums.
    [SettingOption("-g", "--aggregate", "--group", PerInvocation = true)]
    public bool GroupResults { get; set; }

    /// Minimum distinct sharers for group results. Null uses the backend default.
    [SettingOption("--msa", "--min-shares-aggregate", "--min-group-shares", Formatter = nameof(FormatMinGroupShares))]
    public int? MinGroupShares { get; set; }

    private static string FormatMinGroupShares(int? shares)
        => (shares ?? DefaultMinShares).ToString(System.Globalization.CultureInfo.InvariantCulture);

    private int defaultMinGroupShares = DefaultMinShares;
    public int EffectiveMinGroupShares => MinGroupShares ?? defaultMinGroupShares;

    /// Length tolerance (seconds) when grouping candidate songs into group buckets.
    [SettingOption("--alt", "--aggregate-length-tol", "--group-length-tol")]
    public int GroupLengthTol { get; set; } = 3;

    internal bool AudioConditionsIgnored { get; private set; }

    /// Resolve execution context without rewriting configured conditions or defaults.
    internal SearchSettings Resolve(bool artworkOnly, int defaultMinShares)
    {
        if (AudioConditionsIgnored == artworkOnly && defaultMinGroupShares == defaultMinShares)
            return this;
        var result = (SearchSettings)MemberwiseClone();
        result.defaultMinGroupShares = defaultMinShares;
        if (artworkOnly)
        {
            result.NecessaryCond = WithoutAudioConditions(NecessaryCond);
            result.PreferredCond = WithoutAudioConditions(PreferredCond);
            result.NecessaryFolderCond = new();
            result.PreferredFolderCond = new();
            result.StrictAlbumQuality = false;
            result.PreferCommonTrackCount = false;
            result.AudioConditionsIgnored = true;
        }
        return result;
    }

    private static FileConditions WithoutAudioConditions(FileConditions conditions)
    {
        var result = conditions.WithoutAlbumTrackConditions();
        result.LengthTolerance = null;
        result.AcceptNoLength = true;
        return result;
    }
}
