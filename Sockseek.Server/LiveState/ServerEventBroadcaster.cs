using System.Collections.Concurrent;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Logging.Abstractions;
using Sockseek.Api;
using Sockseek.Core;

namespace Sockseek.Server;

/// <summary>What a subscriber of the daemon stream gets of it.</summary>
/// <param name="Chat">Off for an API key without that scope.</param>
internal readonly record struct DaemonReader(DaemonStateDetail Detail, bool Chat)
{
    // Every batch keeps its cursor, also when nothing is left in it: a subscriber
    // must not take what was left out for a gap.
    public StateUpdate Read(StateUpdate batch)
    {
        var state = batch.State;
        if (Detail == DaemonStateDetail.Overview)
            state = state with
            {
                Jobs = state.Jobs.Where(job => job.Current.ParentJobId is null).ToArray(),
                Transfers = [], RemovedTransferIds = [],
            };
        if (!Chat)
            state = state with
            {
                Daemon = state.Daemon is { } daemon ? Authentication.ApiKeyScopes.WithoutChat(daemon) : null,
                Notifications = null, ChatTargets = null,
            };
        return batch with { State = state };
    }
}

/// <summary>Publishes coalesced state and activity batches to scoped SignalR groups.</summary>
public sealed class ServerEventBroadcaster : IDisposable, IAsyncDisposable, IHostedService
{
    private readonly IHubContext<ServerEventHub> hubContext;
    private readonly EngineStateStore stateStore;
    private readonly EngineSupervisor supervisor;
    private readonly IAsyncDisposable publication;
    private readonly BoundedStateBatchDispatcher dispatcher;
    private readonly ILogger<ServerEventBroadcaster> logger;
    private readonly ConcurrentDictionary<string, DaemonReader> daemonReaders = [];
    private int disposeState;

    internal void SetDaemonReader(string connectionId, DaemonReader? reader)
    {
        if (reader is { } value) daemonReaders[connectionId] = value;
        else daemonReaders.TryRemove(connectionId, out _);
    }

    public event Action<StateUpdateBatchDto>? BatchPublished;
    internal event Action? Flushed;

    public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    internal ServerEventBroadcaster(
        EngineStateStore stateStore,
        EngineSupervisor supervisor,
        IHubContext<ServerEventHub> hubContext)
        : this(
            stateStore,
            supervisor,
            hubContext,
            NullLogger<ServerEventBroadcaster>.Instance,
            NullLoggerFactory.Instance)
    {
    }

    public ServerEventBroadcaster(
        EngineStateStore stateStore,
        EngineSupervisor supervisor,
        IHubContext<ServerEventHub> hubContext,
        ILogger<ServerEventBroadcaster> logger,
        ILoggerFactory loggerFactory)
    {
        this.stateStore = stateStore;
        this.supervisor = supervisor;
        this.hubContext = hubContext;
        this.logger = logger;
        dispatcher = new BoundedStateBatchDispatcher(
            SendBatchAsync,
            logger: loggerFactory.CreateLogger<BoundedStateBatchDispatcher>());
        stateStore.StateBatchPublished += PublishBatch;
        stateStore.StateUpdatesFlushed += NotifyFlushed;
        publication = stateStore.StartStatePublication();
        supervisor.EngineCreated += AttachEngine;
    }

    private void AttachEngine(DownloadEngine engine)
        => new EngineActivityDtoAdapter(stateStore)
            .Attach(engine.Events, engine.SearchEvents);

    private void PublishBatch(StateUpdate batch)
    {
        if (BatchPublished is { } handlers)
        {
            foreach (Action<StateUpdateBatchDto> handler in Delegate.EnumerateInvocationList(handlers))
            {
                try { handler(batch.ToDto()); }
                catch (Exception ex)
                {
                    ServerLogMessages.LiveBatchObserverFailed(logger, ex);
                }
            }
        }
        dispatcher.TryPublish(batch);
    }

    private void NotifyFlushed()
    {
        if (Flushed is not { } handlers) return;
        foreach (Action handler in Delegate.EnumerateInvocationList(handlers))
        {
            try { handler(); }
            catch (Exception ex) { ServerLogMessages.LiveBatchObserverFailed(logger, ex); }
        }
    }

    private async Task SendBatchAsync(
        StateUpdate batch,
        CancellationToken cancellationToken)
    {
        if (batch.Scope.Kind == StateStreamScopeKind.Daemon)
        {
            // Unwatched child rows must not allocate full wire graphs merely to send
            // to nobody. Overview and narrow observations map their own facts.
            foreach (var readers in daemonReaders.ToLookup(entry => entry.Value, entry => entry.Key))
                await hubContext.Clients.Clients([.. readers]).SendAsync(
                    LiveProtocol.StateUpdateBatchMethod, readers.Key.Read(batch).ToDto(), cancellationToken).ConfigureAwait(false);
            return;
        }
        if (batch.Scope is { Kind: StateStreamScopeKind.Workflow, WorkflowId: { } workflowId }
            && !stateStore.HasWorkflowStreamReaders(workflowId)) return;
        var clients = batch.Scope.Kind switch
        {
            StateStreamScopeKind.Workflow => hubContext.Clients.Group(
                ServerEventHub.WorkflowGroupName(batch.Scope.WorkflowId!.Value)),
            StateStreamScopeKind.ChatConversation or StateStreamScopeKind.ChatRoom
                => hubContext.Clients.Group(ServerEventHub.ChatGroupName(batch.Scope)),
            StateStreamScopeKind.UserBrowse => hubContext.Clients.Group(
                ServerEventHub.UserBrowseGroupName(batch.Scope.UserBrowseId!.Value)),
            _ => throw new ArgumentOutOfRangeException(),
        };
        await clients.SendAsync(
            LiveProtocol.StateUpdateBatchMethod, batch.ToDto(), cancellationToken).ConfigureAwait(false);
    }

    public void Dispose()
    {
        DisposeAsync().AsTask().GetAwaiter().GetResult();
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref disposeState, 1) != 0)
            return;
        await publication.DisposeAsync().ConfigureAwait(false);
        stateStore.StateBatchPublished -= PublishBatch;
        stateStore.StateUpdatesFlushed -= NotifyFlushed;
        supervisor.EngineCreated -= AttachEngine;
        await dispatcher.DisposeAsync().ConfigureAwait(false);
    }
}
