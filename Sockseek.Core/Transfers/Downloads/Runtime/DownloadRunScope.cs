using Sockseek.Core.Services;
using Sockseek.Core.Settings;
using Sockseek.Core.PeerBrowsing;

namespace Sockseek.Core.Transfers.Downloads;

internal sealed class DownloadRunScope : IDisposable, IAsyncDisposable
{
    private readonly EngineSettings settings;
    private readonly SoulseekClientManager clientManager;
    private readonly ActiveDownloadTracker activeDownloads;
    private readonly PeerFailureTracker peerFailures;
    private readonly DownloadEvents events;
    private readonly SearchEvents searchEvents;
    private readonly PeerTransferMonitor peerTransfers;
    private readonly TimeProvider timeProvider;
    private readonly IPeerDirectorySource? directorySource;
    private readonly ILoggerFactory loggerFactory;
    private readonly ILogger<DownloadRunScope> logger;
    private readonly CancellationTokenSource appCts = new();
    private readonly SemaphoreSlim extractorSemaphore;
    private readonly DownloadFileOperations fileOperations;
    private Searcher? searcher;
    private ExactPeerFileTransferRunner? exactFileTransfers;
    private Task? staleDownloadTask;
    private readonly SemaphoreSlim initializationGate = new(1, 1);
    private volatile bool servicesInitialized;
    private bool disposed;

    public DownloadRunScope(
        EngineSettings settings,
        SoulseekClientManager clientManager,
        ActiveDownloadTracker activeDownloads,
        PeerFailureTracker peerFailures,
        DownloadEvents events,
        SearchEvents searchEvents,
        PeerTransferMonitor peerTransfers,
        TimeProvider? timeProvider = null,
        IPeerDirectorySource? directorySource = null,
        ILoggerFactory? loggerFactory = null)
    {
        this.settings = settings;
        this.clientManager = clientManager;
        this.activeDownloads = activeDownloads;
        this.peerFailures = peerFailures;
        this.events = events;
        this.searchEvents = searchEvents;
        this.peerTransfers = peerTransfers;
        this.timeProvider = timeProvider ?? TimeProvider.System;
        this.directorySource = directorySource;
        this.loggerFactory = loggerFactory
            ?? Microsoft.Extensions.Logging.Abstractions.NullLoggerFactory.Instance;
        logger = this.loggerFactory.CreateLogger<DownloadRunScope>();
        Slots = new DownloadSlots(settings.ConcurrentJobs);
        extractorSemaphore = new SemaphoreSlim(settings.ConcurrentExtractors);
        fileOperations = new DownloadFileOperations(settings.ConcurrentJobs,
            this.loggerFactory.CreateLogger<DownloadFileOperations>());
    }

    public DownloadFileOperations Files => fileOperations;

    public CancellationToken Token => appCts.Token;
    public bool IsCancellationRequested => appCts.IsCancellationRequested;
    public DownloadSlots Slots { get; }

    public Searcher Searcher => searcher
        ?? throw new InvalidOperationException("Engine search services have not been initialized.");

    public ExactPeerFileTransferRunner ExactFileTransfers => exactFileTransfers
        ?? throw new InvalidOperationException("Engine download services have not been initialized.");

    public async Task EnsureServicesInitializedAsync(CancellationToken ct, bool automaticStaleChecksEnabled)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (servicesInitialized) return;
        await initializationGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!servicesInitialized)
                await InitializeServicesAsync(ct, automaticStaleChecksEnabled).ConfigureAwait(false);
        }
        finally { initializationGate.Release(); }
    }

    private async Task InitializeServicesAsync(CancellationToken ct, bool automaticStaleChecksEnabled)
    {
        try
        {
            await clientManager.EnsureConnectedAndLoggedInAsync(settings, ct);
        }
        catch (SoulseekConnectionUnavailableException) when (clientManager.HasFatalError)
        {
            throw;
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            DownloadLogMessages.SessionInitializationDegraded(logger);
        }

        await clientManager.WaitUntilReadyAsync(ct);
        var client = clientManager.Client ?? throw new InvalidOperationException("Soulseek client is not available after login.");
        IPeerDirectorySource effectiveDirectorySource = directorySource
            ?? client as IPeerDirectorySource
            ?? new OneShotPeerDirectorySource(new SoulseekPeerBrowseTransport(clientManager));
        searcher = new Searcher(
            client,
            peerFailures,
            events,
            settings.SearchesPerTime,
            settings.SearchRenewTime,
            settings.ConcurrentSearches,
            searchEvents,
            timeProvider,
            effectiveDirectorySource,
            loggerFactory,
            clientManager.WaitUntilReadyAsync);
        exactFileTransfers = new ExactPeerFileTransferRunner(
            client,
            clientManager,
            activeDownloads,
            events,
            peerTransfers,
            fileOperations,
            Slots,
            loggerFactory.CreateLogger<ExactPeerFileTransferRunner>(), appCts.Token);

        if (automaticStaleChecksEnabled)
            staleDownloadTask ??= Task.Run(() => peerTransfers.RunAsync(appCts.Token), appCts.Token);

        DownloadLogMessages.ServicesInitialized(logger);
        servicesInitialized = true;
    }

    public async Task<T> WithExtractorSlot<T>(CancellationToken ct, Func<Task<T>> action)
    {
        await extractorSemaphore.WaitAsync(ct);
        try
        {
            return await action();
        }
        finally
        {
            extractorSemaphore.Release();
        }
    }

    public void Cancel()
    {
        if (!appCts.IsCancellationRequested)
            appCts.Cancel();
    }

    public async Task CancelAsync()
    {
        if (!appCts.IsCancellationRequested)
            await appCts.CancelAsync();

        await WaitForStaleDownloadTaskAsync();
    }

    public void Dispose()
    {
        if (disposed)
            return;

        Cancel();
        WaitForStaleDownloadTask();
        DisposeManaged();
        GC.SuppressFinalize(this);
    }

    public async ValueTask DisposeAsync()
    {
        if (disposed)
            return;

        await CancelAsync();
        DisposeManaged();
        GC.SuppressFinalize(this);
    }

    private void DisposeManaged()
    {
        searcher?.Dispose();
        fileOperations.Dispose();
        Slots.Dispose();
        extractorSemaphore.Dispose();
        initializationGate.Dispose();
        appCts.Dispose();
        disposed = true;
    }

    private async Task WaitForStaleDownloadTaskAsync()
    {
        if (staleDownloadTask == null)
            return;

        try { await staleDownloadTask; }
        catch (OperationCanceledException) when (appCts.IsCancellationRequested) { }
    }

    private void WaitForStaleDownloadTask()
    {
        if (staleDownloadTask == null)
            return;

        try { staleDownloadTask.GetAwaiter().GetResult(); }
        catch (OperationCanceledException) when (appCts.IsCancellationRequested) { }
    }
}
