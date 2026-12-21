using Sockseek.Api;
using System.Text.RegularExpressions;
using Sockseek.Core.Jobs;
using Sockseek.Core.Sharing;
using Sockseek.Core.Chat;
using Sockseek.Core.Extractors;
using Sockseek.Core.Snapshots;

namespace Sockseek.Core.Settings;

public sealed record AppliedProfile(string Name, ProfileSource Source);

public sealed record SettingsProfile
{
    public string Name { get; init; } = "";
    public string? Condition { get; init; }
    public SettingsPatch Engine { get; init; } = SettingsPatch.Empty;
    public SettingsPatch Download { get; init; } = SettingsPatch.Empty;

    public bool HasEngineSettings => Engine.HasOperations;
    public bool HasDownloadSettings => Download.HasOperations;
}

public sealed class ProfileCatalog
{
    public SettingsProfile? DefaultProfile { get; init; }
    public IReadOnlyList<SettingsProfile> AutoProfiles { get; init; } = [];
    public IReadOnlyList<SettingsProfile> NamedProfiles { get; init; } = [];

    public static ProfileCatalog Empty { get; } = new();

    public IReadOnlyList<SettingsProfile> ResolveNamedProfiles(IEnumerable<string>? names)
    {
        if (names == null)
            return [];

        var byName = NamedProfiles.ToDictionary(p => p.Name, StringComparer.OrdinalIgnoreCase);
        var resolved = new List<SettingsProfile>();

        foreach (var name in names.SelectMany(x => x.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)))
        {
            if (string.Equals(name, "default", StringComparison.OrdinalIgnoreCase))
                continue;

            if (string.Equals(name, "help", StringComparison.OrdinalIgnoreCase))
                continue;

            if (byName.TryGetValue(name, out var profile))
                resolved.Add(profile);
            else
                throw new ArgumentException($"Input error: No profile '{name}' found in config");
        }

        return resolved;
    }

    /// Profiles selected for one job or request. Engine settings (Soulseek
    /// identity, concurrency, logging) apply to a whole process and only take
    /// effect when the profile is chosen at startup, so refuse them here.
    public IReadOnlyList<SettingsProfile> ResolveRequestProfiles(IEnumerable<string>? names)
    {
        var resolved = ResolveNamedProfiles(names);
        if (resolved.FirstOrDefault(profile => profile.HasEngineSettings) is { } engine)
            throw new ArgumentException($"Input error: Profile '{engine.Name}' contains settings that apply to the whole process. Choose it at startup with --profile instead.");
        return resolved;
    }
}

public sealed class ProfileContext
{
    public Dictionary<string, object> Values { get; } = new();
}

/// <summary>Returns fresh caller-owned settings without changing the inherited value.</summary>
public interface IJobSettingsResolver
{
    DownloadSettings Resolve(
        DownloadSettings inherited,
        JobSettingsContext job,
        JobSettingsInheritance inheritance = JobSettingsInheritance.None);
}

/// <summary>Implemented by a resolver that keeps what submissions and their jobs were asked for until they are done.</summary>
public interface ISubmissionSettingsLifetime
{
    void Retire(IEnumerable<Guid> submissionIds, IEnumerable<Guid> jobIds);
}

public sealed class DefaultJobSettingsResolver : IJobSettingsResolver
{
    public static DefaultJobSettingsResolver Instance { get; } = new();

    private DefaultJobSettingsResolver() { }

    public DownloadSettings Resolve(
        DownloadSettings inherited,
        JobSettingsContext job,
        JobSettingsInheritance inheritance = JobSettingsInheritance.None)
    {
        var settings = SettingsCloner.Clone(inherited);
        JobSettingsComposer.ResolveModeSettings(job, settings);
        return settings;
    }
}

public sealed class ProfileJobSettingsResolver : IJobSettingsResolver, IDetailedJobSettingsRequestResolver
{
    private readonly JobSettingsComposer composer;

    public ProfileJobSettingsResolver(
        DownloadSettings? baseDefaults,
        ProfileCatalog catalog,
        IReadOnlyList<SettingsProfile> namedProfiles,
        SettingsProfile? cliProfile,
        ProfileContext? context = null,
        Action<DownloadSettings>? normalize = null,
        SettingsPatch? operatorDefault = null)
    {
        composer = new JobSettingsComposer(
            baseDefaults,
            catalog,
            namedProfiles,
            cliProfile?.Download,
            context,
            normalize,
            operatorDefault);
    }

