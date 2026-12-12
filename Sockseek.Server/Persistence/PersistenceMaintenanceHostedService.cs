using Microsoft.Extensions.Options;
using Sockseek.Api;

namespace Sockseek.Server.Persistence;

public sealed class PersistenceMaintenanceHostedService(
    PersistenceCoordinator coordinator,
    IOptions<ServerOptions> serverOptions,
    ILogger<PersistenceMaintenanceHostedService> logger) : BackgroundService
{
    private static readonly TimeSpan MaximumContinuousRetentionWork = TimeSpan.FromSeconds(5);

    // A day closes at midnight UTC, and a late change can reopen an older one.
    private static readonly TimeSpan TransferSummaryInterval = TimeSpan.FromHours(1);

    protected override Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var options = serverOptions.Value.Persistence;
        if (!coordinator.IsEnabled)
            return Task.CompletedTask;
        return Task.WhenAll(
            SummarizeTransferDaysAsync(stoppingToken),
            options.RetentionEnabled ? RunRetentionAsync(options, stoppingToken) : Task.CompletedTask);
    }

    private async Task RunRetentionAsync(ServerPersistenceOptions options, CancellationToken stoppingToken)
    {
        if (options.RetentionInterval <= TimeSpan.Zero)
            throw new InvalidOperationException("Persistence retention interval must be positive.");

        using var timer = new PeriodicTimer(options.RetentionInterval);
        try
        {
            // Run on startup too: a daemon restarted daily must still expire history.
            do
            {
                timer.Period = options.RetentionInterval;
                try
                {
                    var started = TimeProvider.System.GetTimestamp();
                    PersistenceRetentionResultDto? group = null;
                    bool mayHaveMore;
                    do
                    {
                        var result = await coordinator.RunRetentionAsync(stoppingToken).ConfigureAwait(false);
                        group = Add(group, result);
                        mayHaveMore = ReachedBatchSize(result, options.RetentionBatchSize);
                        if (mayHaveMore)
                            await Task.Yield();
                    }
                    while (mayHaveMore
                        && TimeProvider.System.GetElapsedTime(started) < MaximumContinuousRetentionWork);

                    // Yield between bounded maintenance turns, without abandoning
                    // an accumulated backlog until the next daily interval.
                    if (mayHaveMore)
                        timer.Period = TimeSpan.FromTicks(Math.Min(options.RetentionInterval.Ticks,
                            TimeSpan.FromMinutes(1).Ticks));

                    if (ReachedBatchSize(group!, 1))
                    {
                        ServerLogMessages.PersistenceRetentionCompleted(logger, group!.PrunedJobs, group.PrunedSearchResults,
                            group.SearchesMarkedPruned, group.PrunedTransfers, group.PrunedTransferAttempts,
                            group.PrunedChatMessages, group.DurationMilliseconds);
                    }
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception ex)
                {
                    ServerLogMessages.PersistenceRetentionFailed(logger, ex);
                }
            }
            while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false));
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // PeriodicTimer cancellation is the expected hosted-service stop
            // path, not a background-service failure.
        }
    }

    private async Task SummarizeTransferDaysAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TransferSummaryInterval);
        try
        {
            do
            {
                try
                {
                    var started = TimeProvider.System.GetTimestamp();
                    int days = await coordinator.SummarizeTransferDaysAsync(stoppingToken).ConfigureAwait(false);
                    if (days > 0)
                        ServerLogMessages.TransferDaysSummarized(logger, days,
                            (long)TimeProvider.System.GetElapsedTime(started).TotalMilliseconds);
                }
                catch (Exception ex) when (ex is not OperationCanceledException || !stoppingToken.IsCancellationRequested)
                {
                    ServerLogMessages.TransferDaySummaryFailed(logger, ex);
                }
            }
            while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false));
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    internal static bool ReachedBatchSize(
        PersistenceRetentionResultDto result,
        int batchSize)
        => result.PrunedJobs >= batchSize
            || result.SearchesMarkedPruned >= batchSize
            || result.PrunedTransfers >= batchSize
            || result.PrunedChatMessages >= batchSize;

    private static PersistenceRetentionResultDto Add(
        PersistenceRetentionResultDto? group,
        PersistenceRetentionResultDto result)
        => group is null
            ? result
            : new PersistenceRetentionResultDto(
                group.PrunedJobs + result.PrunedJobs,
                group.PrunedSearchResults + result.PrunedSearchResults,
                group.SearchesMarkedPruned + result.SearchesMarkedPruned,
                group.DurationMilliseconds + result.DurationMilliseconds,
                group.PrunedTransfers + result.PrunedTransfers,
                group.PrunedTransferAttempts + result.PrunedTransferAttempts,
                group.PrunedChatMessages + result.PrunedChatMessages);
}
