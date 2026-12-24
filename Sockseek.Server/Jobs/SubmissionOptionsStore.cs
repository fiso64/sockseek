using System.Collections.Concurrent;
using Sockseek.Api;
using Sockseek.Core.Jobs;
using Sockseek.Core.Settings;

namespace Sockseek.Server;

/// <summary>What submissions, and jobs within them, were asked for beyond the defaults.</summary>
public sealed class SubmissionOptionsStore
{
    private readonly ConcurrentDictionary<Guid, OptionsEntry> submissionOptions = [];
    private readonly ConcurrentDictionary<Guid, OptionsEntry> jobOptions = [];

    public void SetSubmissionOptions(Guid submissionId, SubmissionOptionsDto? options, IJobSettingsResolver? resolver = null)
        => submissionOptions[submissionId] = new OptionsEntry(options ?? new SubmissionOptionsDto(), resolver);

    public void SetJobOptions(Guid jobId, SubmissionOptionsDto? options, IJobSettingsResolver? resolver = null)
        => jobOptions[jobId] = new OptionsEntry(options ?? new SubmissionOptionsDto(), resolver);

    /// <summary>Asks more of a job, over what it or its source was submitted with.</summary>
    public void AddJobOptions(Job job, SubmissionOptionsDto options)
    {
        var item = GetEntries(job).Item;
        jobOptions[job.Id] = new OptionsEntry(Merge(item?.Options, options)!, item?.Resolver);
    }

    public void Retire(IEnumerable<Guid> submissionIds, IEnumerable<Guid> jobIds)
    {
        foreach (Guid jobId in jobIds) jobOptions.TryRemove(jobId, out _);
        foreach (Guid submissionId in submissionIds) submissionOptions.TryRemove(submissionId, out _);
    }

    public SubmissionOptionsDto? GetOptions(JobSettingsContext job)
    {
        var (submission, item) = GetEntries(job);
        return Merge(submission?.Options, item?.Options);
    }

    internal (JobSettingsRequestLayers? Request, IJobSettingsResolver? Resolver) GetResolution(JobSettingsContext job)
    {
        var (submission, item) = GetEntries(job);
        return (submission != null && item != null ? item.RequestLayersOver(submission) : (item ?? submission)?.RequestLayers.Value,
            item?.Resolver ?? submission?.Resolver);
    }

    private (OptionsEntry? Submission, OptionsEntry? Item) GetEntries(JobSettingsContext job)
    {
        OptionsEntry? submission = null;
        if (job.SubmissionId is { } id) submissionOptions.TryGetValue(id, out submission);
        // What a source was submitted with holds for everything read from it.
        if (!jobOptions.TryGetValue(job.Id, out var item) && job.SettingsSourceId is { } source)
            jobOptions.TryGetValue(source, out item);
        return (submission, item);
    }

    internal (int Submissions, int Jobs) RetainedStateCounts => (submissionOptions.Count, jobOptions.Count);

    internal static SubmissionOptionsDto? Merge(
        SubmissionOptionsDto? submission,
        SubmissionOptionsDto? item)
    {
        if (submission == null)
            return item;
        if (item == null)
            return submission;

        IReadOnlyDictionary<string, bool>? context = submission.ProfileContext;
        if (item.ProfileContext != null)
        {
            var merged = submission.ProfileContext == null
                ? new Dictionary<string, bool>(StringComparer.Ordinal)
                : new Dictionary<string, bool>(submission.ProfileContext, StringComparer.Ordinal);
            foreach (var (key, value) in item.ProfileContext)
                merged[key] = value;
            context = merged;
        }

        return new SubmissionOptionsDto(
            item.WorkflowId ?? submission.WorkflowId,
            item.OutputParentDir ?? submission.OutputParentDir,
            item.ProfileNames ?? submission.ProfileNames,
            context,
            DownloadSettingsPatchDtoMapper.Combine(
                submission.DownloadSettings,
                item.DownloadSettings));
    }

    public static bool HasSettingsOverrides(SubmissionOptionsDto options)
        => options.OutputParentDir != null
        || options.ProfileNames != null
        || options.ProfileContext != null
        || options.DownloadSettings != null;

    // Request layers are read-only during composition. Keep their conversion with
    // the options' existing lifetime so ordinary children reuse one submission patch,
    // including its reflected provenance fields and profile context.
    private sealed class OptionsEntry(SubmissionOptionsDto options, IJobSettingsResolver? resolver = null)
    {
        // The profiles as they were when this was asked for, whatever is reloaded since.
        public IJobSettingsResolver? Resolver { get; } = resolver;
        public SubmissionOptionsDto Options { get; } = options;
        public Lazy<JobSettingsRequestLayers> RequestLayers { get; } = new(
            () => SubmissionOptionsJobSettingsResolver.CreateRequestLayers(options));

        private Tuple<OptionsEntry, JobSettingsRequestLayers>? layersOverSubmission;

        // Every job read from a source uses the source's options over the submission's.
        public JobSettingsRequestLayers RequestLayersOver(OptionsEntry submission)
        {
            if (layersOverSubmission is { } cached && ReferenceEquals(cached.Item1, submission))
                return cached.Item2;
            var layers = SubmissionOptionsJobSettingsResolver.CreateRequestLayers(Merge(submission.Options, Options));
            layersOverSubmission = new(submission, layers);
            return layers;
        }
    }
}