    public ProfileJobSettingsResolver(
        DownloadSettings? baseDefaults,
        SettingsProfile? defaultProfile,
        IReadOnlyList<SettingsProfile> autoProfiles,
        IReadOnlyList<SettingsProfile> namedProfiles,
        SettingsProfile? cliProfile,
        ProfileContext? context = null,
        Action<DownloadSettings>? normalize = null,
        SettingsPatch? operatorDefault = null)
    {
        var catalog = new ProfileCatalog
        {
            DefaultProfile = defaultProfile,
            AutoProfiles = autoProfiles,
            NamedProfiles = autoProfiles.Concat(namedProfiles)
                .DistinctBy(profile => profile.Name, StringComparer.OrdinalIgnoreCase)
                .ToList(),
        };
        composer = new JobSettingsComposer(baseDefaults, catalog, namedProfiles,
            cliProfile?.Download, context, normalize, operatorDefault);
    }

    public string? DownloadDirectory => composer.DownloadDirectory;

    public DownloadSettings Resolve(
        DownloadSettings inherited,
        JobSettingsContext job,
        JobSettingsInheritance inheritance = JobSettingsInheritance.None)
        => composer.Compose(inherited, job, inheritance);

    public DownloadSettings Resolve(
        DownloadSettings inherited,
        JobSettingsContext job,
        JobSettingsInheritance inheritance,
        JobSettingsRequestLayers? request)
        => composer.Compose(inherited, job, inheritance, request);

    public JobSettingsCompositionResult ResolveDetailed(
        DownloadSettings inherited,
        JobSettingsContext job,
        JobSettingsInheritance inheritance = JobSettingsInheritance.None,
        JobSettingsRequestLayers? request = null)
        => composer.ComposeDetailed(inherited, job, inheritance, request);
}

public static class SettingsNormalizer
{
    public static void NormalizeDownloadPaths(DownloadSettings dl)
        => NormalizeDownloadPaths(dl, PathVariableContext.Empty);

    public static void NormalizeDownloadPaths(DownloadSettings dl, PathVariableContext pathContext)
    {
        dl.RuntimePathContext = pathContext;

        if (string.IsNullOrWhiteSpace(dl.Output.ParentDir))
            dl.Output.ParentDir = Directory.GetCurrentDirectory();

        dl.Output.ParentDir = Utils.GetFullPath(Utils.ExpandVariables(dl.Output.ParentDir, pathContext));

        if (dl.Output.M3uFilePath != null)
            dl.Output.M3uFilePath = Utils.GetFullPath(Utils.ExpandVariables(dl.Output.M3uFilePath, pathContext));
        if (dl.Output.IndexFilePath != null)
            dl.Output.IndexFilePath = Utils.GetFullPath(Utils.ExpandVariables(dl.Output.IndexFilePath, pathContext));
        dl.Skip.SkipMusicDirs = dl.Skip.SkipMusicDirs.Select(dir => Utils.GetFullPath(Utils.ExpandVariables(dir, pathContext))).ToArray();

        if (dl.Output.IncompleteAlbumAction.Path != null)
            dl.Output.IncompleteAlbumAction.Path = Utils.GetFullPath(Utils.ExpandVariables(dl.Output.IncompleteAlbumAction.Path, pathContext));
    }

    /// <summary>
    /// Puts the relative paths of a request that was applied to <paramref name="settings"/> into the
    /// download folder. Its sender cannot know the folder this process runs in.
    /// </summary>
    public static void PlaceRequestedPaths(DownloadSettings settings, SettingsPatch request, string? downloadDirectory)
    {
        var output = settings.Output;
        foreach (var change in request.Operations)
            switch (change.Path)
            {
                case "Output.ParentDir": output.ParentDir = Place(output.ParentDir); break;
                case "Output.M3uFilePath": output.M3uFilePath = Place(output.M3uFilePath); break;
                case "Output.IndexFilePath": output.IndexFilePath = Place(output.IndexFilePath); break;
                case "Output.IncompleteAlbumAction.Path": output.IncompleteAlbumAction.Path = Place(output.IncompleteAlbumAction.Path); break;
            }
        string? Place(string? path)
            => string.IsNullOrWhiteSpace(path) || !Utils.IsRelativePath(path) ? path : Path.Join(downloadDirectory, path);
    }

