using Sockseek.Api;
using Sockseek.Core.Models;
using Sockseek.Core.Services;
using Sockseek.Core.Snapshots;
using System.Collections;
using System.Globalization;
using System.Text.Json;

namespace Sockseek.Core.Settings;

public enum JobSettingsInheritance
{
    None,
    /// The search conditions of auto-profiles that matched a job above this one.
    /// Everything else a job needs is composed anew from the same layers.
    SearchConstraints,
}

/// <summary>
/// Sparse per-submission layers supplied by a CLI or daemon adapter.  Keeping
/// these as patches preserves the distinction between built-in values and
/// values the operator or caller explicitly selected.
/// </summary>
public sealed record JobSettingsRequestLayers(
    IReadOnlyList<string>? ProfileNames = null,
    ProfileContext? ProfileContext = null,
    SettingsPatch? Download = null);

public sealed record JobSettingsCompositionResult(
    DownloadSettings Settings,
    SearchSettingsBaselineKind Baseline,
    IReadOnlyDictionary<string, string> Provenance);

public interface IJobSettingsRequestResolver
{
    DownloadSettings Resolve(
        DownloadSettings inherited,
        JobSettingsContext job,
        JobSettingsInheritance inheritance,
        JobSettingsRequestLayers? request);
}

public interface IDetailedJobSettingsRequestResolver : IJobSettingsRequestResolver
{
    JobSettingsCompositionResult ResolveDetailed(
        DownloadSettings inherited,
        JobSettingsContext job,
        JobSettingsInheritance inheritance = JobSettingsInheritance.None,
        JobSettingsRequestLayers? request = null);
}

public static class SearchSettingsBaselines
{
    public static SearchSettingsBaselineKind For(JobSettingsContext job) => job switch
    {
        { Kind: JobSnapshotKind.Search, SearchProjection: SearchDefaultProjectionKind.Track or SearchDefaultProjectionKind.Album }
            or { MusicSearchDefaults: true }
            => SearchSettingsBaselineKind.Music,
        { Kind: JobSnapshotKind.Song or JobSnapshotKind.Album or JobSnapshotKind.SongGroups or JobSnapshotKind.AlbumGroups }
            => SearchSettingsBaselineKind.Music,
        _ => SearchSettingsBaselineKind.Generic,
    };

    public static DownloadSettings Create(SearchSettingsBaselineKind baseline)
    {
        var settings = new DownloadSettings();
        if (baseline == SearchSettingsBaselineKind.Generic)
        {
            settings.Search.NecessaryCond = new();
            settings.Search.PreferredCond = new() { ExcludeLocked = true };
            settings.Search.NecessaryFolderCond = new();
            settings.Search.PreferredFolderCond = new();
        }

        return settings;
    }

    /// <summary>
    /// Shows settings resolved for one kind of search as the other kind would have them:
    /// the first baseline's own conditions become the second's, chosen ones stay.
    /// Folder conditions are the same in both baselines.
    /// </summary>
    public static void Rebase(SearchSettings settings, SearchSettingsBaselineKind from, SearchSettingsBaselineKind to)
    {
        if (from == to)
            return;
        SearchSettings was = Create(from).Search, becomes = Create(to).Search;
        settings.NecessaryCond = settings.NecessaryCond.Rebased(was.NecessaryCond, becomes.NecessaryCond);
        settings.PreferredCond = settings.PreferredCond.Rebased(was.PreferredCond, becomes.PreferredCond);
    }
}

/// <summary>
/// Built-in defaults that depend on how a job runs, written as auto-profile
/// conditions. They adjust the built-in values only, so every operator default,
/// profile and request setting still applies on top of them.
/// </summary>
internal static class BuiltInModeDefaults
{
    private static readonly (string[] Condition, SettingsPatch Defaults)[] Rules =
    [
        // An unattended download moves on sooner than a person watching results arrive.
        Rule("input-type != \"manual-search\"", "Search.SearchTimeout", 5_000),
        // Only a download that picks the folder itself judges it by the track count most
        // folders share. A person choosing sees every release an underspecified query
        // matches; their track counts say nothing about each other.
        Rule("input-type != \"manual-search\" && !interactive", "Search.PreferCommonTrackCount", true),
    ];

