using Sockseek.Api;
using System.Collections.Concurrent;
using Sockseek.Core.Jobs;
using Sockseek.Core.Models;
using Sockseek.Core.Services;
using Sockseek.Core.Settings;
using Sockseek.Core.Extractors;
using Sockseek.Core.Planning;

namespace Sockseek.Core.Transfers.Downloads;

/// <summary>A transfer whose file has arrived. It completes, or fails, once the file is placed.</summary>
internal sealed record ReceivedTransfer(
    Guid TransferId,
    int AttemptCount,
    PeerFileTarget? Target,
    string SourceReference,
    string InitialOutputPath)
{
    /// <summary>The transfer as its events describe it: from the peer target, or from the fallback source.</summary>
    public TransferSubject Subject(SongJob song)
        => new(TransferId, song, Target, Target is null ? SourceReference : null);
}

internal sealed class DownloadExecutionContext
{
    private readonly ConcurrentDictionary<Guid, byte> musicDirectoryIndexBuildLoggedByWorkflow = new();

    public DownloadExecutionContext(
        EngineSettings engineSettings,
        SoulseekClientManager clientManager,
        IJobSettingsResolver jobSettingsResolver,
        ISongDownloadFallback songDownloadFallback,
        PeerTransferMonitor peerTransfers,
        DownloadEvents events,
        JobList queue,
        PeerFailureTracker peerFailures,
        OutputFinalizer outputFinalizer,
        DownloadJobContextStore contexts,
        SourceMutationCoordinator sourceMutations,
        DownloadJobTracker jobs,
        AutoProfileWorkflowReporter autoProfiles,
        SkipEvaluationCoordinator skipEvaluation,
        DownloadRunScope runtime,
        ILoggerFactory loggerFactory,
        IArtistCatalogue? artists = null,
        IDownloadRecord? record = null)
    {
        Artists = artists;
        this.record = record;
        logger = loggerFactory.CreateLogger<DownloadExecutionContext>();
        EngineSettings = engineSettings;
        ClientManager = clientManager;
        JobSettingsResolver = jobSettingsResolver;
        SongDownloadFallback = songDownloadFallback;
        PeerTransferMonitor = peerTransfers;
        Events = events;
        Queue = queue;
        PeerFailures = peerFailures;
        OutputFinalizer = outputFinalizer;
        Contexts = contexts;
        SourceMutations = sourceMutations;
        Jobs = jobs;
        AutoProfiles = autoProfiles;
        SkipEvaluation = skipEvaluation;
        Runtime = runtime;
        LoggerFactory = loggerFactory;
    }

    public EngineSettings EngineSettings { get; }
    public SoulseekClientManager ClientManager { get; }
    public IJobSettingsResolver JobSettingsResolver { get; }
    public ISongDownloadFallback SongDownloadFallback { get; }
    public IArtistCatalogue? Artists { get; }
    public PeerTransferMonitor PeerTransferMonitor { get; }
    public DownloadEvents Events { get; }
    public JobList Queue { get; }
    public PeerFailureTracker PeerFailures { get; }
    public OutputFinalizer OutputFinalizer { get; }
    public DownloadJobContextStore Contexts { get; }
    public SourceMutationCoordinator SourceMutations { get; }
    public DownloadJobTracker Jobs { get; }
    public AutoProfileWorkflowReporter AutoProfiles { get; }
    public SkipEvaluationCoordinator SkipEvaluation { get; }
    public DownloadRunScope Runtime { get; }
    public ILoggerFactory LoggerFactory { get; }
    public ConcurrentDictionary<Guid, ReceivedTransfer> TransfersAwaitingPlacement { get; } = new();

    public JobContext Ctx(Job job) => Contexts.Get(job);

    private readonly IDownloadRecord? record;
    private readonly ILogger logger;

    public void UpdateOutputs(Job job, JobContext? prepared, bool indexOnly = false)
    {
        Record(job);
        if (prepared?.IndexEditor is { IsWritable: true } index)
        {
            index.Observe(job);
            Runtime.Files.RequestOutputUpdate(index);
        }
        if (!indexOnly && prepared?.PlaylistEditor is { IsWritable: true } playlist)
        {
            playlist.Observe(job);
            Runtime.Files.RequestOutputUpdate(playlist);
        }
    }

    // The server's record takes a song downloaded for itself, or an album, however its folder was read:
    // what was downloaded once is not downloaded again. An album's own files are not announced here,
    // so they are not recorded as songs.
    private void Record(Job job)
    {
        if (record == null || job.DownloadRecorded || job.TerminalOutcome != JobTerminalOutcome.Succeeded
            || DownloadIdentity.Of(job) is not { } key) return;
        RecordedDownload? download = job switch
        {
            SongJob { DownloadPath: { Length: > 0 } path } song => new(key, song.Query.Artist, song.Query.Title,
                Uri(song.Query.URI), path, song.ResolvedPeerTarget?.Username, song.Id, Events.UtcNow()),
            AlbumJob { DownloadPath: { Length: > 0 } path } album => new(key, album.Query.Artist, album.Query.Album,
                Uri(album.Query.URI), path, album.ResolvedTarget?.Username, album.Id, Events.UtcNow()),
            _ => null,
        };
        if (download == null) return;
        job.DownloadRecorded = true;
        record.Add(download);
        DownloadLogMessages.JobDecision(logger, job.Id, "recorded as downloaded");

        static string? Uri(string uri) => uri.Length == 0 ? null : uri;
    }

