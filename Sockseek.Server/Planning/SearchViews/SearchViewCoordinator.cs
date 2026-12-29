using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Threading.Channels;
using Sockseek.Api;
using Sockseek.Core;
using Sockseek.Core.Events;
using Sockseek.Core.Jobs;
using Sockseek.Core.Models;
using Sockseek.Core.Planning;
using Sockseek.Core.Services;
using Sockseek.Core.Settings;
using Sockseek.Persistence.Read;
using Sockseek.Server.Persistence;

namespace Sockseek.Server.Planning;

// Read inputs survive execution retirement only until the existing persistence
// handoff finishes. No execution job or client selection is retained here.
internal sealed record SearchViewSource(
    SearchSession Session,
    SearchDefinition? FallbackDefinition,
    SearchSettings Settings,
    IReadOnlyDictionary<string, int> PeerFailureCounts,
    string? SubmissionSpecificationJson = null)
{
    public SearchDefinition Definition
    {
        get
        {
            if (string.IsNullOrWhiteSpace(SubmissionSpecificationJson))
                return FallbackDefinition
                    ?? throw new InvalidOperationException("The live search has no accepted search definition.");
            SubmissionSpecification specification = SubmissionSpecificationCodec.Deserialize(SubmissionSpecificationJson);
            return specification.Search ?? specification.Command.SearchDefinition ?? FallbackDefinition
                ?? throw new InvalidOperationException("The accepted search submission has no search definition.");
        }
    }

    public static SearchViewSource? Capture(Job job, Dictionary<string, int> peerFailureCountSnapshot)
    {
        if (job.Config == null || job.SearchObservationSession is not { } session)
            return null;
        // A manual search already owns the definition captured at submission.
        // Other jobs can need their retained plan to recover the accepted definition.
        var prepared = (job as SearchJob)?.Definition;
        return new(session, prepared ?? job.ExecutedSearchDefinition, job.Config.ResolveSearchSettings(),
            PeerFailureTracker.Feedback(job, peerFailureCountSnapshot),
            prepared is null ? job.SubmissionSpecificationJson : null);
    }
}

public sealed class SearchViewCoordinator : IHostedService, IAsyncDisposable
{
    private readonly EngineSupervisor supervisor;
    private readonly PersistenceCoordinator persistence;
    private readonly SubmissionCommitCoordinator commits;
    private readonly SearchViewCursorCodec cursors;
    private readonly ILogger<SearchViewCoordinator> logger;
    private readonly TimeProvider clock;

    public SearchViewCoordinator(EngineSupervisor supervisor, PersistenceCoordinator persistence,
        SubmissionCommitCoordinator commits, SearchViewCursorCodec cursors,
        ILogger<SearchViewCoordinator> logger, TimeProvider? timeProvider = null)
    {
        this.supervisor = supervisor;
        this.persistence = persistence;
        this.commits = commits;
        this.cursors = cursors;
        this.logger = logger;
        clock = timeProvider ?? TimeProvider.System;
        Cache = new(clock);
        recentResults = new(clock);
        Selections = new(supervisor.Submissions, Cache, commits, persistence, logger);
    }

    private static readonly TimeSpan IdleKernelRetention = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan CleanupInterval = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan PublicationInterval = TimeSpan.FromMilliseconds(500);
    private static readonly ActivitySource ProjectionActivities = new("Sockseek.Server.SearchViews");
    private const int InitialProjectionBatchSize = 200;
    // Keep first results prompt and bound each turn of projection work. Sparse
    // streams publish without waiting for a full batch; publication does no SQL.
    private int ProjectionBatchSize => persistence.SearchResultBatchSize;
    private const int InitialDirectoryFileLimit = ServerProtocol.DefaultNestedPageSize;
    private readonly ConcurrentDictionary<Guid, RuntimeView> runtimes = [];
    private readonly ConcurrentDictionary<Guid, byte> pending = [];
    private readonly ConcurrentDictionary<Guid, byte> requested = [];
    private readonly ConcurrentDictionary<(Guid ViewId, Guid ObservationId), byte> replayFailureLogged = [];
    private readonly Channel<Guid> work = Channel.CreateUnbounded<Guid>(
        new UnboundedChannelOptions { SingleReader = true, SingleWriter = false });
    private readonly CancellationTokenSource lifetime = new();
    internal SearchViewCache Cache { get; }
    private readonly RecentSearchResults recentResults;
    private long checkedJobRemovals;
    private Task? worker;
    private int disposed;

    // Selection requests read snapshots; they never drive projection scheduling.
    public SearchViewSelections Selections { get; }

    internal event Action<SearchViewInfo>? ViewPublished;