    public static void ApplyTo(DownloadSettings settings, JobSettingsContext job, ProfileContext context)
    {
        foreach (var (condition, defaults) in Rules)
            if (ProfileConditionEvaluator.SatisfiedForContext(condition, settings, job, context))
                defaults.ApplyTo(settings);
    }

    private static (string[], SettingsPatch) Rule(string condition, string setting, object value)
        => (ProfileConditionEvaluator.Tokenize(condition), new SettingsPatch([new(setting, value)]));
}

/// <summary>
/// Owns the settings precedence shared by local and daemon submissions.
/// Adapters supply sparse launch/request layers and a filesystem-aware finalizer.
/// </summary>
public sealed class JobSettingsComposer
{
    private readonly DownloadSettings? operatorDefaults;
    private readonly SettingsPatch? operatorDefault;
    private readonly ProfileCatalog catalog;
    private readonly IReadOnlyList<SettingsProfile> launchNamedProfiles;
    private readonly SettingsPatch? launchDownload;
    private readonly ProfileContext launchContext;
    private readonly Action<DownloadSettings>? finalize;
    private readonly Dictionary<string, SettingsProfile> autoProfileConditions = new(StringComparer.OrdinalIgnoreCase);
    private readonly Lazy<string?> downloadDirectory;

    /// <summary>The download folder that is configured, before automatic profiles and requests choose another.</summary>
    public string? DownloadDirectory => downloadDirectory.Value;

    public JobSettingsComposer(
        DownloadSettings? operatorDefaults,
        ProfileCatalog catalog,
        IReadOnlyList<SettingsProfile>? launchNamedProfiles = null,
        SettingsPatch? launchDownload = null,
        ProfileContext? launchContext = null,
        Action<DownloadSettings>? finalize = null,
        SettingsPatch? operatorDefault = null)
    {
        this.operatorDefaults = operatorDefaults == null
            ? null
            : SettingsCloner.Clone(operatorDefaults);
        this.catalog = catalog;
        this.operatorDefault = operatorDefault;
        this.launchNamedProfiles = launchNamedProfiles ?? [];
        this.launchDownload = launchDownload;
        this.launchContext = launchContext ?? new ProfileContext();
        this.finalize = finalize;
        downloadDirectory = new(() =>
        {
            var settings = ComposeLayers(this.operatorDefaults == null ? new() : SettingsCloner.Clone(this.operatorDefaults),
                [], [], this.launchNamedProfiles, request: null, provenance: null);
            finalize?.Invoke(settings);
            return settings.Output.ParentDir;
        });

        foreach (var profile in catalog.AutoProfiles.Where(p => p.HasEngineSettings))
            throw new Exception($"Input error: Auto-profile '{profile.Name}' contains engine settings, which cannot be applied per job");
        foreach (var profile in catalog.AutoProfiles)
        {
            var conditions = new SettingsPatch([.. profile.Download.Operations.Where(change => IsSearchCondition(change.Path))]);
            if (conditions.HasOperations)
                autoProfileConditions[profile.Name] = profile with { Download = conditions };
        }
    }

    public DownloadSettings Compose(
        DownloadSettings inherited,
        JobSettingsContext job,
        JobSettingsInheritance inheritance = JobSettingsInheritance.None,
        JobSettingsRequestLayers? request = null)
        => ComposeCore(inherited, job, inheritance, request, provenance: null, out _);

    public JobSettingsCompositionResult ComposeDetailed(
        DownloadSettings inherited,
        JobSettingsContext job,
        JobSettingsInheritance inheritance = JobSettingsInheritance.None,
        JobSettingsRequestLayers? request = null)
    {
        var provenance = new Dictionary<string, string>(StringComparer.Ordinal);
        DownloadSettings settings = ComposeCore(
            inherited,
            job,
            inheritance,
            request,
            provenance,
            out SearchSettingsBaselineKind baseline);
        return new JobSettingsCompositionResult(settings, baseline, provenance);
    }