    public static void NormalizeEnginePaths(EngineSettings engine, PathVariableContext pathContext)
    {
        if (engine.LogFilePath != null)
            engine.LogFilePath = Utils.GetFullPath(Utils.ExpandVariables(engine.LogFilePath, pathContext));
        if (engine.MockFilesDir != null)
            engine.MockFilesDir = Utils.GetFullPath(Utils.ExpandVariables(engine.MockFilesDir, pathContext));
        if (engine.UserPicturePath != null)
            engine.UserPicturePath = Utils.GetFullPath(Utils.ExpandVariables(engine.UserPicturePath, pathContext));

        SharingSettingsValidator.NormalizeAndValidate(engine, pathContext);
        ChatSettingsValidator.NormalizeAndValidate(engine);
    }
}

public static partial class ProfileConditionEvaluator
{
    public static bool Satisfied(string cond, DownloadSettings settings, Job? job = null, ProfileContext? context = null)
        => SatisfiedForContext(cond, settings, job is null ? (JobSettingsContext?)null : (JobSettingsContext)job, context);

    /// Checks syntax without assuming the request's custom profile-context values.
    public static void Validate(string condition)
        => SatisfiedForContext(condition, new DownloadSettings(), null, validationOnly: true);

    internal static bool SatisfiedForContext(
        string cond, DownloadSettings settings, JobSettingsContext? job, ProfileContext? context = null, bool validationOnly = false)
        => SatisfiedForContext(Tokenize(cond), settings, job, context, validationOnly);

    internal static string[] Tokenize(string cond)
        => CondTokenRegex().Split(cond).Where(t => !string.IsNullOrWhiteSpace(t)).ToArray();

    // Conditions evaluated for every job are split once and reused.
    internal static bool SatisfiedForContext(
        IReadOnlyList<string> condition, DownloadSettings settings, JobSettingsContext? job, ProfileContext? context = null, bool validationOnly = false)
    {
        var tokens = new Queue<string>(condition);

        bool ParseExpression()
        {
            bool left = ParseAndExpression();
            while (tokens.Count > 0 && tokens.Peek() == "||")
            {
                tokens.Dequeue();
                bool right = ParseAndExpression();
                left = left || right;
            }
            return left;
        }

        bool ParseAndExpression()
        {
            bool left = ParsePrimary();
            while (tokens.Count > 0 && tokens.Peek() == "&&")
            {
                tokens.Dequeue();
                bool right = ParsePrimary();
                left = left && right;
            }
            return left;
        }

        bool ParsePrimary()
        {
            if (tokens.Count == 0)
                throw new Exception("Input error: Unexpected end of profile condition");

            string tok = tokens.Dequeue();
            if (tok == "(")
            {
                var r = ParseExpression();
                if (tokens.Count == 0 || tokens.Dequeue() != ")")
                    throw new Exception("Input error: Missing ')' in profile condition");
                return r;
            }
            if (tok == "!") return !ParsePrimary();
            if (tok.StartsWith('"')) throw new Exception($"Input error: Invalid token at this position: {tok}");

            if (tokens.Count > 0 && (tokens.Peek() == "==" || tokens.Peek() == "!="))
            {
                string op = tokens.Dequeue();
                if (tokens.Count == 0)
                    throw new Exception($"Input error: Missing comparison value after '{op}'");
                string val = tokens.Dequeue().Trim('"').ToLower();
                string? cur = validationOnly ? null : GetVarValue(tok, settings, job, context)?.ToString()?.ToLower();
                return op == "==" ? cur == val : cur != val;
            }

            object? value = validationOnly ? false : GetVarValue(tok, settings, job, context);
            if (value is bool boolean)
                return boolean;
            throw new Exception($"Input error: Profile condition variable '{tok}' requires a comparison");
        }

        var result = ParseExpression();
        if (tokens.Count > 0)
            throw new Exception($"Input error: Unexpected token in profile condition: {tokens.Peek()}");
        return result;
    }

    private static object? GetVarValue(string var, DownloadSettings settings, JobSettingsContext? job, ProfileContext? context)
    {
        InputType inputType = EffectiveInputType(settings, job);