    public async Task FlushOutputsAsync(Job root)
    {
        // Root execution, resume and cancellation all settle here before their
        // workflow lease can retire. File-operation disposal alone is too late
        // in a daemon whose engine keeps accepting other workflows.
        bool publicationFailed = false;
        foreach (var document in Contexts.GetOutputFiles(root))
        {
            Exception? failure = await Runtime.Files.FlushOutputAsync(document).ConfigureAwait(false);
            if (failure is null) continue;
            publicationFailed = true;
            DownloadLogMessages.OutputPublicationFailed(LoggerFactory.CreateLogger<DownloadExecutionContext>(), failure,
                document.OperationId, root.Id);
            Events.RaiseJobMessage(root, LogLevel.Error, "output-files",
                document.Kind == OutputFileKind.Playlist ? "The playlist could not be written. Downloaded files remain available."
                    : "The download index could not be written. Downloaded files remain available.");
        }

        // Extraction completes before its result is downloaded. The result owns
        // the requested output files and supplies the CLI and retained job outcome.
        Job owner = root is ExtractJob { AutoProcessResult: true, Result: { } result } ? result : root;
        if (publicationFailed && owner.IsSuccessfulTerminal)
            owner.SetPartialSuccess("Downloaded files are available, but the requested output files could not be written.");
    }

    public JobList PrepareGroupChildren(Job owner, IEnumerable<Job> children, JobContext inherited)
    {
        var group = new JobList(owner.ItemName, children)
        {
            Config = owner.Config,
            WorkflowId = owner.WorkflowId,
            DownloadBehaviorPolicy = owner.DownloadBehaviorPolicy,
        };
        inherited.IndexEditor?.RegisterChildren(owner);
        inherited.PlaylistEditor?.RegisterChildren(owner);
        SubmissionIdentity.AssignExecutionChild(owner, group);
        Contexts.SetInherited(group, ChildContext(), owner);
        foreach (var child in group.Jobs)
        {
            // Bind ownership before storing context or publishing registration.
            child.WorkflowId = owner.WorkflowId;
            child.Config = owner.Config;
            Contexts.SetInherited(child, ChildContext(), owner);
        }
        return group;

        JobContext ChildContext() => new()
        {
            PreparationOwner = inherited.PreparationOwner,
            IndexEditor = inherited.IndexEditor,
            PlaylistEditor = inherited.PlaylistEditor,
            IndexSkipper = inherited.IndexSkipper,
            MusicFolderSkippers = inherited.MusicFolderSkippers,
            OutputScope = inherited.OutputScope,
            EnablesIndexByDefault = inherited.EnablesIndexByDefault,
            PreprocessTracks = false,
        };
    }

    public void RegisterJob(Job job, Job? parent, Guid? sourceJobId = null) => Jobs.Register(job, parent, sourceJobId);

    // Start an execution generation before publication, so even queued work can
    // be cancelled. Admission must keep this token rather than replacing it.
    // The cancellation parent can differ from the displayed parent (extraction
    // results and grouping lists have their own hierarchy semantics).
    public void RegisterForExecution(Job job, CancellationToken parentToken, Job? parent, DirectoryTransferEntry? directoryEntry = null)
    {
        job.Cts?.Dispose();
        job.Cts = CancellationTokenSource.CreateLinkedTokenSource(Runtime.Token, parentToken);
        // Cancellation may arrive after queue admission but before this token
        // replaces discovery's token. Preserve the request across that boundary.
        if (job.CancellationSource != JobCancellationSource.None)
            job.Cts.Cancel();
        Jobs.Register(job, parent, directoryEntry: directoryEntry);
    }

    public void ObservePreparedAutoProfiles(Job preparedRoot) => AutoProfiles.ObservePreparedRoot(preparedRoot);

    public void EmitAutoProfileFinalSummary(Job rootJob) => AutoProfiles.EmitFinalSummary(rootJob);

    public void EmitAutoProfileFinalSummary(Guid workflowId) => AutoProfiles.EmitFinalSummary(workflowId);

    public void RetireWorkflow(Guid workflowId, IReadOnlyCollection<Guid> jobIds)
    {
        musicDirectoryIndexBuildLoggedByWorkflow.TryRemove(workflowId, out _);
        foreach (Guid jobId in jobIds)
            TransfersAwaitingPlacement.TryRemove(jobId, out _);
        AutoProfiles.Retire(workflowId);
    }

    internal (int WorkflowDiagnostics, int TransfersAwaitingPlacement, int AutoProfileWorkflows) RetainedStateCounts
        => (musicDirectoryIndexBuildLoggedByWorkflow.Count,
            TransfersAwaitingPlacement.Count,
            AutoProfiles.RetainedWorkflowCount);

    public void RaiseBuildingMusicDirectoryIndex(Job job)
    {
        if (musicDirectoryIndexBuildLoggedByWorkflow.TryAdd(job.WorkflowId, 0))
            Events.RaiseWorkflowMessage(job.WorkflowId, LogLevel.Information, null, "Building music directory index..");
    }
}