    private DownloadSettings ComposeCore(
        DownloadSettings inherited,
        JobSettingsContext job,
        JobSettingsInheritance inheritance,
        JobSettingsRequestLayers? request,
        Dictionary<string, string>? provenance,
        out SearchSettingsBaselineKind baseline)
    {
        var requestNamedProfiles = catalog.ResolveRequestProfiles(request?.ProfileNames);
        var allNamedProfiles = launchNamedProfiles.Concat(requestNamedProfiles).ToList();
        baseline = SearchSettingsBaselines.For(job);
        IReadOnlyList<SettingsProfile> matchingAutoProfiles = [];
        DownloadSettings? conditionSettings = null;
        var context = MergeContext(launchContext, request?.ProfileContext);
        if (catalog.AutoProfiles.Count > 0)
        {
            // Predicates see the same precedence as execution, without their
            // own patches. Evaluate each once; retain this value if none match.
            conditionSettings = ComposeLayers(CreateBuiltInBase(baseline, job, context),
                [], [], allNamedProfiles, request?.Download, provenance: null);
            matchingAutoProfiles = catalog.AutoProfiles
                .Where(p => p.Condition != null
                    && ProfileConditionEvaluator.SatisfiedForContext(p.Condition, conditionSettings, job, context))
                .ToArray();
        }

        var inheritedProfiles = inheritance == JobSettingsInheritance.SearchConstraints
            ? InheritedProfiles(inherited, matchingAutoProfiles) : [];

        // Detailed callers still need field provenance from the actual layers.
        // Ordinary jobs need no second composition when auto-profiles do not
        // apply, and no predicate-only settings when no auto-profiles exist.
        var settings = conditionSettings is not null && matchingAutoProfiles.Count == 0
            && inheritedProfiles.Count == 0 && provenance is null
            ? conditionSettings
            : ComposeLayers(CreateBuiltInBase(baseline, job, context), matchingAutoProfiles,
                inheritedProfiles, allNamedProfiles, request?.Download, provenance);
        settings.AppliedProfiles = [];
        if (catalog.DefaultProfile is { HasDownloadSettings: true } defaults)
            settings.AppliedProfiles.Add(new(defaults.Name, ProfileSource.Default));
        AddProfiles(matchingAutoProfiles, ProfileSource.Automatic);
        AddProfiles(inheritedProfiles, ProfileSource.Inherited);
        AddProfiles(launchNamedProfiles, ProfileSource.Startup);
        AddProfiles(requestNamedProfiles, ProfileSource.Selected);
        void AddProfiles(IEnumerable<SettingsProfile> profiles, ProfileSource source)
        {
            foreach (var profile in profiles.Where(profile => source == ProfileSource.Automatic || profile.HasDownloadSettings))
                settings.AppliedProfiles.Add(new(profile.Name, source));
        }
        finalize?.Invoke(settings);
        ResolveModeSettings(job, settings);
        return settings;
    }

    // A list's auto-profile also decides which files suit the songs read from it,
    // however deep they are, even when its condition only names the list.
    private IReadOnlyList<SettingsProfile> InheritedProfiles(DownloadSettings parent, IReadOnlyList<SettingsProfile> matching)
    {
        List<SettingsProfile>? result = null;
        foreach (var applied in parent.AppliedProfiles)
            if (applied.Source is ProfileSource.Automatic or ProfileSource.Inherited
                && autoProfileConditions.TryGetValue(applied.Name, out var profile)
                && !matching.Any(own => string.Equals(own.Name, applied.Name, StringComparison.OrdinalIgnoreCase)))
                (result ??= []).Add(profile);
        return result ?? [];
    }

    private static bool IsSearchCondition(string path)
        => path.StartsWith("Search.NecessaryCond", StringComparison.Ordinal)
        || path.StartsWith("Search.PreferredCond", StringComparison.Ordinal)
        || path.StartsWith("Search.NecessaryFolderCond", StringComparison.Ordinal)
        || path.StartsWith("Search.PreferredFolderCond", StringComparison.Ordinal);

    // Run after all profile and request overrides. Prepared jobs can pass through
    // here again when restored from a saved plan or prepared directly by Core.
    public static void ResolveModeSettings(JobSettingsContext job, DownloadSettings settings)
    {
        if (job.RequestedMode is { } requested)
            settings.Extraction.RequestedMode = requested;

        var output = settings.Output;
        if (job.IsOrdinaryRemoteTransfer(settings))
        {
            try { NameFormatRenderer.ValidateVariables(output.NameFormat, NameFormatVariableProvider.Supported); }
            catch (UnsupportedNameFormatVariableException) { output.NameFormat = OutputSettings.DefaultNameFormat; }
        }
    }

