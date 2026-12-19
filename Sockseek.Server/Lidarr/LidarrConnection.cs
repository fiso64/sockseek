using Microsoft.Extensions.Options;
using Sockseek.Api;
using Sockseek.Persistence.Lidarr;
using Sockseek.Server.Persistence;

namespace Sockseek.Server.Lidarr;

/// <summary>Whether this server and Lidarr reach each other, and what either needs to call the other.</summary>
public sealed class LidarrConnection(PersistenceCoordinator persistence, EngineStateStore state, DaemonRuntime runtime,
    IOptions<ServerOptions> options, ILogger<LidarrConnection> logger) : BackgroundService
{
    private static readonly TimeSpan CheckAgainAfter = TimeSpan.FromMinutes(1);

    private readonly HttpClient http = new() { Timeout = TimeSpan.FromMinutes(1) };
    private readonly SemaphoreSlim wake = new(0);
    // Null while no Lidarr is set up.
    private IntegrationStateDto? current;

    public bool IsConfigured => options.Value.Lidarr.IsConfigured;

    /// <summary>
    /// The key Lidarr last called with, for the addresses it is given. Kept in memory only: Lidarr asks for its
    /// downloads every minute or so, and nothing is pushed before it has.
    /// </summary>
    internal string? ApiKey { get; set; }

    internal LidarrStore Store => persistence.Lidarr
        ?? throw new LidarrException("Lidarr needs Sockseek's history, which is off or not started.");

    /// <summary>For one piece of work. What fails has the connection checked, which alone decides what is reported.</summary>
    internal LidarrClient Client => Connect(CheckSoon);

    private LidarrClient Connect(Action? failed) => options.Value.Lidarr is { IsConfigured: true } lidarr ? new(http, lidarr, failed)
        : throw new LidarrException("Set lidarr-url and lidarr-api-key in Sockseek's settings.");

    /// <summary>The indexer Lidarr has for this server, and the address it reaches it at. Null when it has none, or no key is known yet.</summary>
    internal async Task<(string Name, string BaseUrl)?> FindIndexerAsync(LidarrClient client, CancellationToken ct)
    {
        if (Ours(await client.GetIndexersAsync(ct)) is not { } indexer)
        {
            CheckSoon();
            return null;
        }
        if (string.IsNullOrEmpty(ApiKey) && options.Value.Authentication.Enabled)
        {
            logger.LogDebug("Nothing is pushed to Lidarr before it has called with its key");
            return null;
        }
        return (indexer.Name, indexer.Text("baseUrl")!);
    }

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        runtime.HostOptionsReloaded += OptionsReloaded;
        // Lidarr may take a while to answer the first check.
        if (IsConfigured) state.UpdateIntegration(LidarrModule.Name, new(LidarrModule.Name, false, "The connection is being checked."));
        try
        {
            while (true)
            {
                // With only one of its settings, the check says what is missing.
                if (options.Value.Lidarr is { HasUrl: false, HasApiKey: false }) Publish(null);
                else await CheckAsync(ct);
                await wake.WaitAsync(current is null or { Connected: true, Problem: null } ? Timeout.InfiniteTimeSpan : CheckAgainAfter, ct);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        finally { runtime.HostOptionsReloaded -= OptionsReloaded; }
    }

    private void OptionsReloaded(ServerOptions before, ServerOptions after)
    {
        if (before.Lidarr != after.Lidarr) CheckSoon();
    }

    private void CheckSoon()
    {
        if (wake.CurrentCount == 0) wake.Release();
    }

    private async Task CheckAsync(CancellationToken ct)
    {
        try
        {
            _ = Store;
            var client = Connect(null);
            string? problem = Ours(await client.GetIndexersAsync(ct)) == null ? "Sockseek is not set up as an indexer in Lidarr."
                : (await client.GetDownloadClientsAsync(ct)).Any(provider => provider.Text("urlBase")?.Contains(LidarrEndpoints.ProtocolPath.Trim('/')) == true)
                    ? null : "Sockseek is not set up as a download client in Lidarr.";
            Publish(new(LidarrModule.Name, true, problem));
        }
        catch (LidarrException exception) { Publish(new(LidarrModule.Name, false, exception.Message)); }
    }

    private static LidarrProvider? Ours(List<LidarrProvider> indexers)
        => indexers.FirstOrDefault(indexer => indexer.Text("baseUrl")?.Contains(LidarrEndpoints.ProtocolPath) == true);

    private void Publish(IntegrationStateDto? next)
    {
        if (next == current) return;
        if (next is { Connected: true } && current is not { Connected: true }) logger.LogInformation("Connected to Lidarr");
        if (next is { Problem: { } problem } && problem != current?.Problem) logger.LogWarning("Lidarr: {Problem}", problem);
        current = next;
        state.UpdateIntegration(LidarrModule.Name, next);
    }

    public override void Dispose()
    {
        http.Dispose();
        base.Dispose();
    }
}
