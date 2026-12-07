using System.Collections.Concurrent;
using Sockseek.Core;
using Sockseek.Core.Jobs;
using Sockseek.Core.Models;
using Sockseek.Core.Services;
using Sockseek.Core.Settings;
using Sockseek.Api;
using Sockseek.Server;
using Sockseek.Core.Planning;

namespace Sockseek.Cli;

internal sealed class LocalCliBackend
    : ICliBackend, IAsyncDisposable
{
    private readonly DownloadEngine engine;
    private readonly DownloadSettings? defaultSubmitSettings;
    private readonly SubmissionOptionsJobSettingsResolver settingsResolver;
    private readonly DownloadSettingsPatchDto? explicitCliDownloadSettings;
    // The daemon's own acceptance path, over the engine this process runs.
    private readonly JobSubmissions? submissions;
    private readonly EngineStateStore stateStore = new();
    private readonly FollowUpDownloads followUps;
    private readonly DaemonClientStore daemonStore = new();
    private readonly IAsyncDisposable publication;
    private readonly ConcurrentDictionary<Guid, byte> liveWorkflowSubscriptions = [];
    private readonly ConcurrentDictionary<LocalFileProjectionKey, LocalFileProjectionState>
        fileProjectionStates = [];
    private volatile bool liveDaemonSubscription;
    private readonly SoulseekClientManager? session;
    private readonly Action<Soulseek.SoulseekClientStates>? publishSession;

    public event Action<DaemonClientUpdate>? StateUpdated;
    public event Action<ActivityEventDto>? ActivityReceived;
    public event Action<StateSnapshotDto>? LiveSnapshotApplied;

    public DaemonClientStore ClientStore => daemonStore;

    public LocalCliBackend(
        DownloadEngine engine,
        DownloadSettings? defaultSubmitSettings = null,
        SubmissionOptionsJobSettingsResolver? submissionOptionsResolver = null,
        DownloadSettingsPatchDto? explicitCliDownloadSettings = null,
        SoulseekClientManager? session = null,
        EngineSettings? sessionSettings = null)
    {
        this.engine = engine;
        // A daemon publishes its Soulseek session through its runtime. This run
        // is its own daemon, so it publishes the session it owns the same way.
        if (session != null && sessionSettings != null)
        {
            this.session = session;
            publishSession = state => stateStore.UpdateDaemonRuntime(
                DaemonRuntime.ToSoulseekClientStatusDto(state, DaemonRuntime.AccountNameFor(session, sessionSettings)), 0);
            session.StateChanged += publishSession;
        }
        settingsResolver = submissionOptionsResolver ?? new SubmissionOptionsJobSettingsResolver(
            DefaultJobSettingsResolver.Instance,
            normalize: settings => SettingsNormalizer.NormalizeDownloadPaths(settings, settings.RuntimePathContext));
        this.explicitCliDownloadSettings = explicitCliDownloadSettings;
        this.defaultSubmitSettings = defaultSubmitSettings != null
            ? SettingsCloner.Clone(defaultSubmitSettings)
            : null;
        if (this.defaultSubmitSettings != null)
            submissions = new JobSubmissions(
                new ServerOptions { Engine = sessionSettings ?? new EngineSettings(), LaunchDownloadSettings = explicitCliDownloadSettings },
                sessionSettings ?? new EngineSettings(), stateStore,
                (job, _, settings, sourceJobId, settingsAreFinal) => EnqueueAccepted(job, settings, sourceJobId, settingsAreFinal),
                this.defaultSubmitSettings, settingsResolver, Microsoft.Extensions.Logging.Abstractions.NullLoggerFactory.Instance);
        followUps = new(new SearchResultReader(null, GetRuntimeJob<Job>, engine.GetPeerFailureCounts), new FollowUpHost(this));
        stateStore.AttachEngine(engine);
        stateStore.StateBatchPublished += HandleStateBatch;
        new EngineActivityDtoAdapter(stateStore).Attach(engine.Events, engine.SearchEvents);
        publication = stateStore.StartStatePublication();
    }

    public async ValueTask DisposeAsync()
    {
        if (session != null && publishSession != null)
            session.StateChanged -= publishSession;
        await publication.DisposeAsync().ConfigureAwait(false);
        stateStore.StateBatchPublished -= HandleStateBatch;
        stateStore.DetachEngine(engine);
    }

    public Task<JobSummaryDto> SubmitJobAsync(JobDraftDto draft, SubmissionOptionsDto? options = null, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (draft is ExtractJobDraftDto { ArtifactId: not null })
            throw new NotSupportedException(
                "Daemon input artifacts are unavailable in local CLI mode; use a local path instead.");
        if (submissions == null)
            throw new NotSupportedException("Local CLI submissions require a default settings baseline.");

        // Watch the workflow before its first job exists, as a remote run does.
        options = (options ?? new SubmissionOptionsDto()) with { WorkflowId = options?.WorkflowId ?? Guid.NewGuid() };
        if (!liveDaemonSubscription)
            SubscribeWorkflowAsync(options.WorkflowId!.Value, ct).GetAwaiter().GetResult();
        return submissions.SubmitJobAsync(draft, options, ct);
    }

    public Task SubscribeWorkflowAsync(Guid workflowId, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (liveDaemonSubscription)
            throw new InvalidOperationException("Cannot mix daemon and workflow subscriptions in one local backend.");
        if (liveWorkflowSubscriptions.TryAdd(workflowId, 0))
        {
            stateStore.ReserveWorkflowStream(workflowId);
            var snapshot = stateStore.GetWorkflowSnapshot(workflowId);
            LiveSnapshotApplied?.Invoke(snapshot);
            var update = daemonStore.ApplySnapshot(snapshot);
            StateUpdated?.Invoke(update);
        }
        return Task.CompletedTask;
    }

    public Task SubscribeAllAsync(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (!liveWorkflowSubscriptions.IsEmpty)
            throw new InvalidOperationException("Cannot mix daemon and workflow subscriptions in one local backend.");
        if (!liveDaemonSubscription)
        {
            liveDaemonSubscription = true;
            var snapshot = stateStore.GetDaemonSnapshot();
            LiveSnapshotApplied?.Invoke(snapshot);
            var update = daemonStore.ApplySnapshot(snapshot);
            StateUpdated?.Invoke(update);
        }
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<JobSummaryDto>> GetJobsAsync(JobQuery query, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        return Task.FromResult(stateStore.GetJobs(query));
    }

    public Task<JobDetailDto?> GetJobDetailAsync(Guid jobId, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        return Task.FromResult(stateStore.GetJobDetail(jobId));
    }

    public Task<JobDetailDto?> GetJobDetailByDisplayIdAsync(int displayId, Guid? workflowId = null, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var job = engine.GetJob(displayId);
        if (job == null || (workflowId.HasValue && job.WorkflowId != workflowId.Value))
            return Task.FromResult<JobDetailDto?>(null);
        return Task.FromResult(stateStore.GetJobDetail(job.Id));
    }

    public Task<WorkflowDetailDto?> GetWorkflowAsync(Guid workflowId, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        return Task.FromResult(stateStore.GetWorkflow(workflowId));
    }

    public Task<SearchResultSnapshotDto<FileCandidateDto>?> GetFileResultsAsync(Guid jobId, CancellationToken ct = default)
        => GetFileResultsAsync(jobId, new FileSearchProjectionRequestDto(), ct);

    public Task<SearchResultSnapshotDto<FileCandidateDto>?> GetFileResultsAsync(Guid jobId, FileSearchProjectionRequestDto request, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();

        var searchJob = GetRuntimeJob<SearchJob>(jobId);
        if (searchJob?.Config != null)
        {
            var projection = request.SongQuery != null
                ? new FileSearchProjection(
                    JobRequestMapper.ToSongQuery(request.SongQuery),
                    request.IncludeFullResults)
                : (searchJob.DefaultFileProjection
                    ?? new FileSearchProjection(searchJob.DefaultFolderProjection?.Query.ToSongQuery()
                        ?? new SongQuery { Title = searchJob.QueryText }))
                    with { IncludeFullResults = request.IncludeFullResults };
            LocalFileProjectionState state = fileProjectionStates.GetOrAdd(
                LocalFileProjectionKey.Create(searchJob.Id, projection),
                _ => new LocalFileProjectionState(
                    projection,
                    searchJob.Config.Search,
                    PeerFailureTracker.Feedback(searchJob, engine.GetPeerFailureCounts(searchJob.WorkflowId)).ToDictionary(
                        pair => pair.Key,
                        pair => pair.Value,
                        StringComparer.Ordinal)));
            SearchViewKernelSnapshot snapshot = state.Snapshot(searchJob);
            return Task.FromResult<SearchResultSnapshotDto<FileCandidateDto>?>(new(
                snapshot.SourceRevision,
                snapshot.IsComplete,
                snapshot.Files.Select(file => CliSearchProjectionMapper.ToDto(
                    file.Input.ToFileCandidate(file.ConditionFacts))).ToList()));
        }

        var songJob = GetRuntimeJob<SongJob>(jobId);
        if (songJob == null)
            return Task.FromResult<SearchResultSnapshotDto<FileCandidateDto>?>(null);

        return Task.FromResult<SearchResultSnapshotDto<FileCandidateDto>?>(new(
            Revision: 0,
            IsComplete: songJob.LifecycleState is not (JobLifecycleState.Pending or JobLifecycleState.Running),
            Items: songJob.Candidates?.Select(CliSearchProjectionMapper.ToDto).ToList() ?? []));
    }

    // Any search can be viewed as albums, as in daemon Search Views.
    private static AlbumQuery AlbumViewQuery(SearchJob search)
        => search.DefaultFileProjection is { } file ? AlbumQuery.ForSong(file.Query) : new AlbumQuery { Album = search.QueryText };

    public Task<SearchResultSnapshotDto<AlbumFolderDto>?> GetFolderResultsAsync(Guid jobId, bool includeFiles, CancellationToken ct = default)
        => GetFolderResultsAsync(jobId, null, includeFiles, ct);

    public Task<SearchResultSnapshotDto<AlbumFolderDto>?> GetFolderResultsAsync(Guid jobId, FolderSearchProjectionRequestDto request, CancellationToken ct = default)
        => GetFolderResultsAsync(jobId, request.AlbumQuery, request.IncludeFiles, ct);

    private Task<SearchResultSnapshotDto<AlbumFolderDto>?> GetFolderResultsAsync(Guid jobId, AlbumQueryDto? albumQuery, bool includeFiles, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();

        var searchJob = GetRuntimeJob<SearchJob>(jobId);
        if (searchJob?.Config != null)
        {
            var projection = albumQuery != null
                ? new FolderSearchProjection(JobRequestMapper.ToAlbumQuery(albumQuery), includeFiles)
                : searchJob.DefaultFolderProjection is { } defaultProjection
                    ? defaultProjection with { IncludeFiles = includeFiles }
                    : new FolderSearchProjection(AlbumViewQuery(searchJob), includeFiles);

            var snapshot = searchJob.GetAlbumFolders(projection, searchJob.Config.Search, includeLocked: true, peerFailureCounts: PeerFailureTracker.Feedback(searchJob, engine.GetPeerFailureCounts(searchJob.WorkflowId)));
            return Task.FromResult<SearchResultSnapshotDto<AlbumFolderDto>?>(new(
                snapshot.Revision,
                snapshot.IsComplete,
                snapshot.Items.Select(folder => CliSearchProjectionMapper.ToDto(folder, includeFiles)).ToList()));
        }

        var albumJob = GetRuntimeJob<AlbumJob>(jobId);
        if (albumJob == null)
            return Task.FromResult<SearchResultSnapshotDto<AlbumFolderDto>?>(null);

        var folders = JobRequestMapper.ProjectAlbumJobFolders(albumJob, engine.GetPeerFailureCounts(albumJob.WorkflowId));
        return Task.FromResult<SearchResultSnapshotDto<AlbumFolderDto>?>(new(
            Revision: 0,
            IsComplete: albumJob.LifecycleState is not (JobLifecycleState.Pending or JobLifecycleState.Running),
            Items: folders.Select(folder => CliSearchProjectionMapper.ToDto(folder, includeFiles)).ToList()));
    }

    public Task<SearchResultSnapshotDto<TrackGroupCandidateDto>?> GetTrackGroupResultsAsync(Guid jobId, CancellationToken ct = default)
        => GetTrackGroupResultsAsync(jobId, new TrackGroupProjectionRequestDto(), ct);

    public Task<SearchResultSnapshotDto<TrackGroupCandidateDto>?> GetTrackGroupResultsAsync(Guid jobId, TrackGroupProjectionRequestDto request, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();

        var searchJob = GetRuntimeJob<SearchJob>(jobId);
        if (searchJob?.Config != null)
        {
            var projection = request.SongQuery != null
                ? new TrackGroupProjection(JobRequestMapper.ToSongQuery(request.SongQuery))
                : searchJob.DefaultTrackGroupProjection
                    ?? (searchJob.DefaultFileProjection is { } fileProjection
                        ? new TrackGroupProjection(fileProjection.Query)
                        : new TrackGroupProjection(new SongQuery { Title = searchJob.QueryText }));
            bool includeCandidates = request.IncludeCandidates;
            var snapshot = searchJob.GetTrackGroups(projection, searchJob.Config.Search, PeerFailureTracker.Feedback(searchJob, engine.GetPeerFailureCounts(searchJob.WorkflowId)), includeLocked: true);
            return Task.FromResult<SearchResultSnapshotDto<TrackGroupCandidateDto>?>(new(
                snapshot.Revision,
                snapshot.IsComplete,
                snapshot.Items.Select(song => new TrackGroupCandidateDto(
                    ServerSnapshotMapper.ToSongQueryDto(song.Query),
                    song.ItemName,
                    includeCandidates ? song.Candidates?.Select(CliSearchProjectionMapper.ToDto).ToList() : null)).ToList()));
        }

        var songGroupsJob = GetRuntimeJob<SongGroupsJob>(jobId);
        if (songGroupsJob == null)
            return Task.FromResult<SearchResultSnapshotDto<TrackGroupCandidateDto>?>(null);

        bool includeGroupCandidates = request.IncludeCandidates;
        return Task.FromResult<SearchResultSnapshotDto<TrackGroupCandidateDto>?>(new(
            Revision: 0,
            IsComplete: songGroupsJob.LifecycleState is not (JobLifecycleState.Pending or JobLifecycleState.Running),
            Items: songGroupsJob.Songs.Select(song => new TrackGroupCandidateDto(
                ServerSnapshotMapper.ToSongQueryDto(song.Query),
                song.ItemName,
                includeGroupCandidates ? song.Candidates?.Select(CliSearchProjectionMapper.ToDto).ToList() : null)).ToList()));
    }

    public Task<SearchResultSnapshotDto<AlbumGroupCandidateDto>?> GetAlbumGroupResultsAsync(Guid jobId, CancellationToken ct = default)
        => GetAlbumGroupResultsCoreAsync(jobId, null, ct);

    public Task<SearchResultSnapshotDto<AlbumGroupCandidateDto>?> GetAlbumGroupResultsAsync(Guid jobId, AlbumGroupProjectionRequestDto request, CancellationToken ct = default)
        => GetAlbumGroupResultsCoreAsync(jobId, request, ct);

    private Task<SearchResultSnapshotDto<AlbumGroupCandidateDto>?> GetAlbumGroupResultsCoreAsync(Guid jobId, AlbumGroupProjectionRequestDto? request, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();

        var searchJob = GetRuntimeJob<SearchJob>(jobId);
        if (searchJob?.Config != null)
        {
            var projection = request?.AlbumQuery != null
                ? new AlbumGroupProjection(JobRequestMapper.ToAlbumQuery(request.AlbumQuery))
                : searchJob.DefaultAlbumGroupProjection
                    ?? (searchJob.DefaultFolderProjection is { } folderProjection
                        ? new AlbumGroupProjection(folderProjection.Query)
                        : new AlbumGroupProjection(AlbumViewQuery(searchJob)));

            bool includeFolders = request?.IncludeFolders ?? false;
            var snapshot = searchJob.GetAlbumGroups(projection, searchJob.Config.Search, includeLocked: true, peerFailureCounts: PeerFailureTracker.Feedback(searchJob, engine.GetPeerFailureCounts(searchJob.WorkflowId)));
            return Task.FromResult<SearchResultSnapshotDto<AlbumGroupCandidateDto>?>(new(
                snapshot.Revision,
                snapshot.IsComplete,
                snapshot.Items.Select(album => new AlbumGroupCandidateDto(
                    ServerSnapshotMapper.ToAlbumQueryDto(album.Query),
                    album.ItemName,
                    includeFolders ? [..album.Results.Select(f => CliSearchProjectionMapper.ToDto(f, includeFiles: true))] : null)).ToList()));
        }

        var albumGroupsJob = GetRuntimeJob<AlbumGroupsJob>(jobId);
        if (albumGroupsJob == null)
            return Task.FromResult<SearchResultSnapshotDto<AlbumGroupCandidateDto>?>(null);

        bool includeGroupFolders = request?.IncludeFolders ?? false;
        return Task.FromResult<SearchResultSnapshotDto<AlbumGroupCandidateDto>?>(new(
            Revision: 0,
            IsComplete: albumGroupsJob.LifecycleState is not (JobLifecycleState.Pending or JobLifecycleState.Running),
            Items: albumGroupsJob.Albums.Select(album => new AlbumGroupCandidateDto(
                ServerSnapshotMapper.ToAlbumQueryDto(album.Query),
                album.ItemName,
                includeGroupFolders ? [..album.Results.Select(f => CliSearchProjectionMapper.ToDto(f, includeFiles: true))] : null)).ToList()));
    }

    public Task<JobSummaryDto?> StartRetrieveFolderAsync(Guid sourceJobId, RetrieveFolderRequestDto request, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();

        if (FindFolderToRetrieve(sourceJobId, request) is not var (sourceJob, folder))
            return Task.FromResult<JobSummaryDto?>(null);

        var retrieveJob = new RetrieveFolderJob(folder.DirectoryIdentity) { ItemName = folder.FolderPath, WorkflowId = sourceJob.WorkflowId };
        EnqueueAccepted(retrieveJob, sourceJob.Config, sourceJobId);
        return Task.FromResult<JobSummaryDto?>(stateStore.GetJobSummary(retrieveJob.Id) ?? ServerSnapshotMapper.ToSubmittedJobSummary(retrieveJob, sourceJobId));
    }

    /// <summary>The job and the album folder a retrieval request names; null when the job is not running here.</summary>
    private (Job Source, AlbumFolder Folder)? FindFolderToRetrieve(Guid sourceJobId, RetrieveFolderRequestDto request)
    {
        var sourceJob = GetRuntimeJob<Job>(sourceJobId);
        if (sourceJob?.Config == null)
            return null;
        var folder = JobRequestMapper.FindAlbumFolderForRetrieval(
            sourceJob,
            request.Folder,
            PeerFailureTracker.Feedback(sourceJob, engine.GetPeerFailureCounts(sourceJob.WorkflowId)),
            request.AlbumQuery)
            ?? throw new ArgumentException("Requested folder was not found in this job's album candidates.");
        return (sourceJob, folder);
    }

    public async Task<RetrieveFolderJobPayloadDto?> RetrieveFolderAndWaitAsync(Guid sourceJobId, RetrieveFolderRequestDto request, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();

        if (FindFolderToRetrieve(sourceJobId, request) is not var (sourceJob, folder))
            return null;

        var retrieveJob = await engine.ProcessFolderRetrieval(folder, sourceJob);
        return new RetrieveFolderJobPayloadDto(
            retrieveJob.Directory.FolderPath,
            retrieveJob.Directory.Username,
            retrieveJob.NewFilesFoundCount,
            retrieveJob.RetrievalOutcome.ToServer());
    }

    public Task<IReadOnlyList<JobSummaryDto>?> StartDownloadsAsync(Guid sourceJobId, JobResultSelectionDto request, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        return followUps.StartAsync(sourceJobId, request, ct);
    }

    public async Task<IReadOnlyList<JobSummaryDto>?> ResumeSelectionAsync(Guid jobId, JobResultSelectionDto request, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        try { return await followUps.ResumeAsync(jobId, request, ct); }
        catch (SelectionNotAcceptedException) { return null; }
    }

    // The engine runs in this process, so a follow-up is enqueued directly.
    private sealed class FollowUpHost(LocalCliBackend owner) : IFollowUpHost
    {
        public DownloadEngine? Engine => owner.engine;

        public DownloadSettings ResolveSettings(Job? sourceJob, Job followUp, SubmissionOptionsDto? options)
        {
            if (followUp is RemoteFileJob or RemoteDirectoryJob)
            {
                if (options?.DownloadSettings is { } explicitPatch)
                    RemoteTransferSettingsValidator.ValidateExplicitPatch(explicitPatch);
                RemoteTransferSettingsValidator.ValidateExplicitNameFormat(owner.explicitCliDownloadSettings);
            }
            owner.settingsResolver.SetIsolatedJobOptions(followUp.Id, options);
            return owner.settingsResolver.Resolve(owner.defaultSubmitSettings ?? sourceJob!.Config!, followUp);
        }

        public void ApplyManualSelectionOptions(Job source, Job selected, SubmissionOptionsDto? options)
            => owner.settingsResolver.ApplyManualSelectionOptions(source, selected, options);

        public Task AcceptAsync(Guid sourceJobId, Job? sourceJob, Job followUp, DownloadSettings settings,
            SubmissionOptionsDto? options, CancellationToken ct)
        {
            JobRequestMapper.PropagateSourceMutationToFollowUp(sourceJob!, followUp);
            owner.EnqueueAccepted(followUp, settings, sourceJobId);
            return Task.CompletedTask;
        }

        public JobSummaryDto Summarize(Job job, Guid sourceJobId)
        {
            // A group's selected album is a child the engine created, not an accepted follow-up.
            if (job is AlbumJob && owner.GetRuntimeJob<Job>(sourceJobId) is AlbumGroupsJob)
                owner.stateStore.SetSourceJob(job.Id, sourceJobId);
            return owner.stateStore.GetJobSummary(job.Id) ?? ServerSnapshotMapper.ToSubmittedJobSummary(job, sourceJobId);
        }
    }

    public Task<bool> CompleteManualSelectionAsync(Guid jobId, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        return engine.CompleteManualSelectionAsync(jobId);
    }

    public Task<bool> SkipManualSelectionAsync(Guid jobId, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        return engine.SkipManualSelectionAsync(jobId);
    }

    private void EnqueueAccepted(
        Job job,
        DownloadSettings settings,
        Guid? sourceJobId = null,
        bool settingsAreFinal = false)
    {
        if (job.SubmissionId == null)
            SubmissionIdentity.AssignAccepted(job, settings);
        if (sourceJobId.HasValue)
            stateStore.SetSourceJob(job.Id, sourceJobId.Value);
        job.EnsureDisplayId();
        engine.Enqueue(job, settings, settingsAreFinal: settingsAreFinal);
    }

    public Task<bool> CancelJobAsync(Guid jobId, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();

        return Task.FromResult(engine.CancelJob(jobId));
    }

    public Task<bool> CancelJobByDisplayIdAsync(int displayId, Guid? workflowId = null, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        return Task.FromResult(engine.CancelJobByDisplayId(displayId, workflowId));
    }

    public Task<int> CancelAllJobsAsync(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        return Task.FromResult(engine.CancelAllJobs());
    }

    public Task<int> CancelWorkflowAsync(Guid workflowId, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        return Task.FromResult(engine.CancelWorkflow(workflowId));
    }

    public Task<bool> TryNextCandidateAsync(Guid jobId, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        return Task.FromResult(engine.TryNextCandidate(jobId));
    }

    public Task<bool> TryNextCandidateByDisplayIdAsync(int displayId, Guid? workflowId = null, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        return Task.FromResult(engine.TryNextCandidateByDisplayId(displayId, workflowId));
    }

    private void HandleStateBatch(StateUpdate batch)
    {
        bool subscribed = batch.Scope.Kind == StateStreamScopeKind.Daemon
            ? liveDaemonSubscription
            : liveWorkflowSubscriptions.ContainsKey(batch.Scope.WorkflowId!.Value);
        if (!subscribed)
            return;

        var update = daemonStore.Apply(batch.ToDto());
        StateUpdated?.Invoke(update);
        foreach (var activity in update.Activity)
            ActivityReceived?.Invoke(activity);
    }

    private TJob? GetRuntimeJob<TJob>(Guid jobId)
        where TJob : Job
        => engine.GetJob(jobId) as TJob;

    private sealed record LocalFileProjectionKey(
        Guid JobId,
        string Artist,
        string Title,
        string Album,
        string Uri,
        int Length,
        bool ArtistMaybeWrong,
        bool IncludeFullResults)
    {
        public static LocalFileProjectionKey Create(
            Guid jobId,
            FileSearchProjection projection)
            => new(
                jobId,
                projection.Query.Artist,
                projection.Query.Title,
                projection.Query.Album,
                projection.Query.URI,
                projection.Query.Length,
                projection.Query.ArtistMaybeWrong,
                projection.IncludeFullResults);
    }

    private sealed class LocalFileProjectionState
    {
        private readonly object gate = new();
        private readonly SearchViewKernel kernel;

        public LocalFileProjectionState(
            FileSearchProjection projection,
            SearchSettings settings,
            IReadOnlyDictionary<string, int> peerFailureSnapshot)
            => kernel = new SearchViewKernel(
                projection,
                settings,
                peerFailureSnapshot);

        public SearchViewKernelSnapshot Snapshot(SearchJob job)
        {
            lock (gate)
            {
                kernel.Apply(
                    job.RawSnapshot(kernel.ConsumedSequence),
                    job.Revision,
                    job.IsComplete);
                return kernel.Snapshot();
            }
        }
    }
}
