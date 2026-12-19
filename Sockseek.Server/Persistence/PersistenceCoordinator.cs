using Microsoft.Extensions.Options;
using Sockseek.Core;
using Sockseek.Core.Jobs;
using Sockseek.Persistence.Read;
using Sockseek.Persistence.Runtime;
using Sockseek.Persistence.Sqlite;
using Sockseek.Persistence.Write;
using System.Diagnostics;
using Sockseek.Api;
using Sockseek.Persistence.Chat;
using Sockseek.Persistence.Planning;
using Sockseek.Server.Planning;

namespace Sockseek.Server.Persistence;

public sealed class PersistenceCoordinator(
    IOptions<ServerOptions> serverOptions,
    ILogger<PersistenceCoordinator>? logger = null,
    ILoggerFactory? loggerFactory = null) : IHostedService
{
    private readonly ServerOptions options = serverOptions.Value;
    private readonly ILogger<PersistenceCoordinator> logger = logger
        ?? Microsoft.Extensions.Logging.Abstractions.NullLogger<PersistenceCoordinator>.Instance;
    private readonly ILoggerFactory loggerFactory = loggerFactory
        ?? Microsoft.Extensions.Logging.Abstractions.NullLoggerFactory.Instance;
    private readonly PersistenceHandoffTracker handoffs = new(
        (loggerFactory ?? Microsoft.Extensions.Logging.Abstractions.NullLoggerFactory.Instance)
            .CreateLogger<PersistenceHandoffTracker>());
    private PersistenceRuntimeHost? host;
    private string? databasePath;

    public bool IsEnabled => options.Persistence.Enabled;
    public bool IsStarted => host?.IsStarted == true;
    public SqliteInitializationResult? Initialization => host?.Initialization;
    public PersistenceRuntimeInfo? Runtime => host?.Runtime;
    public StartupReconciliationResult? Reconciliation => host?.Reconciliation;
    public PersistenceHealth? Health => host?.Health;
    public PersistenceHealthSnapshot? HealthSnapshot => host?.HealthSnapshot;
    public IPersistenceMutationSink? MutationSink => host?.MutationSink;
    public IJobHistoryReader? JobHistory => host?.JobHistory;
    public ISubmissionStore? Submissions => host?.Submissions;
    public ISearchHistoryReader? SearchHistory => host?.SearchHistory;
    public ITransferHistoryReader? TransferHistory => host?.TransferHistory;
    public ITransferAnalyticsReader? TransferAnalytics => host?.TransferAnalytics;
    public ChatPersistenceStore? Chat => host?.Chat;
    public InputArtifactStore? InputArtifacts => host?.InputArtifacts;
    public Sockseek.Persistence.Authentication.ApiKeyStore? ApiKeys => host?.ApiKeys;
    public Sockseek.Persistence.Wishlists.WishlistStore? Wishlists => host?.Wishlists;
    public Sockseek.Persistence.Lidarr.LidarrStore? Lidarr => host?.Lidarr;
    public Sockseek.Persistence.Users.UserHistoryStore? UserHistory => host?.UserHistory;
    public Sockseek.Persistence.Downloads.DownloadRecordStore? DownloadRecord => host?.DownloadRecord;
    internal int SearchResultBatchSize => options.Persistence.SearchResultFlushCount;
    public long? DatabaseSizeBytes => host?.DatabaseSizeBytes;
    public long? WalSizeBytes => host?.WalSizeBytes;
    public DateTimeOffset? LastRetentionAtUtc { get; private set; }
    public RetentionResult? LastRetentionResult { get; private set; }
    public event Action? HistoryHealthChanged;
    public event Action<IReadOnlyList<(Guid TransferId, long Revision)>>? TerminalTransfersCommitted;
    internal event Action? TransfersPruned;
    internal event Action? JobsPruned;
    private long jobRemovalVersion;
    internal long JobRemovalVersion => Volatile.Read(ref jobRemovalVersion);
    internal void NotifyJobsRemoved()
    {
        Interlocked.Increment(ref jobRemovalVersion);
        JobsPruned?.Invoke();
    }
    internal event Action<Guid> SearchSourceChanged
    {
        add => handoffs.SearchSourceChanged += value;
        remove => handoffs.SearchSourceChanged -= value;
    }
    internal event Action<Guid, IReadOnlyCollection<Guid>> JobProjectionHandoffCompleted
    {
        add => handoffs.JobProjectionHandoffCompleted += value;
        remove => handoffs.JobProjectionHandoffCompleted -= value;
    }
    public event Func<ChatRetentionResult, CancellationToken, Task>? ChatRetentionCompleted;

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        if (!IsEnabled || IsStarted)
            return;
        if (options.Persistence.DrainTimeout <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(options.Persistence.DrainTimeout));

        databasePath = SockseekDataPaths.ResolveDatabasePath(options.Persistence.DataDirectory);
        var retentionOptions = new PersistenceRetentionOptions
        {
            CompletedJobHistoryAge = options.Persistence.CompletedJobHistoryAge,
            UnsuccessfulJobHistoryAge = options.Persistence.UnsuccessfulJobHistoryAge,
            SearchResultAge = options.Persistence.SearchResultAge,
            TransferHistoryAge = options.Persistence.TransferHistoryAge,
            BatchSize = options.Persistence.RetentionBatchSize,
        };
        retentionOptions.Validate();
        if (options.Persistence.PrivateMessageHistoryAge <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(options.Persistence.PrivateMessageHistoryAge));
        if (options.Persistence.RoomMessageHistoryAge <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(options.Persistence.RoomMessageHistoryAge));
        if (options.Persistence.RetentionEnabled && options.Persistence.RetentionInterval <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(options.Persistence.RetentionInterval));

        var writerOptions = new PersistenceWriterOptions
        {
            CommandQueueCapacity = options.Persistence.CommandQueueCapacity,
            BackgroundCommandQueueCapacity = options.Persistence.BackgroundCommandQueueCapacity,
            ProgressEntityCapacity = options.Persistence.ProgressEntityCapacity,
            SearchMutationQueueCapacity = options.Persistence.SearchMutationQueueCapacity,
            SearchResultFlushCount = options.Persistence.SearchResultFlushCount,
            SearchResultFlushInterval = options.Persistence.SearchResultFlushInterval,
            TransferProgressFlushInterval = options.Persistence.TransferProgressFlushInterval,
        };
        writerOptions.Validate();
        string version = ProductVersion.Display;
        // SQLite can otherwise remain in its own five-second lock wait after the
        // configured persistence drain deadline has elapsed.
        int busyTimeoutMilliseconds = (int)Math.Clamp(
            options.Persistence.DrainTimeout.TotalMilliseconds,
            1,
            5_000);
        int defaultTimeoutSeconds = (int)Math.Clamp(
            Math.Ceiling(options.Persistence.DrainTimeout.TotalSeconds),
            1,
            5);
        host = new PersistenceRuntimeHost(
            new SockseekSqliteOptions(
                databasePath,
                DefaultTimeoutSeconds: defaultTimeoutSeconds,
                BusyTimeoutMilliseconds: busyTimeoutMilliseconds),
            writerOptions,
            retentionOptions,
            version,
            loggerFactory.CreateLogger<PersistenceRuntimeHost>(),
            handoffs,
            directory => InterruptedDirectoryRecovery.Recount(directory, logger));
        var startup = await host.StartAsync(cancellationToken).ConfigureAwait(false);
        host.Health.CommitCompleted += OnHistoryHealthChanged;
        host.Health.FailureRecorded += OnHistoryHealthChanged;
        handoffs.TerminalTransfersCommitted += OnTerminalTransferCommitted;
        JobDisplayIds.ContinueAfter(startup.MaximumRetainedDisplayId);
    }

    public async Task<PersistenceIntegrityResultDto> CheckIntegrityAsync(CancellationToken cancellationToken)
    {
        EnsureHostAvailable();
        var result = await host!.CheckIntegrityAsync(cancellationToken).ConfigureAwait(false);
        return new PersistenceIntegrityResultDto(result.IsHealthy, result.Result);
    }

    public async Task<PersistenceBackupResultDto> BackupAsync(string? requestedPath, CancellationToken cancellationToken)
    {
        EnsureHostAvailable();
        string backupPath = string.IsNullOrWhiteSpace(requestedPath)
            ? Path.Combine(Path.GetDirectoryName(databasePath!)!, "backups", $"sockseek-{DateTimeOffset.UtcNow:yyyyMMdd-HHmmss}.db")
            : Path.GetFullPath(requestedPath);
        var result = await host!.BackupAsync(backupPath, cancellationToken).ConfigureAwait(false);
        return new PersistenceBackupResultDto(
            result.BackupPath, result.SizeBytes, result.Integrity.IsHealthy, result.Integrity.Result);
    }

    public async Task<PersistenceCheckpointResultDto> CheckpointAsync(CancellationToken cancellationToken)
    {
        EnsureHostAvailable();
        var result = await host!.CheckpointAsync(cancellationToken).ConfigureAwait(false);
        return new PersistenceCheckpointResultDto(result.Busy, result.LogFrames, result.CheckpointedFrames);
    }

    /// <summary>Summarizes every closed day of transfer history for analytics; returns the days done.</summary>
    public async Task<int> SummarizeTransferDaysAsync(CancellationToken cancellationToken)
    {
        EnsureHostAvailable();
        int days = 0;
        // Each step is its own writer turn, so a long backlog does not hold up other writes.
        while (true)
        {
            var step = await host!.AdvanceTransferRollupsAsync(cancellationToken).ConfigureAwait(false);
            days += step.Days;
            if (step.CaughtUp) return days;
        }
    }

    public async Task<PersistenceRetentionResultDto> RunRetentionAsync(CancellationToken cancellationToken)
    {
        EnsureHostAvailable();
        var stopwatch = Stopwatch.StartNew();
        var result = await host!.RunRetentionAsync(cancellationToken).ConfigureAwait(false);
        // Retention is a membership change, even when persistence stays healthy
        // and no new transfer arrives to wake an existing timeline reader.
        if (result.PrunedTransfers > 0) TransfersPruned?.Invoke();
        ChatRetentionResult chatResult = new(0, []);
        if (host.Chat is not null)
        {
            chatResult = await host.Chat.ApplyRetentionAsync(
                options.Persistence.PrivateMessageHistoryAge,
                options.Persistence.RoomMessageHistoryAge,
                options.Persistence.RetentionBatchSize,
                cancellationToken).ConfigureAwait(false);
            await NotifyChatRetentionCompletedAsync(
                chatResult, CancellationToken.None).ConfigureAwait(false);
        }
        // Open job lists reload: removed jobs leave, and searches whose
        // results were removed show it.
        if (result.PrunedJobs > 0 || result.SearchesMarkedPruned > 0) NotifyJobsRemoved();
        LastRetentionAtUtc = DateTimeOffset.UtcNow;
        LastRetentionResult = result;
        return new PersistenceRetentionResultDto(
            result.PrunedJobs, result.PrunedSearchResults, result.SearchesMarkedPruned,
            stopwatch.ElapsedMilliseconds, result.PrunedTransfers, result.PrunedTransferAttempts,
            chatResult.PrunedMessages);
    }

    private async Task NotifyChatRetentionCompletedAsync(
        ChatRetentionResult result,
        CancellationToken cancellationToken)
    {
        if (result.PrunedMessages == 0 || ChatRetentionCompleted is not { } handlers)
            return;
        foreach (Func<ChatRetentionResult, CancellationToken, Task> handler in Delegate.EnumerateInvocationList(handlers))
        {
            try { await handler(result, cancellationToken).ConfigureAwait(false); }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                ServerLogMessages.ChatRetentionProjectionFailed(logger, ex);
            }
        }
    }

    internal JobPersistence? CreateJobPersistence(DownloadEngine engine)
    {
        if (!IsStarted || Runtime == null || host?.MutationSink == null) return null;
        return new JobPersistence(Runtime.RuntimeId, host.MutationSink, handoffs, (workflowId, ids) =>
        {
            // One workflow snapshot shared by its read inputs, not one
            // failure-count copy per completed search child.
            var counts = new Dictionary<string, int>(engine.GetPeerFailureCounts(workflowId), StringComparer.Ordinal);
            var sources = new Dictionary<Guid, SearchViewSource>();
            foreach (Guid id in ids)
                if (engine.GetJob(id) is { } job && SearchViewSource.Capture(job, counts) is { } source)
                    sources.Add(id, source);
            return sources;
        });
    }

    internal TransferPersistence? CreateTransferPersistence()
        => IsStarted && Runtime is { } runtime && host?.MutationSink is { } sink
            ? new TransferPersistence(runtime.RuntimeId, sink, handoffs) : null;

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        if (!IsStarted)
            return;

        host!.Health.CommitCompleted -= OnHistoryHealthChanged;
        host.Health.FailureRecorded -= OnHistoryHealthChanged;
        PersistenceRuntimeStop stop;
        try
        {
            stop = await host.StopAsync(options.Persistence.DrainTimeout, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            handoffs.ReleaseSearchSources();
            handoffs.TerminalTransfersCommitted -= OnTerminalTransferCommitted;
        }
        if (!stop.Drained)
        {
            var remaining = stop.Remaining;
            throw new TimeoutException($"Shutdown left history unwritten for runtime {stop.RuntimeId}. " +
                $"Critical: {remaining.CriticalDepth}, ordinary: {remaining.OrdinaryDepth}, " +
                $"progress: {remaining.ProgressCount}, retries: {remaining.RetryMutationCount}, " +
                $"buffered search results: {remaining.BufferedSearchResultCount}.");
        }
    }

    private void EnsureHostAvailable()
    {
        if (!IsStarted || host == null)
            throw new InvalidOperationException("Persistence maintenance is unavailable because persistence is disabled or not started.");
    }

    private void OnHistoryHealthChanged()
        => HistoryHealthChanged?.Invoke();

    private void OnTerminalTransferCommitted(IReadOnlyList<(Guid TransferId, long Revision)> committed)
        => TerminalTransfersCommitted?.Invoke(committed);

    internal Task WaitForJobHandoffAsync(Guid jobId, CancellationToken cancellationToken, bool includeSearchResults = true)
        => handoffs.WaitForJobAsync(jobId, cancellationToken, includeSearchResults);

    internal Task WaitForRetryHistoryAsync(EngineStateStore live, Guid jobId, CancellationToken token)
        => handoffs.WaitForJobAsync(jobId, token, includeSearchResults: false, terminalRevision: live.PendingTerminalJobRevision(jobId));

    internal bool IsSearchCompletionLost(Guid jobId) => handoffs.IsSearchCompletionLost(jobId);

    internal SearchViewSource? GetRetiringSearchSource(Guid jobId)
        => handoffs.GetRetiringSearchSource(jobId);

    internal Task WaitForWorkflowHandoffAsync(
        Guid workflowId,
        CancellationToken cancellationToken,
        bool includeSearchResults = true)
        => handoffs.WaitForWorkflowAsync(workflowId, cancellationToken, includeSearchResults);

    internal void EnsureJobProjectionsAvailable(Guid? workflowId = null)
        => handoffs.EnsureJobProjectionsAvailable(workflowId);

    internal Task WaitForTransferHandoffAsync(
        Guid transferId,
        long revision,
        CancellationToken cancellationToken)
        => handoffs.WaitForTransferAsync(transferId, revision, cancellationToken);

}
