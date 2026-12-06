using Sockseek.Api;
using System.Text.Json.Serialization;

namespace Sockseek.Core.Settings;

/// Per-submission settings. Passed to engine.EnqueueAsync(job, settings).
/// Composed of domain-oriented sub-objects so services receive only what they need:
///
///   Preprocessor.PreprocessSong(song, job.Config.Preprocess)
///   FileManager.GetDownloadPath(candidate, job.Config.Output)
///   ResultSorter.Sort(candidates, job.Config.Search)
///   TrackSkipper.Check(song, job.Config.Skip)
///
/// Each job receives its own copy before profiles and extractor conditions are applied.
public class DownloadSettings
{
    public OutputSettings     Output     { get; init; } = new();
    public SearchSettings     Search     { get; init; } = new();
    public SkipSettings       Skip       { get; init; } = new();
    public PreprocessSettings Preprocess { get; init; } = new();
    public ExtractionSettings Extraction { get; init; } = new();
    public TransferSettings   Transfer   { get; init; } = new();
    public SpotifySettings    Spotify    { get; init; } = new();
    public YouTubeSettings    YouTube    { get; init; } = new();
    public YtDlpSettings      YtDlp      { get; init; } = new();
    public CsvSettings        Csv        { get; init; } = new();
    public BandcampSettings   Bandcamp   { get; init; } = new();
    public SoundCloudSettings SoundCloud { get; init; } = new();

    // ── Top-level mode flags ──────────────────────────────────────────────────

    /// Controls what the engine prepares for CLI/API printing instead of downloading.
    [SettingOption("--print", Parser = nameof(ParsePrintOption), PerInvocation = true)]
    [SettingOption("--print-jobs", FixedValue = "Jobs", PerInvocation = true)]
    [SettingOption("--print-jobs-full", FixedValue = "Jobs, Full", PerInvocation = true)]
    [SettingOption("--pt", "--print-tracks", FixedValue = "Jobs", PerInvocation = true)]
    [SettingOption("--ptf", "--print-tracks-full", FixedValue = "Jobs, Full", PerInvocation = true)]
    [SettingOption("--pr", "--print-results", FixedValue = "Results", PerInvocation = true)]
    [SettingOption("--prf", "--print-results-full", FixedValue = "Results, Full", PerInvocation = true)]
    [SettingOption("--pl", "--print-link", FixedValue = "Link", PerInvocation = true)]
    [SettingOption("--pj", "--print-json", FixedValue = "Json", PerInvocation = true)]
    [SettingOption("--pjf", "--print-json-full", FixedValue = "Json, Full", PerInvocation = true)]
    public PrintOption PrintOption { get; set; } = PrintOption.None;

    private static PrintOption ParsePrintOption(string s, string flag) => s.ToLower().Trim() switch
    {
        "none"          => PrintOption.None,
        "jobs"          => PrintOption.Jobs,
        "tracks"        => PrintOption.Jobs,
        "results"       => PrintOption.Results,
        "jobs-full"     => PrintOption.Jobs | PrintOption.Full,
        "tracks-full"   => PrintOption.Jobs | PrintOption.Full,
        "results-full"  => PrintOption.Results | PrintOption.Full,
        "link"          => PrintOption.Link,
        "json"          => PrintOption.Json,
        "json-all"      => PrintOption.Json | PrintOption.Full,
        "index"         => PrintOption.Index,
        "index-failed"  => PrintOption.Index | PrintOption.IndexFailed,
        _ => throw new Exception($"Input error: Invalid print option '{s}' for '{flag}'"),
    };

    /// Application order and origin, captured with accepted settings.
    [SettingIgnore]
    public List<AppliedProfile> AppliedProfiles { get; set; } = [];

    // Workflow logging needs automatic matches, not explicitly selected profiles.
    [JsonIgnore, SettingIgnore]
    public IReadOnlyList<string> AppliedAutoProfiles => AppliedProfiles
        .Where(profile => profile.Source == "automatic").Select(profile => profile.Name).ToArray();

    /// Runtime path expansion context. This is not a user-facing setting.
    [JsonIgnore]
    public PathVariableContext RuntimePathContext { get; set; } = PathVariableContext.Empty;

    /// Automatic group threshold supplied by the host's backend.
    [SettingIgnore]
    public int DefaultMinGroupShares { get; set; } = SearchSettings.DefaultMinShares;

    // ── Computed properties ───────────────────────────────────────────────────

    public bool DoNotDownload  => PrintOption != PrintOption.None;
    public bool PrintJobs      => (PrintOption & PrintOption.Jobs)    != 0;
    public bool PrintResults   => (PrintOption & (PrintOption.Results | PrintOption.Json | PrintOption.Link)) != 0;
    public bool NonVerbosePrint => (PrintOption & (PrintOption.Json | PrintOption.Link | PrintOption.Index)) != 0;

    public bool NeedLogin      => !PrintJobs && (PrintOption & PrintOption.Index) == 0;

    /// Resolve mode-specific search behavior without rewriting configured conditions.
    public SearchSettings ResolveSearchSettings(SearchSettings? search = null)
        => (search ?? Search).Resolve(Output.AlbumArtOnly, DefaultMinGroupShares);

    /// <summary>
    /// A hand-picked folder (<see cref="Sockseek.Core.Jobs.Job.IsHandPicked"/>) stays in
    /// place unless an action is configured: a folder retry completes it where it is.
    /// </summary>
    public ResolvedIncompleteAlbumAction ResolveIncompleteAlbumAction(bool handPicked = false)
    {
        var kind = Output.IncompleteAlbumAction.Kind
            ?? (handPicked ? IncompleteAlbumActionKind.Keep : IncompleteAlbumActionKind.Move);
        var path = kind == IncompleteAlbumActionKind.Move
            ? Output.IncompleteAlbumAction.Path ?? Path.Join(Output.ParentDir ?? Directory.GetCurrentDirectory(), "failed")
            : null;

        return new ResolvedIncompleteAlbumAction(kind, path);
    }

    // Before extraction, the input may not yet have supplied its index default.
    public bool? ResolveWriteIndex(bool? inputDefault = null)
        => DoNotDownload ? false : Output.WriteIndex ?? (Output.IndexFilePath != null ? true : inputDefault);

    public bool HasOnComplete => Output.OnComplete?.Any(x => !string.IsNullOrWhiteSpace(x)) == true;
}