        // download-mode describes a concrete semantic download shape. Internal orchestration
        // job names and source-decided input before extraction are deliberately not modes.
        string? mode = job switch
        {
            { Kind: JobSnapshotKind.Extract, Input: { } source } when SoulseekExtractor.InputMatches(source) =>
                SoulseekMode(
                    source,
                    job.Value.RequestedMode ?? settings.Extraction.RequestedMode),
            { Kind: JobSnapshotKind.Search, SearchProjection: SearchDefaultProjectionKind.Album } => job.Value.GroupResults ? "album-groups" : "album",
            { Kind: JobSnapshotKind.Search, SearchProjection: SearchDefaultProjectionKind.Track } => job.Value.GroupResults ? "song-groups" : "song",
            { Kind: JobSnapshotKind.Search } => "generic",
            { SelectionSource: JobSelectionSource.PeerShares } => "generic",
            { Kind: JobSnapshotKind.AlbumGroups } => "album-groups",
            { Kind: JobSnapshotKind.Album } => "album",
            { Kind: JobSnapshotKind.SongGroups } => "song-groups",
            { Kind: JobSnapshotKind.Song } => "song",
            { Kind: JobSnapshotKind.RemoteFile } => "generic",
            { Kind: JobSnapshotKind.RemoteDirectory } => "generic",
            { Kind: JobSnapshotKind.Extract } => SettingsMode(settings, inputType, job.Value.RequestedMode),
            null when inputType == InputType.SoulseekLink
                && SoulseekExtractor.InputMatches(settings.Extraction.Input ?? "") =>
                SoulseekMode(settings.Extraction.Input!, settings.Extraction.RequestedMode),
            _ => SettingsMode(settings, inputType),
        };

        return var switch
        {
            "input-type" => job?.SelectionSource switch
            {
                JobSelectionSource.ManualSearch => "manual-search",
                JobSelectionSource.PeerShares => "peer-shares",
                _ when job is { Kind: JobSnapshotKind.Search, SourceInputType: null } => "manual-search",
                _ => inputType.ToInputName().ToLowerInvariant(),
            },
            "download-mode" => mode,
            "album" => mode is "album" or "album-groups",
            "group" or "aggregate" => mode is "song-groups" or "album-groups"
                || job is null or { Kind: JobSnapshotKind.Extract or JobSnapshotKind.JobList }
                    && settings.Search.GroupResults,
            _ when context?.Values.TryGetValue(var, out var value) == true => value,
            "interactive" or "progress-json" or "no-progress" => false,
            _ => throw new Exception($"Input error: Unrecognized profile condition variable '{var}'"),
        };
    }

    private static InputType EffectiveInputType(DownloadSettings settings, JobSettingsContext? job)
    {
        // Configured input describes the CLI root, never an unrelated submitted job.
        string? input = job is null ? settings.Extraction.Input : job.Value.Input;
        InputType configured = job switch
        {
            null => settings.Extraction.InputType,
            { Kind: JobSnapshotKind.Extract } extract => extract.InputType ?? InputType.None,
            { } item => item.SourceInputType ?? InputType.None,
        };

        return ExtractorRegistry.TryResolveInputType(input, configured, out InputType resolved)
            ? resolved
            : configured;
    }

    private static string SoulseekMode(string input, ExtractionMode? requestedMode)
        => SoulseekExtractor.ClassifyLink(input, requestedMode) switch
        {
            SoulseekLinkInterpretation.RemoteFile => "generic",
            SoulseekLinkInterpretation.RemoteDirectory => "generic",
            SoulseekLinkInterpretation.MusicTrack => "song",
            SoulseekLinkInterpretation.MusicAlbum => "album",
            _ => throw new ArgumentOutOfRangeException(),
        };

    private static string? SettingsMode(
        DownloadSettings settings,
        InputType inputType,
        ExtractionMode? requestedModeOverride = null)
    {
        // A list file can hold songs and albums; only its lines have a mode.
        if (inputType == InputType.List) return null;
        string? mode = (requestedModeOverride ?? settings.Extraction.RequestedMode) switch
        {
            ExtractionMode.Album => "album",
            ExtractionMode.Song => "song",
            _ when settings.Extraction.UpgradeToAlbum => "album",
            _ when inputType is InputType.String => "album",
            _ => null,
        };

        return mode switch
        {
            "album" when settings.Search.GroupResults => "album-groups",
            "song" when settings.Search.GroupResults => "song-groups",
            _ => mode,
        };
    }

    [GeneratedRegex(@"(\s+|\(|\)|&&|\|\||==|!=|!|\"".*?\"")")]
    private static partial Regex CondTokenRegex();
}

public static class SettingsCloner
{
    public static T Clone<T>(T source) where T : class => SettingsSchema.Copy(source);
}