    // The stream lifetime is demand, not a persisted subscription or a polling
    // timeout. Publications may catch up in several batches between displays.
    // Cancel/disconnect releases demand; at most the in-flight batch finishes.
    public async IAsyncEnumerable<SearchViewSummaryDto> ObserveAsync(
        Guid viewId, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        using var observationLifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, lifetime.Token);
        cancellationToken = observationLifetime.Token;
        var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstResultsOrCompletion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var changed = Channel.CreateBounded<SearchViewInfo>(new BoundedChannelOptions(1)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true,
            SingleWriter = false,
        });
        long lastPublishedRevision = -1;
        void Published(SearchViewInfo view)
        {
            if (view.Id != viewId) return;
            // Commit continuations can notify out of order. A late older
            // notification must not displace the newest bounded-channel item.
            lock (changed)
            {
                if (view.Revision < lastPublishedRevision) return;
                lastPublishedRevision = view.Revision;
                changed.Writer.TryWrite(view);
                if (view.IsComplete) completed.TrySetResult();
                if (view.IsComplete || view.Counters.TopLevelItemCount > 0)
                    firstResultsOrCompletion.TrySetResult();
            }
        }
        SearchViewInfo? sourceView = null;
        SearchSession? liveSession = null;
        void LiveChanged(CoreChange _) => Schedule(viewId, observation: true);
        void SourceChanged(Guid jobId)
        {
            if (jobId == Volatile.Read(ref sourceView)?.SourceJobId) Schedule(viewId, observation: true);
        }
        bool observing = false;
        ViewPublished += Published;
        persistence.SearchSourceChanged += SourceChanged;
        try
        {
            SearchViewInfo latest = ReadObserved(viewId, cancellationToken);
            if (NeedsAdvance(latest))
            {
                Cache.BeginObservation(viewId);
                observing = true;
                Volatile.Write(ref sourceView, latest);
                liveSession = ObservationSession(latest.SourceJobId, supervisor, persistence);
                if (liveSession != null)
                {
                    liveSession.ResultsAdded += LiveChanged;
                    liveSession.SearchCompleted += LiveChanged;
                }
                // Subscribe before the read, then schedule after registering
                // demand: a commit racing either step cannot be missed.
                Schedule(viewId, observation: true);
            }
            long lastSent = clock.GetTimestamp();
            bool hasSentResults = latest.Counters.TopLevelItemCount > 0;
            yield return ToDto(latest);
            while (NeedsAdvance(latest))
            {
                SearchViewInfo next = await changed.Reader.ReadAsync(cancellationToken).ConfigureAwait(false);
                // First usable results are immediate. Subsequent notifications
                // coalesce over the publication interval, independently of
                // how many batches the worker can process during that interval.
                // Completion bypasses this cadence, including for CLI printing.
                TimeSpan remaining = PublicationInterval - clock.GetElapsedTime(lastSent);
                Task immediate = hasSentResults ? completed.Task : firstResultsOrCompletion.Task;
                if (latest.Revision > 0 && remaining > TimeSpan.Zero && !immediate.IsCompleted)
                    await Task.WhenAny(Task.Delay(remaining, clock, cancellationToken), immediate)
                        .WaitAsync(cancellationToken).ConfigureAwait(false);
                while (changed.Reader.TryRead(out SearchViewInfo? newer)) next = newer;
                if (ReplayDirectoryObservations(viewId, cancellationToken))
                    next = Cache.Get(viewId, cancellationToken)
                        ?? throw new KeyNotFoundException("The Search View was not found.");
                if (next.Revision < latest.Revision || next.Revision == latest.Revision && NeedsAdvance(next)) continue;
                latest = next;
                hasSentResults |= latest.Counters.TopLevelItemCount > 0;
                lastSent = clock.GetTimestamp();
                yield return ToDto(latest);
            }
        }
        finally
        {
            observationLifetime.Cancel();
            ViewPublished -= Published;
            persistence.SearchSourceChanged -= SourceChanged;
            if (liveSession != null)
            {
                liveSession.ResultsAdded -= LiveChanged;
                liveSession.SearchCompleted -= LiveChanged;
            }
            if (observing && Cache.EndObservation(viewId))
                runtimes.GetValueOrDefault(viewId)?.Source.ReleaseLiveInputs();
        }
    }

    private SearchViewInfo ReadObserved(Guid viewId, CancellationToken cancellationToken)
    {
        SearchViewInfo? view = Cache.Get(viewId, cancellationToken);
        if (view != null && ReplayDirectoryObservations(viewId, cancellationToken))
            view = Cache.Get(viewId, cancellationToken);
        return view ?? throw new KeyNotFoundException("The Search View was not found.");
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        worker = RunWorkerAsync(lifetime.Token);
        return Task.CompletedTask;
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        work.Writer.TryComplete();
        lifetime.Cancel();
        if (worker != null)
        {
            try
            {
                await worker.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
            {
            }
        }
        foreach (RuntimeView runtime in runtimes.Values) runtime.PublicationTimer?.Dispose();
    }

    public async Task<SearchViewSummaryDto?> CreateAsync(
        Guid sourceJobId,
        CreateSearchViewRequestDto request,
        CancellationToken cancellationToken)
    {
        SearchViewCache repository = Cache;
        if (request.RefinementSettings is { } refinement && refinement != refinement.ForResultRefinement())
            throw new ArgumentException("Search View refinements may only change result conditions, ranking, and grouping.",
                nameof(request.RefinementSettings));
        // Expiry is enforced by reads; physical pruning belongs to startup and
        // scheduled retention, never to an interactive View creation/refinement.
        RuntimeSource? source;
        SearchDefinition definition;
        SearchViewProjectionDefinition projection;
        SearchSettings settings;
        IReadOnlyDictionary<string, int> workflowPeerFailureCounts;

        SearchViewSource? observation = supervisor.GetSearchViewSource(sourceJobId);
        if (observation != null)
        {
            definition = observation.Definition;
            projection = ResolveProjection(definition, request);
            settings = SettingsCloner.Clone(observation.Settings);
            source = new ObservedSource(sourceJobId, supervisor, persistence, recentResults);
            // Freeze workflow failure feedback for this View; later transfers must
            // not silently change the ranking of an already reviewed snapshot.
            workflowPeerFailureCounts = observation.PeerFailureCounts;
        }
        else
        {
            source = await CreateHistoricalSourceAsync(
                sourceJobId,
                request,
                cancellationToken).ConfigureAwait(false);
            if (source is not HistoricalSource historical)
                return null;
            definition = historical.Definition;
            projection = historical.Projection;
            settings = definition.ProjectionSettings.ToSettings();
            workflowPeerFailureCounts = new Dictionary<string, int>(
                StringComparer.Ordinal);
        }

        var viewDefinition = new SearchViewDefinition(definition, projection, request.RefinementSettings, request.ProfileNames,
            request.ProfileNames is { Count: > 0 } names ? supervisor.Submissions.ResolveSearchViewProfiles(names) : null);
        viewDefinition.ResolveSettings(settings);

        SearchViewInfo stored = repository.Create(sourceJobId, viewDefinition, cancellationToken: cancellationToken);
        var retrieved = repository.GetDirectoryObservations(sourceJobId);
        var runtime = new RuntimeView(
            stored, source, projection, settings, workflowPeerFailureCounts, retrieved, clock.GetUtcNow(),
            new SearchViewKernel(projection, settings, workflowPeerFailureCounts,
                retainProjectedRows: false, deduplicateInputs: false, retrievedDirectories: retrieved));
        if (!runtimes.TryAdd(stored.Id, runtime))
            throw new InvalidOperationException("The search view already exists in runtime state.");
        Schedule(stored.Id);
        ServerLogMessages.SearchViewCreated(logger, stored.Id, sourceJobId);
        return ToDto(stored);
    }

    public SearchViewSummaryDto? Get(
        Guid viewId,
        CancellationToken cancellationToken)
    {
        SearchViewInfo? view = Cache.Get(viewId, cancellationToken);
        if (view != null && ReplayDirectoryObservations(viewId, cancellationToken))
            view = Cache.Get(viewId, cancellationToken);
        if (view == null) return null;
        RequestAdvance(view);
        return ToDto(view);
    }

    public SearchViewDefinitionDto? GetDefinition(Guid viewId, CancellationToken cancellationToken)
    {
        SearchViewInfo? view = Cache.Get(viewId, cancellationToken);
        if (view == null)
            return null;
        var definition = view.Definition;
        var settings = definition.ResolveBaseSettings();
        var baseline = definition.ProfileNames is { Count: > 0 } || definition.RefinementSettings != null
            ? EffectiveSettingsMapper.ToSearchSettings(settings) : null;
        DownloadSettingsPatchDtoMapper.ApplyTo(settings, definition.RefinementSettings);
        return new SearchViewDefinitionDto(viewId,
            ToDto(definition.Projection) with { RefinementSettings = definition.RefinementSettings, ProfileNames = definition.ProfileNames },
            EffectiveSettingsMapper.ToSearchSettings(settings), baseline);
    }

    public SearchViewPageDto<SearchViewFileDto>? GetFiles(Guid viewId, long revision, string? cursor, int limit, SearchViewSortOrder? sortOrder = null, CancellationToken cancellationToken = default)
    {
        var snapshot = Cache.GetSnapshot(viewId, revision, cancellationToken);
        if (snapshot is null) return null;
        var paging = cursors.Files(viewId, revision, sortOrder);
        var after = paging.Decode(cursor);
        SearchViewFilePage? page = snapshot.GetFiles(after, limit, sortOrder, cancellationToken: cancellationToken);
        if (page == null)
            return null;
        return new(
            ToDto(page.Revision),
            page.Items.Select(ToDto).ToArray(),
            paging.Encode(page.NextPosition));
    }

    public SearchViewPageDto<SearchViewDirectoryDto>? GetDirectories(Guid viewId, long revision, string? cursor, int limit, SearchViewSortOrder? sortOrder = null, string? firstWithFile = null, bool includeFiles = true, CancellationToken cancellationToken = default)
    {
        var snapshot = Cache.GetSnapshot(viewId, revision, cancellationToken);
        if (snapshot is null) return null;
        var paging = cursors.Directories(viewId, revision, sortOrder);
        var after = paging.Decode(cursor);
        SearchViewDirectoryPage? page = snapshot.GetDirectories(after, limit, includeFiles ? InitialDirectoryFileLimit : 0, sortOrder, firstWithFile, cancellationToken);
        if (page == null)
            return null;
        return new(
            ToDto(page.Revision),
            page.Items.Select(item => ToDtoWithInitialFiles(viewId, revision, item, page.DirectoryFilePreviews, snapshot)).ToArray(),
            paging.Encode(page.NextPosition));
    }

    public SearchViewDirectoryFilePageDto? GetDirectoryFiles(Guid viewId, string directoryRef, long revision, string? cursor, int limit, CancellationToken cancellationToken)
    {
        var snapshot = Cache.GetSnapshot(viewId, revision, cancellationToken);
        if (snapshot is null) return null;
        var paging = cursors.DirectoryFiles(viewId, revision, directoryRef);
        var after = paging.Decode(cursor);
        SearchViewDirectoryFilePage? page = snapshot.GetDirectoryFiles(directoryRef, after, limit, cancellationToken);
        if (page == null)
            return null;
        var directory = new PeerDirectoryRefDto(
            page.DirectoryRef,
            page.Username,
            page.FolderPath);
        return new(
            ToDto(page.Revision),
            directory,
            page.Items.Select(item => new SearchViewDirectoryFileDto(
                item.Ref,
                item.RelativePath,
                ToDto(item.File), snapshot.DeepestFilteredFolder(page.DirectorySummary, item.File.Input.Filename))).ToArray(),
            paging.Encode(page.NextPosition),
            ToDto(page.DirectorySummary) with { HasFilteredFiles = snapshot.HasFilteredFiles(page.DirectorySummary) },
            ToDto(page.PartialSubfolders));
    }

    public SearchViewPageDto<SearchViewTrackGroupDto>? GetTrackGroups(Guid viewId, long revision, string? cursor, int limit, CancellationToken cancellationToken)
    {
        var snapshot = Cache.GetSnapshot(viewId, revision, cancellationToken);
        if (snapshot is null) return null;
        var paging = cursors.TrackGroups(viewId, revision);
        var after = paging.Decode(cursor);
        SearchViewTrackGroupPage? page = snapshot.GetTrackGroups(after, limit, cancellationToken);
        if (page == null)
            return null;
        return new(
            ToDto(page.Revision),
            page.Items.Select(ToDto).ToArray(),
            paging.Encode(page.NextPosition));
    }

    public SearchViewTrackGroupOptionPageDto? GetTrackGroupOptions(Guid viewId, string groupRef, long revision, string? cursor, int limit, CancellationToken cancellationToken, SearchViewGroupOptionQuery? query = null)
    {
        var snapshot = Cache.GetSnapshot(viewId, revision, cancellationToken);
        if (snapshot is null) return null;
        var paging = cursors.TrackGroupOptions(viewId, revision, groupRef);
        var after = paging.Decode(cursor);
        SearchViewTrackGroupOptionPage? page = snapshot.GetTrackGroupOptions(groupRef, after, limit, cancellationToken, query);
        if (page == null)
            return null;
        return new(
            ToDto(page.Revision),
            page.GroupRef,
            page.Items.Select(ToDto).ToArray(),
            paging.Encode(page.NextPosition),
            page.Positions);
    }

    public SearchViewPageDto<SearchViewAlbumGroupDto>? GetAlbumGroups(Guid viewId, long revision, string? cursor, int limit, CancellationToken cancellationToken)
    {
        var snapshot = Cache.GetSnapshot(viewId, revision, cancellationToken);
        if (snapshot is null) return null;
        var paging = cursors.AlbumGroups(viewId, revision);
        var after = paging.Decode(cursor);
        SearchViewAlbumGroupPage? page = snapshot.GetAlbumGroups(after, limit, InitialDirectoryFileLimit, cancellationToken);
        if (page == null)
            return null;
        return new(
            ToDto(page.Revision),
            page.Items.Select(item => ToDto(item) with
            {
                Representative = ToDtoWithInitialFiles(
                    viewId, revision, item.Representative, page.DirectoryFilePreviews),
            }).ToArray(),
            paging.Encode(page.NextPosition));
    }

    public SearchViewAlbumGroupOptionPageDto? GetAlbumGroupOptions(Guid viewId, string groupRef, long revision, string? cursor, int limit, CancellationToken cancellationToken, SearchViewGroupOptionQuery? query = null)
    {
        var snapshot = Cache.GetSnapshot(viewId, revision, cancellationToken);
        if (snapshot is null) return null;
        var paging = cursors.AlbumGroupOptions(viewId, revision, groupRef);
        var after = paging.Decode(cursor);
        SearchViewAlbumGroupOptionPage? page = snapshot.GetAlbumGroupOptions(groupRef, after, limit, InitialDirectoryFileLimit, cancellationToken, query);
        if (page == null)
            return null;
        return new(
            ToDto(page.Revision),
            page.GroupRef,
            page.Items.Select(item => ToDtoWithInitialFiles(viewId, revision, item, page.DirectoryFilePreviews)).ToArray(),
            paging.Encode(page.NextPosition),
            page.Positions);
    }

    public ResolveSearchViewChosenOptionsResponseDto? ResolveChosenOptions(Guid viewId, ResolveSearchViewChosenOptionsRequestDto request, CancellationToken cancellationToken)
    {
        if (request.Revision < 0 || request.ChosenOptions == null
            || request.ChosenOptions.Any(pair => string.IsNullOrWhiteSpace(pair.Key)
                || string.IsNullOrWhiteSpace(pair.Value)))
            throw new ArgumentException("A revision and non-empty group/option refs are required.", nameof(request));
        SearchViewChosenOptions? resolved = Cache.GetSnapshot(viewId, request.Revision, cancellationToken)?.ResolveChosenOptions(request.ChosenOptions, InitialDirectoryFileLimit, cancellationToken);
        if (resolved == null)
            return null;
        return new(ToDto(resolved.Revision), request.ChosenOptions.Select(pair =>
            new SearchViewChosenOptionDto(
                pair.Key,
                pair.Value,
                resolved.Tracks.TryGetValue(pair.Key, out SearchViewFile? track) ? ToDto(track) : null,
                resolved.Albums.TryGetValue(pair.Key, out SearchViewDirectory? album)
                    ? ToDtoWithInitialFiles(viewId, request.Revision, album, resolved.DirectoryFilePreviews) : null,
                resolved.Positions.TryGetValue(pair.Key, out int position) ? position : null)).ToArray());
    }

    public async Task<SearchViewUpdateDto?> GetUpdatesAsync(
        Guid viewId,
        long afterRevision,
        bool waitForChange = false,
        CancellationToken cancellationToken = default)
    {
        SearchViewInfo? sourceView = null;
        SearchSession? liveSession = null;
        void LiveChanged(CoreChange _) => Schedule(viewId);
        void SourceChanged(Guid jobId)
        {
            if (jobId == Volatile.Read(ref sourceView)?.SourceJobId) Schedule(viewId);
        }
        if (afterRevision < 0)
            throw new ArgumentOutOfRangeException(nameof(afterRevision));
        var publication = waitForChange
            ? new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously) : null;
        void Published(SearchViewInfo view)
        {
            if (view.Id == viewId && view.Revision > afterRevision) publication!.TrySetResult();
        }
        // Subscribe before reading so publication between the read and wait
        // cannot be missed. This request holds no database connection while idle.
        if (waitForChange)
        {
            ViewPublished += Published;
            persistence.SearchSourceChanged += SourceChanged;
        }
        try
        {
            SearchViewInfo? latest = Cache.Get(viewId, cancellationToken);
            if (latest == null) return null;
            if (afterRevision > latest.Revision)
                throw new ArgumentOutOfRangeException(nameof(afterRevision),
                    "The requested revision is newer than the Search View.");
            if (waitForChange && !latest.IsComplete)
            {
                Volatile.Write(ref sourceView, latest);
                liveSession = ObservationSession(latest.SourceJobId, supervisor, persistence);
                if (liveSession != null)
                {
                    liveSession.ResultsAdded += LiveChanged;
                    liveSession.SearchCompleted += LiveChanged;
                }
            }
            RequestAdvance(latest);
            if (waitForChange && latest.Revision == afterRevision && NeedsAdvance(latest))
            {
                try
                {
                    await publication!.Task.WaitAsync(TimeSpan.FromSeconds(1), cancellationToken).ConfigureAwait(false);
                }
                catch (TimeoutException) { }
                if (publication!.Task.IsCompletedSuccessfully)
                {
                    SearchViewInfo? updated = Cache.Get(viewId, cancellationToken);
                    if (updated == null) return null;
                    latest = updated;
                }
            }
            // A publication can create the first matching directory while this
            // read is waiting. Replay against that observed prefix before
            // returning it, especially when Complete will stop client polling.
            if (ReplayDirectoryObservations(viewId, cancellationToken))
            {
                latest = Cache.Get(viewId, cancellationToken);
                if (latest == null) return null;
            }
            return new(ToDto(latest), latest.Revision > afterRevision);
        }
        finally
        {
            if (waitForChange)
            {
                ViewPublished -= Published;
                persistence.SearchSourceChanged -= SourceChanged;
                if (liveSession != null)
                {
                    liveSession.ResultsAdded -= LiveChanged;
                    liveSession.SearchCompleted -= LiveChanged;
                }
            }
        }
    }

    private bool ReplayDirectoryObservations(Guid viewId, CancellationToken cancellationToken)
    {
        SearchViewCache repository = Cache;
        bool changed = false;
        foreach (SearchDirectoryObservation observation in repository.ReadUnappliedDirectoryObservations(viewId, cancellationToken))
        {
            try
            {
                SearchViewInfo? view = repository.Get(viewId, cancellationToken);
                if (view == null)
                    return changed;
                bool newerSourceFile = repository.GetSnapshot(viewId, view.Revision, cancellationToken)?.HasNewerDirectorySourceFile(observation.DirectoryRef, observation.SourceRevision, cancellationToken) == true;
                PeerDirectorySnapshot snapshot = newerSourceFile && observation.Snapshot.IsComplete
                    ? new PeerDirectorySnapshot(
                        observation.Snapshot.Identity,
                        observation.Snapshot.Files,
                        isComplete: false)
                    : observation.Snapshot;
                ProjectedFileCandidate[] projected = ProjectRetrievedDirectoryFiles(
                    snapshot,
                    observation.PeerObservation,
                    view.ConsumedSequence,
                    view.Definition);
                SearchViewDirectoryPublishResult published = repository.PublishRetrievedDirectory(viewId, observation.DirectoryRef, snapshot, projected, observation.PeerObservation, cancellationToken, existingObservationId: observation.Id);
                if (published.View.Revision > view.Revision)
                {
                    changed = true;
                    NotifyPublished(published.View);
                }
                replayFailureLogged.TryRemove((viewId, observation.Id), out _);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception exception)
            {
                if (replayFailureLogged.TryAdd((viewId, observation.Id), 0))
                    ServerLogMessages.SearchViewRetrievalReplayFailed(
                        logger, exception, viewId, observation.Id);
            }
        }
        return changed;
    }

    internal static string FingerprintDirectoryRetrieval(Guid viewId, long revision, PeerDirectoryRefDto directory)
        => SubmissionFingerprint.Create("search-view-directory-retrieval", new { ViewId = viewId, Revision = revision, Directory = directory });

    public async Task<JobSummaryDto?> StartDirectoryRetrievalAsync(
        Guid viewId,
        RetrieveSearchViewDirectoryRequestDto request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.Revision < 0)
            throw new ArgumentOutOfRangeException(nameof(request.Revision));
        ArgumentNullException.ThrowIfNull(request.Directory);
        if (string.IsNullOrEmpty(request.Directory.Ref))
            throw new ArgumentException("The search-view directory ref is required.");
        if (request.IdempotencyKey == Guid.Empty)
            throw new ArgumentException("A non-empty idempotency key is required.");

        var exactIdentity = new PeerDirectoryIdentity(
            request.Directory.Username,
            request.Directory.FolderPath);
        exactIdentity.RequireAdvertisedFolder();
        string fingerprint = FingerprintDirectoryRetrieval(
            viewId,
            request.Revision,
            request.Directory);
        return await commits.ExecuteAsync(
            request.IdempotencyKey,
            fingerprint,
            async operationToken =>
            {
                // An accepted retry is resolved by its durable receipt before
                // consulting the temporary issuing View. Only new work needs
                // revision membership and the source projection definition.
                SearchViewCache repository = Cache;
                var reviewed = repository.GetSnapshot(viewId, request.Revision, operationToken)
                    ?? throw new KeyNotFoundException("The search-view revision was not found.");
                var sourceView = reviewed.View;
                SearchViewDirectoryFilePage? membership = reviewed.GetDirectoryFiles(
                    request.Directory.Ref, after: null, limit: 1, operationToken);
                if (membership == null)
                    throw new KeyNotFoundException("The directory is not in the issuing Search View revision.");
                if (!StringComparer.Ordinal.Equals(membership.Username, exactIdentity.Username)
                    || !StringComparer.Ordinal.Equals(membership.FolderPath, exactIdentity.FolderPath))
                {
                    throw new ArgumentException(
                        "The exact peer-directory identity does not match the search-view ref.");
                }
                if (membership.Items.Count == 0)
                {
                    throw new InvalidDataException(
                        "The search-view directory has no retained child observation.");
                }

                SearchProjectionInput peerObservation = membership.Items[0].File.Input;
                JobSummaryDto? job = await supervisor.StartSearchViewDirectoryRetrievalAsync(
                    sourceView.SourceJobId,
                    exactIdentity,
                    (snapshot, publishToken) =>
                    {
                        ProjectedFileCandidate[] projected = ProjectRetrievedDirectoryFiles(
                            snapshot,
                            peerObservation,
                            sourceView.ConsumedSequence,
                            sourceView.Definition);
                        SearchViewDirectoryPublishResult published = repository.PublishRetrievedDirectory(viewId, request.Directory.Ref, snapshot, projected, peerObservation, publishToken);
                        NotifyPublished(published.View);
                        return published.NewFileCount;
                    },
                    request.IdempotencyKey,
                    fingerprint,
                    operationToken).ConfigureAwait(false);
                return job ?? throw new KeyNotFoundException("The search source job was not found.");
            },
            cancellationToken).ConfigureAwait(false);
    }

    private async Task RunWorkerAsync(CancellationToken cancellationToken)
    {
        // Cleanup must also run when no reader requests more results. Queue it on
        // the projection owner so releasing kernels cannot race their use.
        using ITimer cleanup = clock.CreateTimer(_ => Schedule(Guid.Empty, observation: true),
            null, CleanupInterval, CleanupInterval);
        try
        {
            await foreach (Guid viewId in work.Reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
            {
                // Explicit reads request one batch. An observation requests catch-up
                // until idle; queued observation work is discarded after cancellation.
                pending.TryRemove(viewId, out _);
                bool explicitlyRequested = requested.TryRemove(viewId, out _);
                if (viewId == Guid.Empty)
                {
                    ReleaseIdleKernels();
                    await ForgetDeletedSearchesAsync(cancellationToken).ConfigureAwait(false);
                    continue;
                }
                if (!explicitlyRequested && !Cache.IsObserved(viewId)) continue;
                RuntimeView? runtime = null;
                try
                {
                    runtime = runtimes.GetValueOrDefault(viewId)
                        ?? await RestoreRequestedAsync(viewId, cancellationToken).ConfigureAwait(false);
                    if (runtime != null) await ProcessAsync(runtime, explicitlyRequested, cancellationToken).ConfigureAwait(false);

                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
                catch (Exception exception)
                {
                    // Its client released or let go of the view while it was being projected.
                    if (runtime != null && Cache.Peek(viewId, cancellationToken) == null)
                    {
                        runtimes.TryRemove(viewId, out _);
                        runtime.PublicationTimer?.Dispose();
                    }
                    else if (runtime != null) Fail(runtime, exception, cancellationToken);
                    else
                    {
                        ServerLogMessages.SearchViewRestoreFailed(logger, exception, viewId);
                        var stored = Cache.Peek(viewId, cancellationToken);
                        if (stored != null) CompleteUnrestorable(Cache, stored, cancellationToken);
                    }
                }
                finally
                {
                    if (runtime != null && !Cache.IsObserved(viewId)) runtime.Source.ReleaseLiveInputs();
                }
            }
        }
        finally
        {
            while (work.Reader.TryRead(out _)) { }
        }
    }

    /// <summary>
    /// A view with every result of a finished search, for a caller that reads it once and releases it. Null when
    /// the search is gone. A view that does not complete is given up, so that it holds up nothing else.
    /// </summary>
    public async Task<SearchViewSummaryDto?> CreateCompleteAsync(Guid sourceJobId, CancellationToken cancellationToken)
    {
        var view = await CreateAsync(sourceJobId, new CreateSearchViewRequestDto(), cancellationToken).ConfigureAwait(false);
        if (view is not { ViewId: var viewId }) return null;
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(TimeSpan.FromSeconds(30));
        try
        {
            while (view is { IsComplete: false })
                view = (await GetUpdatesAsync(viewId, view.Revision, waitForChange: true, limit.Token).ConfigureAwait(false))?.Summary;
            return view;
        }
        catch (OperationCanceledException exception) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException($"The results of search {sourceJobId} took too long to prepare.", exception);
        }
        finally { if (view is not { IsComplete: true }) Release(viewId); }
    }

    /// <summary>Drops a view that was built to be read once, without waiting for it to expire.</summary>
    public void Release(Guid viewId)
    {
        Cache.Remove(viewId);
        if (runtimes.TryRemove(viewId, out RuntimeView? runtime)) runtime.PublicationTimer?.Dispose();
    }

    private void ReleaseIdleKernels()
    {
        Cache.PruneExpired();
        recentResults.ReleaseIdle(IdleKernelRetention);
        DateTimeOffset now = clock.GetUtcNow();
        // Only the projection worker uses these working kernels. Keep published
        // immutable snapshots in the temporary store and lightweight definitions here, not idle result graphs.
        foreach (RuntimeView runtime in runtimes.Values)
        {
            if (!Cache.IsActive(runtime.ViewId))
            {
                runtimes.TryRemove(runtime.ViewId, out _);
                runtime.PublicationTimer?.Dispose();
            }
            else if (now - runtime.LastUsedAt >= IdleKernelRetention)
            {
                runtime.Kernel = null;
                runtime.UnpublishedUsernames.Clear();
            }
        }
        foreach (var key in replayFailureLogged.Keys)
            if (!Cache.IsActive(key.ViewId)) replayFailureLogged.TryRemove(key, out _);
    }

    /// <summary>Drops the retrieved folders of searches that jobs were deleted or pruned with since the last look.</summary>
    internal async Task ForgetDeletedSearchesAsync(CancellationToken cancellationToken)
    {
        long removals = persistence.JobRemovalVersion;
        if (removals == checkedJobRemovals) return;
        try
        {
            foreach (Guid sourceJobId in Cache.SearchesWithRetrievedFolders)
            {
                if (supervisor.GetSearchViewSource(sourceJobId) != null) continue;
                PersistedSearchMetadata? metadata = persistence.SearchHistory is { } history
                    ? await history.GetMetadataAsync(sourceJobId, cancellationToken).ConfigureAwait(false) : null;
                if (metadata is null or { ResultPersistenceState: "Pruned" }) Cache.ForgetDirectoryObservations(sourceJobId);
            }
            checkedJobRemovals = removals;
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            // Nothing is lost but memory; the next cleanup looks again.
            logger.LogDebug(exception, "Could not check which searches with retrieved folders were deleted");
        }
    }

    private void RequestAdvance(SearchViewInfo view)
    {
        if (NeedsAdvance(view)) Schedule(view.Id);
    }

    private static bool NeedsAdvance(SearchViewInfo view)
        => !view.IsComplete;

    private async Task ProcessAsync(
        RuntimeView runtime,
        bool explicitlyRequested,
        CancellationToken cancellationToken)
    {
        runtime.LastUsedAt = clock.GetUtcNow();
        if (runtime.Kernel == null)
        {
            SearchViewInfo? stored = Cache.Peek(runtime.ViewId, cancellationToken);
            if (stored == null)
            {
                runtimes.TryRemove(runtime.ViewId, out _);
                runtime.PublicationTimer?.Dispose();
                return;
            }
            runtime.Kernel = await RebuildKernelAsync(runtime.Source, runtime.Projection,
                runtime.Settings, stored, cancellationToken, runtime.PeerFailureCounts, runtime.Retrieved).ConfigureAwait(false);
        }
        SearchViewKernel kernel = runtime.Kernel;
        // Catch-up never depends on a client poll. Coalesce sparse live arrivals
        // to the display cadence instead of publishing an index per response.
        // Coalesce those inputs before mapping/evaluating them; first pages,
        // existing backlogs and completion remain immediate. No worker is held
        // while waiting, and an unobserved timer wakeup does no projection work.
        if (!explicitlyRequested && runtime.HasPublishedResults && !runtime.CatchingUp
            && runtime.LastPublicationTimestamp is { } lastPublished
            && runtime.Source.IsSparseAndLive(kernel.ConsumedSequence, ProjectionBatchSize))
        {
            TimeSpan remaining = PublicationInterval - clock.GetElapsedTime(lastPublished);
            if (remaining > TimeSpan.Zero)
            {
                ScheduleAfter(runtime, remaining);
                return;
            }
        }
        runtime.PublicationTimer?.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        long projectionStarted = Stopwatch.GetTimestamp();
        // Live searches benefit from a small first publication. Completed
        // sources use the normal bounded batch: readers need the final view,
        // so a tiny initial prefix only adds a read and an index publication.
        bool initialPublication = kernel.ConsumedSequence == 0;
        int batchSize = initialPublication && runtime.Source.CanReceiveInputs
            ? Math.Min(InitialProjectionBatchSize, ProjectionBatchSize) : ProjectionBatchSize;
        using var preparation = ProjectionActivities.StartActivity("advance");
        preparation?.SetTag("view.id", runtime.ViewId);
        preparation?.SetTag("initial", initialPublication);
        SourceBatch batch;
        using (ProjectionActivities.StartActivity("source-read"))
            batch = await runtime.Source.ReadAsync(
                kernel.ConsumedSequence, batchSize, cancellationToken).ConfigureAwait(false);
        preparation?.SetTag("input.count", batch.Items.Count);
        bool complete = batch.IsComplete;
        if (batch.Items.Count == 0 && !complete)
        {
            runtime.CatchingUp = false;
            if (runtime.UnpublishedUsernames.Count == 0) return;
        }
        SearchViewKernelUpdate update;
        using (ProjectionActivities.StartActivity("kernel"))
            update = kernel.Apply(batch.Items, batch.SourceRevision, complete);
        // Projection time excludes publication into the immutable read store.
        runtime.ProjectionDuration += Stopwatch.GetElapsedTime(projectionStarted);
        runtime.CatchingUp = batch.Items.Count == batchSize;
        // Filtered arrivals and not-yet-eligible groups change only counters.
        // Keep consuming them, but publish counters at the display cadence.
        // The kernel owns cumulative source counters; retain only peer names until the
        // next publication. First rows, completion and explicit reads bypass it.
        TimeSpan publicationDelay = runtime.LastPublicationTimestamp is { } lastPublication
            ? PublicationInterval - clock.GetElapsedTime(lastPublication) : TimeSpan.Zero;
        if (!explicitlyRequested && !complete && !update.HasProjectionChanges
            && publicationDelay > TimeSpan.Zero)
        {
            runtime.UnpublishedUsernames.UnionWith(update.ObservedUsernames ?? []);
            if (runtime.CatchingUp) Schedule(runtime.ViewId, observation: true);
            else ScheduleAfter(runtime, publicationDelay);
            return;
        }
        if (runtime.UnpublishedUsernames.Count > 0)
        {
            runtime.UnpublishedUsernames.UnionWith(update.ObservedUsernames ?? []);
            update = update with { ObservedUsernames = runtime.UnpublishedUsernames.ToArray() };
        }
        long publicationStarted = Stopwatch.GetTimestamp();
        SearchViewInfo published = Cache.Publish(runtime.ViewId, update, batch.RetentionState, cancellationToken);
        runtime.PublicationDuration += Stopwatch.GetElapsedTime(publicationStarted);
        runtime.LastPublicationTimestamp = clock.GetTimestamp();
        runtime.UnpublishedUsernames.Clear();
        Volatile.Write(ref runtime.PublishedRevision, published.Revision);
        runtime.HasPublishedResults = published.Counters.TopLevelItemCount > 0;
        NotifyPublished(published);
        if (complete)
        {
            runtimes.TryRemove(runtime.ViewId, out _);
            runtime.PublicationTimer?.Dispose();
            ServerLogMessages.SearchViewCompleted(
                logger,
                runtime.ViewId,
                published.RetentionState,
                runtime.Lifetime.ElapsedMilliseconds,
                published.Revision,
                published.Counters.PublicFileCount,
                published.Counters.LockedFileCount,
                published.Counters.ProjectedFileCount);
            ServerLogMessages.SearchViewCompletionTiming(
                logger, runtime.ViewId,
                (long)runtime.ProjectionDuration.TotalMilliseconds,
                (long)runtime.PublicationDuration.TotalMilliseconds);
        }
        else if (batch.Items.Count == batchSize && Cache.IsObserved(runtime.ViewId))
            Schedule(runtime.ViewId, observation: true);
    }

    private void ScheduleAfter(RuntimeView runtime, TimeSpan delay)
    {
        runtime.PublicationTimer ??= clock.CreateTimer(
            _ => Schedule(runtime.ViewId, observation: true), null,
            Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        runtime.PublicationTimer.Change(delay, Timeout.InfiniteTimeSpan);
    }

    private void Fail(RuntimeView runtime, Exception exception, CancellationToken cancellationToken)
    {
        runtimes.TryRemove(runtime.ViewId, out _);
        runtime.PublicationTimer?.Dispose();
        ServerLogMessages.SearchViewProjectionFailed(logger, exception, runtime.ViewId);
        try
        {
            // Failed publication leaves the previous immutable snapshot intact.
            // Finish from that prefix without accepting partially staged rows.
            SearchViewInfo current = Cache.Peek(runtime.ViewId, cancellationToken)
                ?? throw new KeyNotFoundException("The search view was not found.");
            var terminal = new SearchViewKernelUpdate(
                current.SourceRevision, current.ConsumedSequence, true, current.Counters.Source, []);
            SearchViewInfo published = Cache.Publish(runtime.ViewId, terminal, "Incomplete", cancellationToken);
            NotifyPublished(published);
        }
        catch (Exception terminalException) when (!cancellationToken.IsCancellationRequested)
        {
            ServerLogMessages.SearchViewIncompleteStateFailed(
                logger,
                terminalException,
                runtime.ViewId);
        }
    }

    private void NotifyPublished(SearchViewInfo view)
    {
        foreach (Action<SearchViewInfo> observer in Delegate.EnumerateInvocationList(ViewPublished))
        {
            try
            {
                observer(view);
            }
            catch (Exception exception)
            {
                ServerLogMessages.SearchViewObserverFailed(
                    logger,
                    exception,
                    view.Id,
                    view.Revision);
            }
        }
    }

    private void Schedule(Guid viewId, bool observation = false)
    {
        if (!observation) requested.TryAdd(viewId, 0);
        if (!pending.TryAdd(viewId, 0)) return;
        if (!work.Writer.TryWrite(viewId)) pending.TryRemove(viewId, out _);
    }

    private async Task<RuntimeView?> RestoreRequestedAsync(Guid viewId, CancellationToken cancellationToken)
    {
        SearchViewCache repository = Cache;
        SearchViewInfo? stored = repository.Peek(viewId, cancellationToken);
        if (stored == null) return null;
        if (stored.IsComplete) return null;
        var definition = stored.Definition.Source;
        var projection = stored.Definition.Projection;
        RuntimeSource? source = await CreateStoredSourceAsync(stored.SourceJobId, definition, projection, cancellationToken)
            .ConfigureAwait(false);
        if (source == null)
        {
            CompleteUnrestorable(repository, stored, cancellationToken);
            return null;
        }
        SearchSettings settings = stored.Definition.ResolveSettings();
        IReadOnlyDictionary<string, int> peerFailures = supervisor.GetSearchViewSource(stored.SourceJobId)?.PeerFailureCounts
            ?? new Dictionary<string, int>(StringComparer.Ordinal);
        var runtime = new RuntimeView(stored, source, projection, settings, peerFailures,
            repository.GetDirectoryObservations(stored.SourceJobId), clock.GetUtcNow());
        runtimes.TryAdd(stored.Id, runtime);
        return runtime;
    }

    private void CompleteUnrestorable(SearchViewCache repository, SearchViewInfo stored, CancellationToken cancellationToken)
    {
        try
        {
            var terminal = new SearchViewKernelUpdate(
                stored.SourceRevision,
                stored.ConsumedSequence,
                true,
                stored.Counters.Source,
                []);
            SearchViewInfo published = repository.Publish(stored.Id, terminal, "Incomplete", cancellationToken);
            NotifyPublished(published);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            ServerLogMessages.SearchViewRestorePublicationFailed(
                logger,
                exception,
                stored.Id);
        }
    }

    private async Task<RuntimeSource?> CreateStoredSourceAsync(
        Guid sourceJobId,
        SearchDefinition definition,
        SearchViewProjectionDefinition projection,
        CancellationToken cancellationToken)
    {
        if (ObservationSession(sourceJobId, supervisor, persistence) != null)
            return new ObservedSource(sourceJobId, supervisor, persistence, recentResults);
        if (persistence.SearchHistory == null)
            return null;
        await persistence.WaitForJobHandoffAsync(sourceJobId, cancellationToken)
            .ConfigureAwait(false);
        PersistedSearchMetadata? metadata = await persistence.SearchHistory.GetMetadataAsync(
            sourceJobId,
            cancellationToken).ConfigureAwait(false);
        return metadata == null
            ? null
            : new HistoricalSource(
                persistence.SearchHistory,
                metadata,
                definition,
                projection,
                recentResults);
    }

    private async Task<SearchViewKernel> RebuildKernelAsync(
        RuntimeSource source,
        SearchViewProjectionDefinition projection,
        SearchSettings settings,
        SearchViewInfo stored,
        CancellationToken cancellationToken,
        IReadOnlyDictionary<string, int> peerFailures,
        IReadOnlyList<RetrievedSearchDirectory> retrieved)
    {
        var kernel = new SearchViewKernel(
            projection,
            settings,
            peerFailures,
            retainProjectedRows: false,
            deduplicateInputs: false,
            retrievedDirectories: retrieved);
        while (kernel.ConsumedSequence < stored.ConsumedSequence)
        {
            SourceBatch batch = await source.ReadAsync(
                kernel.ConsumedSequence,
                ProjectionBatchSize,
                cancellationToken).ConfigureAwait(false);
            SearchProjectionInput[] prefix = batch.Items
                .Where(item => item.Sequence <= stored.ConsumedSequence)
                .ToArray();
            if (prefix.Length == 0)
            {
                throw new InvalidDataException(
                    "The retained Search View source no longer contains its durable observed prefix.");
            }
            kernel.Apply(prefix, stored.SourceRevision, isComplete: false);
        }
        if (kernel.ConsumedSequence != stored.ConsumedSequence)
            throw new InvalidDataException("The Search View durable sequence boundary is invalid.");
        return kernel;
    }

    private async Task<RuntimeSource?> CreateHistoricalSourceAsync(
        Guid sourceJobId,
        CreateSearchViewRequestDto request,
        CancellationToken cancellationToken)
    {
        if (persistence.SearchHistory == null || persistence.JobHistory == null)
            return null;
        await persistence.WaitForJobHandoffAsync(sourceJobId, cancellationToken)
            .ConfigureAwait(false);
        PersistedSearchMetadata? metadata = await persistence.SearchHistory
            .GetMetadataAsync(sourceJobId, cancellationToken).ConfigureAwait(false);
        PersistedJob? job = await persistence.JobHistory.GetJobAsync(
            sourceJobId,
            cancellationToken).ConfigureAwait(false);
        if (metadata == null || job == null)
            return null;
        SearchDefinition definition = await HistoricalJobDtoMapper.SearchDefinitionAsync(
            persistence.Submissions,
            job,
            RetainedJobPayloadCodec.Read(job),
            cancellationToken).ConfigureAwait(false);
        SearchViewProjectionDefinition projection = ResolveProjection(
            definition,
            request);
        return new HistoricalSource(
            persistence.SearchHistory,
            metadata,
            definition,
            projection,
            recentResults);
    }

    private static SearchViewProjectionDefinition ResolveProjection(
        SearchDefinition definition,
        CreateSearchViewRequestDto request)
    {
        SearchViewProjectionKind kind = request.Kind ?? definition.DefaultProjection switch
        {
            SearchDefaultProjectionKind.GenericFile => SearchViewProjectionKind.GenericDirectories,
            SearchDefaultProjectionKind.Track => definition.GroupResults
                ? SearchViewProjectionKind.TrackGroups : SearchViewProjectionKind.Files,
            SearchDefaultProjectionKind.Album => definition.GroupResults
                ? SearchViewProjectionKind.AlbumGroups : SearchViewProjectionKind.AlbumDirectories,
            _ => throw new ArgumentOutOfRangeException(),
        };
        // A search can be viewed in any mode. Between the music modes a query keeps each
        // field's meaning. A File Search's free text is the title or album, as in a simple
        // search, and a music search viewed as files is only its text: no artist, no length.
        bool asFiles = kind == SearchViewProjectionKind.GenericDirectories
            && definition.DefaultProjection != SearchDefaultProjectionKind.GenericFile;
        SongQuery? song = request.SongQuery != null ? JobRequestMapper.ToSongQuery(request.SongQuery)
            : asFiles ? new SongQuery { Title = definition.NetworkQuery }
            : definition.FileQuery?.ToQuery();
        AlbumQuery? album = request.AlbumQuery == null
            ? definition.AlbumQuery?.ToQuery()
            : JobRequestMapper.ToAlbumQuery(request.AlbumQuery);
        if (kind is SearchViewProjectionKind.Files
            or SearchViewProjectionKind.GenericDirectories
            or SearchViewProjectionKind.TrackGroups)
            song ??= album?.ToSongQuery() ?? new SongQuery { Title = definition.NetworkQuery };
        if (kind is SearchViewProjectionKind.AlbumDirectories or SearchViewProjectionKind.AlbumGroups)
            album ??= song != null && definition.DefaultProjection == SearchDefaultProjectionKind.Track
                ? AlbumQuery.ForSong(song) : new AlbumQuery { Album = definition.NetworkQuery };
        var resolved = new SearchViewProjectionDefinition(
            kind,
            song,
            album,
            request.IncludeFullResults,
            request.FilterText,
            request.SortOrder ?? SearchViewSortOrder.Relevance,
            request.KeepVisibleFiles?.Select(file => new PeerFileIdentity(file.Username, file.Filename)).ToArray());
        resolved.Validate();
        return resolved;
    }

    private static ProjectedFileCandidate[] ProjectRetrievedDirectoryFiles(
        PeerDirectorySnapshot snapshot,
        SearchProjectionInput peerObservation,
        long sequenceBase,
        SearchViewDefinition view)
    {
        var projection = view.Projection;
        var definition = view.Source;
        AlbumQuery album = projection.AlbumQuery
            ?? definition.AlbumQuery?.ToQuery()
            ?? new AlbumQuery();
        SongQuery query = projection.SongQuery ?? new SongQuery
        {
            Artist = album.Artist,
            Album = album.Album,
            URI = album.URI,
            ArtistMaybeWrong = album.ArtistMaybeWrong,
        };
        SearchSettings settings = view.ResolveSettings();
        var sorter = new IncrementalResultSorter(
            query,
            settings,
            new ConcurrentDictionary<string, int>(StringComparer.Ordinal),
            albumMode: projection.Kind is SearchViewProjectionKind.AlbumDirectories
                or SearchViewProjectionKind.AlbumGroups,
            requireFileSatisfies: projection.Kind == SearchViewProjectionKind.GenericDirectories
                && !projection.IncludeFullResults,
            ignoreStringSortConditions:
                projection.Kind == SearchViewProjectionKind.AlbumGroups,
            retainProjectedRows: false);
        return [.. sorter.AddRangeAndGetProjected(new RetrievedSearchDirectory(snapshot, peerObservation).Inputs(sequenceBase))];
    }

    private static SearchViewSummaryDto ToDto(SearchViewInfo view)
        => new(
            view.Id,
            view.SourceJobId,
            view.ProjectionKind,
            view.CreatedAtUtc,
            view.ExpiresAtUtc,
            view.Revision,
            view.SourceRevision,
            view.ConsumedSequence,
            view.IsComplete,
            ParseRetention(view.RetentionState),
            ToDto(view.Counters),
            view.SortOrder,
            view.Definition.Projection.FilterText);

    private static SearchViewRevisionDto ToDto(SearchViewRevision revision)
        => new(
            revision.ViewId,
            revision.Revision,
            revision.SourceRevision,
            revision.ConsumedSequence,
            revision.IsComplete,
            ParseRetention(revision.RetentionState),
            ToDto(revision.Counters));

    private static SearchViewCountersDto ToDto(SearchViewCounters counters)
        => new(
            counters.PublicFileCount,
            counters.LockedFileCount,
            counters.PublicBytes,
            counters.LockedBytes,
            counters.ObservedPeerCount,
            counters.ProjectedFileCount,
            counters.ProjectedPublicFileCount,
            counters.ProjectedLockedFileCount,
            counters.PreferredFileCount,
            counters.OtherFileCount,
            counters.TopLevelItemCount,
            counters.SelectableOptionCount,
            ToDto(counters.OtherMisses));

    private static SearchPreferenceMissesDto ToDto(SearchPreferenceMisses misses)
        => new(
            misses[SearchPreferenceCondition.Format],
            misses[SearchPreferenceCondition.Length],
            misses[SearchPreferenceCondition.Bitrate],
            misses[SearchPreferenceCondition.SampleRate],
            misses[SearchPreferenceCondition.BitDepth],
            misses[SearchPreferenceCondition.Title],
            misses[SearchPreferenceCondition.Artist],
            misses[SearchPreferenceCondition.Album],
            misses[SearchPreferenceCondition.Username],
            misses[SearchPreferenceCondition.ExcludeLocked]);

    private static SearchViewFileDto ToDto(SearchViewFile row)
        => new(
            row.Ref,
            row.Input.Visibility,
            row.PreferenceTier,
            row.NecessaryRejection,
            row.SatisfiedPreferredConditions.Select(condition => condition).ToArray(),
            row.ConfiguredPreferredConditions
                .Except(row.SatisfiedPreferredConditions)
                .Select(condition => condition)
                .ToArray(),
            row.Input.Username,
            row.Input.Filename,
            new PeerInfoDto(
                row.Input.HasFreeUploadSlot,
                row.Input.UploadSpeed,
                row.Input.QueueLength,
                row.Input.ObservedAtUtc),
            new FileMetadataDto(
                Utils.GetFileNameSlsk(row.Input.Filename),
                row.Input.Size,
                row.Input.Extension,
                row.Input.BitRate,
                row.Input.BitDepth,
                row.Input.SampleRate,
                row.Input.Length));

    private static SearchViewDirectoryDto ToDto(SearchViewDirectory row)
    {
        SearchViewFileDto best = ToDto(row.BestChild);
        ShareVisibility visibility = row switch
        {
            { PublicMatchingFileCount: > 0, LockedMatchingFileCount: > 0 }
                => ShareVisibility.Mixed,
            { PublicMatchingFileCount: > 0 } => ShareVisibility.Public,
            _ => ShareVisibility.Locked,
        };
        return new(
            row.Ref,
            row.Username,
            row.FolderPath,
            visibility,
            row.BestChild.PreferenceTier,
            row.BestChild.SatisfiedPreferredConditions.Select(condition => condition).ToArray(),
            row.PublicMatchingFileCount,
            row.LockedMatchingFileCount,
            row.PublicMatchingBytes,
            row.LockedMatchingBytes,
            row.RetrievedFileCount,
            row.RetrievedBytes,
            row.AudioFileCount,
            row.IsFullyRetrieved
                ? SearchViewDirectoryRetrievalState.Complete
                : row.RetrievedFileCount != null
                    ? SearchViewDirectoryRetrievalState.Incomplete
                    : SearchViewDirectoryRetrievalState.SearchResultsOnly,
            best.Peer,
            best);
    }

    private static SearchViewSubfolderTotalsDto[] ToDto(IReadOnlyList<SearchViewSubfolderTotals> folders)
        => folders.Select(folder => new SearchViewSubfolderTotalsDto(folder.RelativePath, folder.FileCount, folder.SizeBytes)).ToArray();

    private SearchViewDirectoryDto ToDtoWithInitialFiles(
        Guid viewId,
        long revision,
        SearchViewDirectory row,
        IReadOnlyDictionary<string, SearchViewDirectoryFilePreview> previews, SearchViewSnapshot? snapshot = null)
    {
        SearchViewDirectoryDto directory = ToDto(row) with { HasFilteredFiles = snapshot?.HasFilteredFiles(row) == true };
        if (!previews.TryGetValue(row.Ref, out SearchViewDirectoryFilePreview? preview))
            return directory;
        return directory with
        {
            InitialFiles = new SearchViewDirectoryFilePreviewDto(
                preview.Items.Select(item => new SearchViewDirectoryFileDto(
                    item.Ref, item.RelativePath, ToDto(item.File), snapshot?.DeepestFilteredFolder(row, item.File.Input.Filename))).ToArray(),
                cursors.DirectoryFiles(viewId, revision, row.Ref).Encode(preview.NextPosition),
                ToDto(preview.PartialSubfolders)),
        };
    }

    private static SearchViewTrackGroupDto ToDto(
        SearchViewTrackGroup row)
    {
        SongQuery query = row.Query;
        return new(
            row.Ref,
            ServerSnapshotMapper.ToSongQueryDto(query),
            row.ShareCount,
            row.SelectableOptionCount,
            row.OptionCount,
            ToDto(row.Representative));
    }

    private static SearchViewAlbumGroupDto ToDto(
        SearchViewAlbumGroup row)
    {
        AlbumQuery query = row.Query;
        return new(
            row.Ref,
            ServerSnapshotMapper.ToAlbumQueryDto(query),
            row.ShareCount,
            row.SelectableOptionCount,
            row.OptionCount,
            ToDto(row.Representative));
    }

    private static SearchViewRetentionState ParseRetention(string value)
        => Enum.TryParse(value, ignoreCase: true, out SearchViewRetentionState parsed)
            ? parsed
            : SearchViewRetentionState.Incomplete;

    private static CreateSearchViewRequestDto ToDto(
        SearchViewProjectionDefinition projection)
        => new(
            projection.Kind,
            projection.SongQuery == null
                ? null
                : ServerSnapshotMapper.ToSongQueryDto(projection.SongQuery),
            projection.AlbumQuery == null
                ? null
                : ServerSnapshotMapper.ToAlbumQueryDto(projection.AlbumQuery),
            projection.IncludeFullResults,
            FilterText: projection.FilterText,
            SortOrder: projection.SortOrder,
            KeepVisibleFiles: projection.KeepVisibleFiles?.Select(file => new FileCandidateRefDto(file.Username, file.Filename)).ToArray());

    private sealed class RuntimeView(
        SearchViewInfo stored, RuntimeSource source, SearchViewProjectionDefinition projection,
        SearchSettings settings, IReadOnlyDictionary<string, int> peerFailures,
        IReadOnlyList<RetrievedSearchDirectory> retrieved, DateTimeOffset lastUsedAt, SearchViewKernel? kernel = null)
    {
        public Guid ViewId { get; } = stored.Id;
        public RuntimeSource Source { get; } = source;
        public SearchViewProjectionDefinition Projection { get; } = projection;
        public SearchSettings Settings { get; } = settings;
        public IReadOnlyDictionary<string, int> PeerFailureCounts { get; } = peerFailures;
        // The folders retrieved when the view was created: a rebuilt kernel must project the same.
        public IReadOnlyList<RetrievedSearchDirectory> Retrieved { get; } = retrieved;
        public long PublishedRevision = stored.Revision;
        public SearchViewKernel? Kernel { get; set; } = kernel;
        public DateTimeOffset LastUsedAt { get; set; } = lastUsedAt;
        public Stopwatch Lifetime { get; } = Stopwatch.StartNew();
        public TimeSpan ProjectionDuration { get; set; }
        public TimeSpan PublicationDuration { get; set; }
        public long? LastPublicationTimestamp { get; set; }
        public bool CatchingUp { get; set; }
        public bool HasPublishedResults { get; set; } = stored.Counters.TopLevelItemCount > 0;
        public ITimer? PublicationTimer { get; set; }
        public HashSet<string> UnpublishedUsernames { get; } = new(StringComparer.Ordinal);
    }

    private abstract class RuntimeSource
    {
        public virtual bool CanReceiveInputs => false;
        public abstract Task<SourceBatch> ReadAsync(long afterSequence, int limit, CancellationToken cancellationToken);
        public virtual bool IsSparseAndLive(long afterSequence, int batchSize) => false;
        public virtual void ReleaseLiveInputs() { }
    }

    private static SearchSession? ObservationSession(Guid jobId, EngineSupervisor supervisor, PersistenceCoordinator persistence)
    {
        SearchSession? live = supervisor.GetRuntimeJob<Job>(jobId)?.SearchObservationSession;
        return persistence.GetRetiringSearchSource(jobId)?.Session ?? live;
    }

    // Active catch-up may reuse the original immutable inputs after Core retires.
    // Demand owns this reference, not the idle kernel: last-reader disposal and
    // one-shot worker completion release it without retaining another input copy.
    private sealed class ObservedSource(Guid jobId, EngineSupervisor supervisor, PersistenceCoordinator persistence,
        RecentSearchResults recent) : RuntimeSource
    {
        private SearchSession? liveInputs;
        public override bool CanReceiveInputs => ObservationSession(jobId, supervisor, persistence)?.IsComplete == false;
        public override void ReleaseLiveInputs() => Interlocked.Exchange(ref liveInputs, null);

        public override bool IsSparseAndLive(long afterSequence, int batchSize)
        {
            SearchSession? session = ObservationSession(jobId, supervisor, persistence);
            return session != null && !session.IsComplete
                && (long)session.PublicFileCount + session.LockedFileCount - afterSequence < batchSize;
        }

        public override async Task<SourceBatch> ReadAsync(long afterSequence, int limit, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var session = Volatile.Read(ref liveInputs) ?? ObservationSession(jobId, supervisor, persistence);
            if (session != null)
            {
                Interlocked.CompareExchange(ref liveInputs, session, null);
                var page = session.ReadProjectionPage(afterSequence, limit);
                return new(page.Items, page.Revision, page.IsComplete, page.IsComplete ? "Complete" : "Live");
            }
            var reader = persistence.SearchHistory
                ?? throw new KeyNotFoundException("The search observation source is unavailable.");
            return await ReadHistoryBatchAsync(reader, jobId, afterSequence, limit, cancellationToken, recent).ConfigureAwait(false);
        }
    }

    private sealed class HistoricalSource(
        ISearchHistoryReader reader,
        PersistedSearchMetadata metadata,
        SearchDefinition definition,
        SearchViewProjectionDefinition projection,
        RecentSearchResults recent) : RuntimeSource
    {
        public SearchDefinition Definition { get; } = definition;
        public SearchViewProjectionDefinition Projection { get; } = projection;

        public override Task<SourceBatch> ReadAsync(long afterSequence, int limit, CancellationToken cancellationToken)
            => ReadHistoryBatchAsync(reader, metadata.JobId, afterSequence, limit, cancellationToken, recent, metadata);
    }

    internal static async Task<SourceBatch> ReadHistoryBatchAsync(
        ISearchHistoryReader reader, Guid jobId,
        long afterSequence, int limit, CancellationToken cancellationToken, RecentSearchResults? recent = null,
        PersistedSearchMetadata? current = null)
    {
        if (recent?.Read(jobId, current, afterSequence, limit) is { } kept) return kept;
        // One bounded read owns metadata and rows from the same SQL snapshot.
        // Retained sources use durable facts; active readers use the Core session.
        PersistedSearchResultPage page = await reader.GetRawResultsAsync(
            jobId, afterSequence, limit, cancellationToken).ConfigureAwait(false)
            ?? throw new KeyNotFoundException("The retained search source was not found.");
        recent?.Keep(jobId, afterSequence, page);
        return ToSourceBatch(page, canReceiveInputs: false);
    }

    /// <summary>
    /// The rows of finished searches that views read lately. Each refinement, such as
    /// each change of the text filter, builds a new view from all of a search's rows;
    /// it reuses the ones the previous view read instead of reading them again. Only the
    /// projection worker reads sources, so only it uses this.
    /// </summary>
    internal sealed class RecentSearchResults(TimeProvider clock)
    {
        private readonly Dictionary<Guid, Entry> entries = [];

        private sealed class Entry(PersistedSearchMetadata metadata)
        {
            public PersistedSearchMetadata Metadata { get; } = metadata;
            public List<SearchProjectionInput> Rows { get; } = [];
            public bool Complete { get; set; }
            public DateTimeOffset LastUsedAt { get; set; }
        }

        /// <summary>Kept rows, unless <paramref name="current"/> shows the source changed since, such as by pruning.</summary>
        public SourceBatch? Read(Guid jobId, PersistedSearchMetadata? current, long afterSequence, int limit)
        {
            if (!entries.TryGetValue(jobId, out Entry? entry) || !entry.Complete) return null;
            if (current != null && current != entry.Metadata)
            {
                entries.Remove(jobId);
                return null;
            }
            entry.LastUsedAt = clock.GetUtcNow();
            List<SearchProjectionInput> rows = entry.Rows;
            int low = 0, high = rows.Count;
            while (low < high)
            {
                int middle = (low + high) / 2;
                if (rows[middle].Sequence <= afterSequence) low = middle + 1; else high = middle;
            }
            int count = Math.Min(limit, rows.Count - low);
            return ToSourceBatch(entry.Metadata, rows.GetRange(low, count),
                low + count < rows.Count ? rows[low + count - 1].Sequence : null, canReceiveInputs: false);
        }

        /// <summary>Keeps a page read in order from the start of a source whose rows no longer change.</summary>
        public void Keep(Guid jobId, long afterSequence, PersistedSearchResultPage page)
        {
            Entry? entry;
            if (!IsTerminalSource(page.Metadata) || page.Metadata.ResultPersistenceState == "Pruned") entry = null;
            else if (afterSequence == 0) entry = new(page.Metadata);
            else if (entries.TryGetValue(jobId, out entry) && (entry.Complete || entry.Metadata != page.Metadata
                || entry.Rows.Count == 0 || entry.Rows[^1].Sequence != afterSequence)) entry = null;
            if (entry == null)
            {
                entries.Remove(jobId);
                return;
            }
            entry.Rows.AddRange(page.Items);
            entry.Complete = page.NextSequence == null;
            entry.LastUsedAt = clock.GetUtcNow();
            entries[jobId] = entry;
        }

        public void ReleaseIdle(TimeSpan idle)
        {
            DateTimeOffset now = clock.GetUtcNow();
            foreach (var (jobId, entry) in entries)
                if (now - entry.LastUsedAt >= idle) entries.Remove(jobId);
        }

        public void Clear() => entries.Clear();
    }

    private static SourceBatch ToSourceBatch(PersistedSearchResultPage page, bool canReceiveInputs)
        => ToSourceBatch(page.Metadata, page.Items,
            page.NextSequence, canReceiveInputs);

    private static SourceBatch ToSourceBatch(PersistedSearchMetadata metadata,
        IReadOnlyList<SearchProjectionInput> inputs, long? nextSequence, bool canReceiveInputs)
        => new(inputs, checked((int)metadata.Revision),
            nextSequence == null && (!canReceiveInputs || IsTerminalSource(metadata)),
            !canReceiveInputs || IsTerminalSource(metadata) ? metadata.ResultPersistenceState : "Live");

    private static bool IsTerminalSource(PersistedSearchMetadata metadata)
        => metadata.IsComplete || metadata.ResultPersistenceState is "Interrupted" or "Pruned";

    internal sealed record SourceBatch(
        IReadOnlyList<SearchProjectionInput> Items,
        int SourceRevision,
        bool IsComplete,
        string RetentionState);

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        await StopAsync(CancellationToken.None).ConfigureAwait(false);
        lifetime.Dispose();
        foreach (RuntimeView runtime in runtimes.Values) runtime.PublicationTimer?.Dispose();
        runtimes.Clear();
        replayFailureLogged.Clear();
        pending.Clear();
        requested.Clear();
        recentResults.Clear();
        Cache.Clear();
    }
}
