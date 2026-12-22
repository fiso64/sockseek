using Sockseek.Core.Jobs;
using Sockseek.Core.Models;
using Sockseek.Core.Snapshots;
using Sockseek.Api;
using Sockseek.Server;

namespace Sockseek.Cli;

// TODO [LIFETIME]: Make the interactive coordinator disposable as part of CLI run-scope ownership.
// It owns a promptSemaphore today, while callers also start background RunUntilCompleteAsync work.
// Dispose should be coordinated with that background task and the tests that construct coordinators directly.
internal sealed class InteractiveCliCoordinator
{
    private readonly ICliBackend backend;
    private readonly CliSettings cliSettings;
    private readonly CancellationToken appToken;
    private readonly Func<InteractiveAlbumPromptRequest, Task<InteractiveModeManager.RunResult>>? promptOverride;
    private readonly TimeSpan pollInterval;
    private readonly SemaphoreSlim promptSemaphore = new(1, 1);
    private readonly HashSet<Guid> handledAlbumSearches = [];
    private readonly HashSet<Guid> handledManualSelections = [];
    private readonly Dictionary<Guid, InteractiveAlbumSession> interactiveAlbumSessions = [];
    private SubmissionOptionsDto? rootOptions;
    private bool interactiveEnabled;
    private bool skipRemainingNewAlbumPrompts;

    public InteractiveCliCoordinator(
        ICliBackend backend,
        CliSettings cliSettings,
        CancellationToken appToken,
        Func<InteractiveAlbumPromptRequest, Task<InteractiveModeManager.RunResult>>? promptOverride = null,
        TimeSpan? pollInterval = null)
    {
        this.backend = backend;
        this.cliSettings = cliSettings;
        this.appToken = appToken;
        this.promptOverride = promptOverride;
        this.pollInterval = pollInterval ?? TimeSpan.FromMilliseconds(150);
        interactiveEnabled = cliSettings.InteractiveMode;
    }

    public async Task<JobSummaryDto> StartAsync(
        ExtractJobDraftDto job, SubmissionOptionsDto? options = null, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        rootOptions = options;
        return await backend.SubmitJobAsync(job with
        {
            ResultDownloadBehavior = InteractiveDownloadBehavior(job.ResultDownloadBehavior),
        }, options, ct);
    }