public sealed class SubmissionOptionsJobSettingsResolver(
    IJobSettingsResolver inner,
    SubmissionOptionsStore? optionsStore = null,
    Action<DownloadSettings>? normalize = null)
    : IJobSettingsResolver, ISubmissionSettingsLifetime
{
    public SubmissionOptionsStore Options { get; } = optionsStore ?? new SubmissionOptionsStore();

    /// <summary>The same settings with options of its own, for planning that leaves nothing behind.</summary>
    public SubmissionOptionsJobSettingsResolver CreateScope() => new(inner, normalize: normalize);

    public void SetSubmissionOptions(Guid submissionId, SubmissionOptionsDto? options)
        => Options.SetSubmissionOptions(submissionId, options, inner);

    public void SetJobOptions(Guid jobId, SubmissionOptionsDto? options)
        => Options.SetJobOptions(jobId, options, inner);

    public void Retire(IEnumerable<Guid> submissionIds, IEnumerable<Guid> jobIds)
        => Options.Retire(submissionIds, jobIds);

    public DownloadSettings Resolve(
        DownloadSettings inherited,
        JobSettingsContext job,
        JobSettingsInheritance inheritance = JobSettingsInheritance.None)
    {
        var (request, resolver) = Options.GetResolution(job);
        resolver ??= inner;
        if (resolver is IJobSettingsRequestResolver requestResolver)
        {
            return requestResolver.Resolve(
                inherited,
                job,
                inheritance,
                request);
        }

        var settings = resolver.Resolve(inherited, job, inheritance);
        request?.Download?.ApplyTo(settings);
        normalize?.Invoke(settings);
        JobSettingsComposer.ResolveModeSettings(job, settings);
        return settings;
    }

    public DownloadSettings ResolveFollowUp(JobSettingsContext job, SubmissionOptionsDto? options)
        => ResolveWithOptions(
            SearchSettingsBaselines.Create(SearchSettingsBaselineKind.Generic),
            job,
            options,
            JobSettingsInheritance.None);

    public void ApplyManualSelectionOptions(Job source, Job selected, SubmissionOptionsDto? options)
    {
        if (options != null && SubmissionOptionsStore.HasSettingsOverrides(options))
            selected.PlannedSettings = JobSettingsSnapshot.Capture(ResolveOver(source, selected, options));
    }

    /// <summary>Plans a job that was read from a source again, with more asked of it than of the others there.</summary>
    public void AddJobOptions(Job job, SubmissionOptionsDto options)
    {
        if (!SubmissionOptionsStore.HasSettingsOverrides(options)) return;
        job.BindPlannedSettings(ResolveOver(job, job, options));
        Options.AddJobOptions(job, options);
    }

    // The settings of a planned job with options over all that its source asks for, conditions included.
    private DownloadSettings ResolveOver(Job source, Job job, SubmissionOptionsDto options)
    {
        var settings = ResolveWithOptions(
            job.Config,
            job,
            SubmissionOptionsStore.Merge(Options.GetOptions(source),
                options with { DownloadSettings = options.DownloadSettings is { } asked ? asked with { Search = null } : null }),
            JobSettingsInheritance.SearchConstraints);
        // A group's songs are found while it runs, so its source gave the conditions to the group.
        // What is asked for with the pick itself still wins over them.
        source.ApplyExtractorConditions(settings.Search);
        DownloadSettingsPatchDtoMapper.ApplyTo(settings.Search, options.DownloadSettings?.Search);
        return settings;
    }

    public JobSettingsCompositionResult ResolveDetailed(
        JobSettingsContext job,
        SubmissionOptionsDto? options)
        => ResolveDetailed(
            SearchSettingsBaselines.Create(SearchSettingsBaselineKind.Generic),
            job,
            options,
            JobSettingsInheritance.None);

    public JobSettingsCompositionResult ResolveDetailed(
        DownloadSettings inherited,
        JobSettingsContext job,
        SubmissionOptionsDto? options,
        JobSettingsInheritance inheritance)
    {
        if (inner is not IDetailedJobSettingsRequestResolver detailed)
        {
            throw new NotSupportedException(
                $"{inner.GetType().Name} does not expose detailed settings composition.");
        }

        return detailed.ResolveDetailed(
            inherited,
            job,
            inheritance,
            CreateRequestLayers(options));
    }

    internal DownloadSettings ResolveWithOptions(
        DownloadSettings inherited,
        JobSettingsContext job,
        SubmissionOptionsDto? options,
        JobSettingsInheritance inheritance)
    {
        if (inner is IJobSettingsRequestResolver requestResolver)
        {
            return requestResolver.Resolve(
                inherited,
                job,
                inheritance,
                CreateRequestLayers(options));
        }

        DownloadSettings settings = inner.Resolve(inherited, job, inheritance);
        ApplyTo(settings, options);
        normalize?.Invoke(settings);
        JobSettingsComposer.ResolveModeSettings(job, settings);
        return settings;
    }

    internal static JobSettingsRequestLayers CreateRequestLayers(SubmissionOptionsDto? options)
    {
        var operations = new List<SettingChange>(DownloadSettingsPatchDtoMapper.ToCore(options?.DownloadSettings).Operations);
        if (!string.IsNullOrWhiteSpace(options?.OutputParentDir)) operations.Add(new("Output.ParentDir", options.OutputParentDir));
        var requestPatch = new SettingsPatch(operations);
        return new JobSettingsRequestLayers(
            options?.ProfileNames,
            ToProfileContext(options?.ProfileContext),
            requestPatch);
    }

    private static void ApplyTo(DownloadSettings settings, SubmissionOptionsDto? options)
    {
        DownloadSettingsPatchDtoMapper.ApplyTo(settings, options?.DownloadSettings);
        if (!string.IsNullOrWhiteSpace(options?.OutputParentDir))
            settings.Output.ParentDir = options.OutputParentDir;
    }

    private static ProfileContext ToProfileContext(IReadOnlyDictionary<string, bool>? values)
    {
        var context = new ProfileContext();
        if (values != null)
        {
            foreach (var (key, value) in values)
                context.Values[key] = value;
        }

        return context;
    }
}