    private DownloadSettings ComposeLayers(
        DownloadSettings settings,
        IReadOnlyList<SettingsProfile> autoProfiles,
        IReadOnlyList<SettingsProfile> inheritedProfiles,
        IReadOnlyList<SettingsProfile> namedProfiles,
        SettingsPatch? request,
        Dictionary<string, string>? provenance)
    {
        if (provenance != null)
        {
            string source = operatorDefaults == null ? "built-in" : "operator-default";
            foreach (string field in SettingsFieldSnapshot.Capture(settings).Keys)
                provenance[field] = source;
        }
        ApplyTracked(settings, operatorDefault, "operator-default", provenance);
        ApplyTracked(settings, catalog.DefaultProfile?.Download, "operator-default", provenance);
        foreach (var profile in autoProfiles)
            ApplyTracked(settings, profile.Download, "profile", provenance);
        foreach (var profile in inheritedProfiles)
            ApplyTracked(settings, profile.Download, "inherited", provenance);
        foreach (var profile in namedProfiles)
            ApplyTracked(settings, profile.Download, "profile", provenance);
        ApplyTracked(settings, launchDownload, "operator-default", provenance);

        ApplyTracked(settings, request, "request", provenance);
        if (request != null)
            SettingsNormalizer.PlaceRequestedPaths(settings, request, DownloadDirectory);
        return settings;
    }

    private DownloadSettings CreateBuiltInBase(SearchSettingsBaselineKind baseline, JobSettingsContext job, ProfileContext context)
    {
        if (operatorDefaults != null)
            return SettingsCloner.Clone(operatorDefaults);
        DownloadSettings settings = SearchSettingsBaselines.Create(baseline);
        BuiltInModeDefaults.ApplyTo(settings, job, context);
        return settings;
    }

    private static void ApplyTracked(
        DownloadSettings settings,
        SettingsPatch? patch,
        string source,
        Dictionary<string, string>? provenance)
    {
        if (patch == null || !patch.HasOperations)
            return;
        if (provenance == null)
        {
            patch.ApplyTo(settings);
            return;
        }
        var before = SettingsFieldSnapshot.Capture(settings);
        patch.ApplyTo(settings);
        RecordChanges(before, settings, source, provenance, patch.ExplicitFields);
    }

    private static void RecordChanges(
        IReadOnlyDictionary<string, string?> before,
        DownloadSettings settings,
        string source,
        Dictionary<string, string> provenance,
        IReadOnlySet<string> explicitFields)
    {
        var after = SettingsFieldSnapshot.Capture(settings);
        foreach (var (field, value) in after)
        {
            if (!before.TryGetValue(field, out string? previous)
                || !string.Equals(previous, value, StringComparison.Ordinal)
                || explicitFields.Any(path => field == path || field.StartsWith(path + ".", StringComparison.Ordinal)))
            {
                provenance[field] = source;
            }
        }
        foreach (string field in explicitFields)
            provenance[field] = source;
    }

    private static ProfileContext MergeContext(ProfileContext baseline, ProfileContext? request)
    {
        if (request == null || request.Values.Count == 0)
            return baseline;
        var result = new ProfileContext();
        foreach (var (key, value) in baseline.Values)
            result.Values[key] = value;
        foreach (var (key, value) in request.Values)
            result.Values[key] = value;
        return result;
    }
}

internal static class SettingsFieldSnapshot
{
    public static Dictionary<string, string?> Capture(DownloadSettings settings)
        => SettingsSchema.For(typeof(DownloadSettings)).Leaves.Values.ToDictionary(
            member => member.Path, member => StableValue(member.Get(settings)), StringComparer.Ordinal);

    private static string? StableValue(object? value)
    {
        if (value == null)
            return null;
        if (value is string text)
            return text;
        if (value is IFormattable formattable && value is not IEnumerable)
            return formattable.ToString(null, CultureInfo.InvariantCulture);
        return JsonSerializer.Serialize(value, value.GetType());
    }
}