    public async Task RunUntilCompleteAsync(Guid workflowId, CancellationToken ct = default)
    {
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            bool startedFollowUp = await ProcessWorkflowAsync(workflowId, ct);

            var workflow = await backend.GetWorkflowAsync(workflowId, ct);
            if (!startedFollowUp
                && interactiveAlbumSessions.Count == 0
                && (workflow?.Summary.State is ServerWorkflowState.Completed or ServerWorkflowState.Failed))
            {
                startedFollowUp = await ProcessWorkflowAsync(workflowId, ct);
                workflow = await backend.GetWorkflowAsync(workflowId, ct);
                if (!startedFollowUp
                    && interactiveAlbumSessions.Count == 0
                    && (workflow?.Summary.State is ServerWorkflowState.Completed or ServerWorkflowState.Failed))
                    return;
            }

            if (pollInterval > TimeSpan.Zero)
                await Task.Delay(pollInterval, ct);
        }
    }

    private async Task<bool> ProcessWorkflowAsync(Guid workflowId, CancellationToken ct)
    {
        bool startedFollowUp = false;
        var summaries = await GetWorkflowJobsAsync(workflowId, ct);

        foreach (var summary in summaries.OrderBy(job => job.Display.DisplayId))
        {
            ct.ThrowIfCancellationRequested();
            if (summary.Display.Kind == ServerJobKind.Search
                && IsCompleted(summary.Lifecycle.TerminalOutcome, summary.Lifecycle.SkipReason)
                && handledAlbumSearches.Add(summary.JobId))
            {
                await HandleCompletedSearchAsync(summary.JobId, ct);
                startedFollowUp = true;
            }

            if (summary.Lifecycle.LifecycleState == JobLifecycleState.AwaitingSelection
                && handledManualSelections.Add(summary.JobId))
            {
                if (summary.Display.Kind is ServerJobKind.Album or ServerJobKind.AlbumGroups)
                {
                    await HandleManualSelectionAsync(summary, ct);
                    startedFollowUp = true;
                }
            }

            if (summary.Display.Kind == ServerJobKind.Album
                && !IsActive(summary.Lifecycle.LifecycleState)
                && interactiveAlbumSessions.TryGetValue(summary.JobId, out var session))
            {
                interactiveAlbumSessions.Remove(summary.JobId);
                await HandleCompletedInteractiveAlbumAsync(summary, session, ct);
                startedFollowUp = true;
            }
        }

        return startedFollowUp;
    }

    private async Task<IReadOnlyList<JobSummaryDto>> GetWorkflowJobsAsync(Guid workflowId, CancellationToken ct)
        => await backend.GetJobsAsync(new JobQuery(null, null, null, workflowId, IncludeAll: true), ct);

    private async Task HandleCompletedSearchAsync(Guid searchJobId, CancellationToken ct)
    {
        var detail = await backend.GetJobDetailAsync(searchJobId, ct);
        if (detail?.Payload is not SearchJobPayloadDto search)
            return;

        if (!interactiveEnabled
            || search.AlbumQuery == null)
            return;

        var projection = await backend.GetFolderResultsAsync(
            searchJobId,
            new FolderSearchProjectionRequestDto(search.AlbumQuery, IncludeFiles: true),
            ct);
        var folders = projection?.Items.Select(CliSearchProjectionMapper.ToCore).ToList() ?? [];
        if (folders.Count == 0)
        {
            if (ConsoleInputManager.Reporter != null)
                ConsoleInputManager.Reporter.ReportSyntheticJobFailure(detail.Summary.Display.DisplayId, "AlbumJob", search.QueryText, "No matching results");
            return;
        }

        var promptJob = ToSearchJob(search);
        var session = new InteractiveAlbumSession(
            searchJobId,
            promptJob,
            search.AlbumQuery,
            folders,
            OptionsForWorkflow(detail.Summary.Display.WorkflowId),
            InteractiveAlbumResultKind.Folder);
        var outcome = await PromptForAlbumSelectionAsync(session, InteractiveAlbumPromptPurpose.NewAlbumPrompt, ct);
        if (outcome.Selection == null)
            return;

        await EnqueueInteractiveAlbumJobAsync(session, outcome.Selection, ct);
    }

    private async Task HandleManualSelectionAsync(JobSummaryDto summary, CancellationToken ct)
    {
        using var prompt = CancellationTokenSource.CreateLinkedTokenSource(ct);
        bool listening = true;
        void OnUpdate(DaemonClientUpdate update)
        {
            if (!update.ChangedJobs.Any(row => row.JobId == summary.JobId && IsCancelled(row.Lifecycle))) return;
            lock (prompt)
            {
                if (listening) prompt.Cancel();
            }
        }

        backend.StateUpdated += OnUpdate;
        try
        {
            if (summary.Display.Kind == ServerJobKind.Album)
                await HandleManualAlbumJobAsync(summary.JobId, prompt.Token);
            else
                await HandleManualAlbumGroupsJobAsync(summary.JobId, prompt.Token);
        }
        catch (OperationCanceledException) when (prompt.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            // The operator cancelled this job. The workflow may still have other albums to choose.
        }
        finally
        {
            backend.StateUpdated -= OnUpdate;
            lock (prompt) listening = false;
        }
    }

    private async Task HandleManualAlbumJobAsync(Guid albumJobId, CancellationToken ct)
    {
        var detail = await backend.GetJobDetailAsync(albumJobId, ct);
        if (IsCancelled(detail?.Summary.Lifecycle) || detail?.Payload is not AlbumJobPayloadDto album)
            return;

        var projection = await backend.GetFolderResultsAsync(
            albumJobId,
            new FolderSearchProjectionRequestDto(album.Query, IncludeFiles: true),
            ct);
        var folders = projection?.Items.Select(CliSearchProjectionMapper.ToCore).ToList() ?? [];
        var purpose = interactiveAlbumSessions.TryGetValue(albumJobId, out var session)
            ? InteractiveAlbumPromptPurpose.RetryAcceptedAlbumPrompt
            : InteractiveAlbumPromptPurpose.NewAlbumPrompt;

        if (session?.LastSelectedFolderKey is { } selectedFolderKey
            && folders.Any(folder => FolderKey(folder).Equals(selectedFolderKey, StringComparison.OrdinalIgnoreCase)))
        {
            // The selected folder is removed before a failed manual download returns to
            // AwaitingSelection. Seeing it here means the summary/projection still describes
            // the selection generation that was just resumed, so wait for a newer state.
            handledManualSelections.Remove(albumJobId);
            return;
        }

        if (folders.Count == 0)
        {
            if (ConsoleInputManager.Reporter != null)
                ConsoleInputManager.Reporter.ReportSyntheticJobFailure(detail.Summary.Display.DisplayId, "AlbumJob", detail.Summary.Display.QueryText ?? "", "No matching results");
            await backend.CompleteManualSelectionAsync(albumJobId, ct);
            return;
        }

        if (session == null)
        {
            session = new InteractiveAlbumSession(
                albumJobId,
                new AlbumJob(ToAlbumQuery(album.Query)) { ItemName = detail.Summary.Display.ItemName, Results = folders },
                album.Query,
                folders,
                OptionsForWorkflow(detail.Summary.Display.WorkflowId),
                InteractiveAlbumResultKind.Folder,
                answersJob: true);
        }
        else
        {
            session.Folders.Clear();
            session.Folders.AddRange(folders);
            if (session.PromptJob is AlbumJob promptAlbum)
                promptAlbum.Results = folders;
        }

        var outcome = interactiveEnabled
            ? await PromptForAlbumSelectionAsync(session, purpose, ct)
            : new InteractiveAlbumPromptOutcome(
                new InteractiveAlbumSelection(folders[0], RetrieveCurrentFolder: true, SkipTrackCountVerification: false),
                WasExplicitSkip: false);

        if (outcome.Selection == null)
        {
            if (outcome.WasExplicitSkip)
                await backend.SkipManualSelectionAsync(albumJobId, ct);
            else
                await backend.CompleteManualSelectionAsync(albumJobId, ct);
            return;
        }

        await EnqueueInteractiveAlbumJobAsync(session, outcome.Selection, ct);
    }

    private async Task HandleManualAlbumGroupsJobAsync(Guid albumGroupsJobId, CancellationToken ct)
    {
        var detail = await backend.GetJobDetailAsync(albumGroupsJobId, ct);
        if (IsCancelled(detail?.Summary.Lifecycle) || detail?.Payload is not AlbumGroupsJobPayloadDto albumGroups)
            return;

        var projection = await backend.GetAlbumGroupResultsAsync(
            albumGroupsJobId,
            new AlbumGroupProjectionRequestDto(albumGroups.Query, IncludeFolders: true),
            ct);

        var buckets = projection?.Items
            .Where(album => album.Folders is { Count: > 0 })
            .ToList() ?? [];

        if (buckets.Count == 0)
        {
            if (ConsoleInputManager.Reporter != null)
                ConsoleInputManager.Reporter.ReportSyntheticJobFailure(detail.Summary.Display.DisplayId, "AlbumGroupsJob", detail.Summary.Display.QueryText ?? "", "No matching results");
            await backend.CompleteManualSelectionAsync(albumGroupsJobId, ct);
            return;
        }

        var selectedAnyBucket = false;
        var skippedAnyBucket = false;

        foreach (var bucket in buckets)
        {
            var folders = bucket.Folders!.Select(CliSearchProjectionMapper.ToCore).ToList();
            var session = new InteractiveAlbumSession(
                albumGroupsJobId,
                new AlbumJob(ToAlbumQuery(bucket.Query)) { ItemName = bucket.ItemName, Results = folders },
                bucket.Query,
                folders,
                OptionsForWorkflow(detail.Summary.Display.WorkflowId),
                InteractiveAlbumResultKind.AlbumGroup,
                answersJob: true);

            var outcome = interactiveEnabled
                ? await PromptForAlbumSelectionAsync(session, InteractiveAlbumPromptPurpose.NewAlbumPrompt, ct)
                : new InteractiveAlbumPromptOutcome(
                    new InteractiveAlbumSelection(folders[0], RetrieveCurrentFolder: true, SkipTrackCountVerification: false),
                    WasExplicitSkip: false);

            if (outcome.Selection == null)
            {
                if (outcome.WasExplicitSkip)
                    skippedAnyBucket = true;
                continue;
            }

            selectedAnyBucket = true;
            await EnqueueInteractiveAlbumJobAsync(session, outcome.Selection, ct);
        }

        if (!selectedAnyBucket && skippedAnyBucket)
            await backend.SkipManualSelectionAsync(albumGroupsJobId, ct);
        else
            await backend.CompleteManualSelectionAsync(albumGroupsJobId, ct);
    }

    private async Task HandleCompletedInteractiveAlbumAsync(
        JobSummaryDto summary,
        InteractiveAlbumSession session,
        CancellationToken ct)
    {
        if (appToken.IsCancellationRequested)
            return;

        if (IsCompleted(summary.Lifecycle.TerminalOutcome, summary.Lifecycle.SkipReason))
            return;

        if (IsCancelled(summary.Lifecycle))
            return;

        if (session.LastSelectedFolderKey != null)
            session.ExcludedFolderKeys.Add(session.LastSelectedFolderKey);

        var outcome = await PromptForAlbumSelectionAsync(session, InteractiveAlbumPromptPurpose.RetryAcceptedAlbumPrompt, ct);
        if (outcome.Selection == null)
            return;

        await EnqueueInteractiveAlbumJobAsync(session, outcome.Selection, ct);
    }

    private async Task EnqueueInteractiveAlbumJobAsync(
        InteractiveAlbumSession session,
        InteractiveAlbumSelection selected,
        CancellationToken ct)
    {
        var selectedFolder = selected.Folder;
        session.LastSelectedFolderKey = FolderKey(selectedFolder);
        bool exactFiles = !selected.RetrieveCurrentFolder;
        var selectedFiles = !exactFiles
            ? null
            : selectedFolder.Files
                .Select(file => new FileCandidateRefDto(file.Candidate.Username, file.Candidate.Filename))
                .ToList();
        var selection = selected.SkipTrackCountVerification || exactFiles
            ? new AlbumFolderDownloadSelectionDto(
                selectedFiles,
                SkipTrackCountVerification: selected.SkipTrackCountVerification || exactFiles)
            : null;

        var request = new JobResultSelectionDto(
            Folder: new AlbumFolderRefDto(selectedFolder.Username, selectedFolder.FolderPath),
            FolderSelection: selection,
            AlbumQuery: session.Query,
            Options: session.Options);
        // A job that has stopped taking answers (closed, finished, or answered
        // elsewhere) gets the choice as a new download instead.
        var summary = ((session.AnswersJob ? await backend.ResumeSelectionAsync(session.SourceSearchJobId, request, ct) : null)
            ?? await backend.StartDownloadsAsync(session.SourceSearchJobId, request, ct))?.SingleOrDefault();

        if (summary == null)
            throw new InvalidOperationException("Failed to start interactive album download.");

        handledManualSelections.Remove(summary.JobId);
        interactiveAlbumSessions[summary.JobId] = session;
    }

    private async Task<InteractiveModeManager.RetrievedFolder> RunPromptRetrieveFolderAsync(InteractiveAlbumSession session, AlbumFolder folder, CancellationToken ct)
    {
        Printing.WriteLine($"RetrieveFolderJob: retrieving folder: {folder.FolderPath}", ConsoleColor.Gray, force: true);

        var payload = await backend.RetrieveFolderAndWaitAsync(
            session.SourceSearchJobId,
            new RetrieveFolderRequestDto(
                new AlbumFolderRefDto(folder.Username, folder.FolderPath),
                session.Query),
            ct);

        var retrievedFolder = folder;

        await RefreshRetrievedFolderAsync(session, retrievedFolder, ct);
        retrievedFolder.IsFullyRetrieved = true;
        return new InteractiveModeManager.RetrievedFolder(
            retrievedFolder,
            payload?.NewFilesFoundCount ?? 0);
    }

    private async Task RefreshRetrievedFolderAsync(InteractiveAlbumSession session, AlbumFolder folder, CancellationToken ct)
    {
        AlbumFolder? refreshed = session.ResultKind switch
        {
            InteractiveAlbumResultKind.Folder => await RefreshFolderProjectionAsync(session, folder, ct),
            InteractiveAlbumResultKind.AlbumGroup => await RefreshAlbumGroupProjectionAsync(session, folder, ct),
            _ => null,
        };

        if (refreshed == null)
            return;

        MergeFolderInPlace(folder, refreshed);
        var idx = session.Folders.FindIndex(candidate => FolderKey(candidate).Equals(FolderKey(folder), StringComparison.OrdinalIgnoreCase));
        if (idx >= 0)
            session.Folders[idx] = folder;
    }

    private async Task<AlbumFolder?> RefreshFolderProjectionAsync(InteractiveAlbumSession session, AlbumFolder folder, CancellationToken ct)
    {
        var projection = await backend.GetFolderResultsAsync(
            session.SourceSearchJobId,
            new FolderSearchProjectionRequestDto(session.Query, IncludeFiles: true),
            ct);
        return projection?.Items
            .Select(CliSearchProjectionMapper.ToCore)
            .FirstOrDefault(candidate => FolderKey(candidate).Equals(FolderKey(folder), StringComparison.OrdinalIgnoreCase));
    }

    private async Task<AlbumFolder?> RefreshAlbumGroupProjectionAsync(InteractiveAlbumSession session, AlbumFolder folder, CancellationToken ct)
    {
        var projection = await backend.GetAlbumGroupResultsAsync(
            session.SourceSearchJobId,
            new AlbumGroupProjectionRequestDto(session.Query, IncludeFolders: true),
            ct);
        return projection?.Items
            .SelectMany(album => album.Folders ?? [])
            .Select(CliSearchProjectionMapper.ToCore)
            .FirstOrDefault(candidate => FolderKey(candidate).Equals(FolderKey(folder), StringComparison.OrdinalIgnoreCase));
    }

    private static void MergeFolderInPlace(AlbumFolder target, AlbumFolder refreshed)
    {
        target.Files.Clear();
        target.Files.AddRange(refreshed.Files);
        target.IsFullyRetrieved = refreshed.IsFullyRetrieved;
    }

    private async Task<InteractiveAlbumPromptOutcome> PromptForAlbumSelectionAsync(
        InteractiveAlbumSession session,
        InteractiveAlbumPromptPurpose purpose,
        CancellationToken ct)
    {
        if (skipRemainingNewAlbumPrompts && purpose == InteractiveAlbumPromptPurpose.NewAlbumPrompt)
            return new InteractiveAlbumPromptOutcome(null, WasExplicitSkip: true);

        var availableFolders = session.Folders
            .Where(folder => !session.ExcludedFolderKeys.Contains(FolderKey(folder)))
            .ToList();

        if (availableFolders.Count == 0)
            return new InteractiveAlbumPromptOutcome(null, WasExplicitSkip: false);

        await promptSemaphore.WaitAsync(ct);
        try
        {
            InteractiveModeManager.RunResult result;
            if (promptOverride != null)
            {
                result = await promptOverride(new InteractiveAlbumPromptRequest(
                    session.PromptJob,
                    availableFolders,
                    session.RetrievedFolders,
                    session.FilterStr,
                    purpose)).WaitAsync(ct);
            }
            else
            {
                using var pause = ConsoleInputManager.PauseConsoleOutput();
                using var interaction = await ConsoleInputManager.AcquireConsoleInteractionAsync(ct);
                var interactive = new InteractiveModeManager(
                    session.PromptJob,
                    new JobList(),
                    availableFolders,
                    canRetrieve: true,
                    retrievedFolders: session.RetrievedFolders,
                    retrieveFolderCallback: async folder => await RunPromptRetrieveFolderAsync(session, folder, ct),
                    filterStr: session.FilterStr);

                result = await interactive.Run(ct);
            }

            session.FilterStr = result.FilterStr;
            if (result.Action == InteractiveModeManager.RunAction.ExitInteractiveMode)
            {
                interactiveEnabled = false;
                cliSettings.InteractiveMode = false;
            }

            if (result.Action == InteractiveModeManager.RunAction.SkipRemainingNewPrompts)
                skipRemainingNewAlbumPrompts = true;

            if (result.Action != InteractiveModeManager.RunAction.Accept
                && result.Action != InteractiveModeManager.RunAction.ExitInteractiveMode)
                return new InteractiveAlbumPromptOutcome(
                    null,
                    WasExplicitSkip: result.Action is InteractiveModeManager.RunAction.SkipCurrent or InteractiveModeManager.RunAction.SkipRemainingNewPrompts);

            if (result.Folder == null)
                return new InteractiveAlbumPromptOutcome(null, WasExplicitSkip: false);

            return new InteractiveAlbumPromptOutcome(
                new InteractiveAlbumSelection(result.Folder, result.RetrieveCurrentFolder, SkipTrackCountVerification: true),
                WasExplicitSkip: false);
        }
        finally
        {
            promptSemaphore.Release();
        }
    }

    private static SearchJob ToSearchJob(SearchJobPayloadDto payload)
    {
        var job = payload.AlbumQuery != null
            ? new SearchJob(new AlbumQuery
            {
                Artist = payload.AlbumQuery.Artist ?? "",
                Album = payload.AlbumQuery.Album ?? "",
                SearchHint = payload.AlbumQuery.SearchHint ?? "",
                URI = payload.AlbumQuery.Uri ?? "",
                ArtistMaybeWrong = payload.AlbumQuery.ArtistMaybeWrong,
            })
            : new SearchJob(new SongQuery
            {
                Artist = payload.SongQuery?.Artist ?? "",
                Title = payload.SongQuery?.Title ?? payload.QueryText,
                Album = payload.SongQuery?.Album ?? "",
                URI = payload.SongQuery?.Uri ?? "",
                Length = payload.SongQuery?.Length ?? -1,
                ArtistMaybeWrong = payload.SongQuery?.ArtistMaybeWrong ?? false,
            });

        return job;
    }

    internal static string FolderKey(AlbumFolder folder)
        => folder.Username + "\\" + folder.FolderPath;

    private static AlbumQuery ToAlbumQuery(AlbumQueryDto query) => new()
    {
        Artist = query.Artist ?? "",
        Album = query.Album ?? "",
        SearchHint = query.SearchHint ?? "",
        URI = query.Uri ?? "",
        ArtistMaybeWrong = query.ArtistMaybeWrong,
    };

    private static DownloadBehaviorPolicyDto InteractiveDownloadBehavior(DownloadBehaviorPolicyDto? existing)
        => existing == null
            ? new DownloadBehaviorPolicyDto(Album: DownloadBehavior.Manual, AlbumGroups: DownloadBehavior.Manual)
            : existing with { Album = DownloadBehavior.Manual, AlbumGroups = DownloadBehavior.Manual };

    private SubmissionOptionsDto OptionsForWorkflow(Guid workflowId)
        => (rootOptions ?? new SubmissionOptionsDto()) with { WorkflowId = workflowId };

    private static bool IsActive(JobLifecycleState state)
        => state != JobLifecycleState.Terminal;

    private static bool IsCompleted(JobTerminalOutcome outcome, JobSkipReason skipReason = JobSkipReason.None)
        => outcome == JobTerminalOutcome.Succeeded
            || (outcome == JobTerminalOutcome.Skipped && skipReason == JobSkipReason.AlreadyExists);

    // Another folder is not offered in place of one that the user cancelled or the daemon's stop cut off.
    private static bool IsCancelled(JobLifecycleFieldsDto? lifecycle)
        => lifecycle is { TerminalOutcome: JobTerminalOutcome.Cancelled } or { FailureReason: JobFailureReason.Interrupted };

    private enum InteractiveAlbumResultKind
    {
        Folder,
        AlbumGroup,
    }

    private sealed class InteractiveAlbumSession
    {
        public Guid SourceSearchJobId { get; }
        public Job PromptJob { get; }
        public AlbumQueryDto Query { get; }
        public List<AlbumFolder> Folders { get; }
        public SubmissionOptionsDto Options { get; }
        public InteractiveAlbumResultKind ResultKind { get; }
        /// <summary>The source job was waiting for this choice when the prompt opened.</summary>
        public bool AnswersJob { get; }
        public HashSet<string> ExcludedFolderKeys { get; } = new(StringComparer.OrdinalIgnoreCase);
        public HashSet<string> RetrievedFolders { get; } = new(StringComparer.OrdinalIgnoreCase);
        public string? FilterStr { get; set; }
        public string? LastSelectedFolderKey { get; set; }

        public InteractiveAlbumSession(
            Guid sourceSearchJobId,
            Job promptJob,
            AlbumQueryDto query,
            List<AlbumFolder> folders,
            SubmissionOptionsDto options,
            InteractiveAlbumResultKind resultKind,
            bool answersJob = false)
        {
            AnswersJob = answersJob;
            SourceSearchJobId = sourceSearchJobId;
            PromptJob = promptJob;
            Query = query;
            Folders = folders;
            Options = options;
            ResultKind = resultKind;
        }
    }
}

internal sealed record InteractiveAlbumPromptRequest(
    Job PromptJob,
    List<AlbumFolder> Folders,
    HashSet<string> RetrievedFolders,
    string? FilterStr,
    InteractiveAlbumPromptPurpose Purpose);

internal enum InteractiveAlbumPromptPurpose
{
    NewAlbumPrompt,
    RetryAcceptedAlbumPrompt,
}

internal sealed record InteractiveAlbumSelection(
    AlbumFolder Folder,
    bool RetrieveCurrentFolder,
    bool SkipTrackCountVerification);

internal sealed record InteractiveAlbumPromptOutcome(
    InteractiveAlbumSelection? Selection,
    bool WasExplicitSkip);
