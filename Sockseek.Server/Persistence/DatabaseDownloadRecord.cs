using Sockseek.Core.Services;
using Sockseek.Persistence.Downloads;

namespace Sockseek.Server.Persistence;

/// <summary>
/// The engine's record of what the server downloaded, kept in the database. Reads and writes
/// are best effort: while the database is unavailable nothing is recorded as downloaded and
/// the other skip checks still run.
/// </summary>
internal sealed class DatabaseDownloadRecord(PersistenceCoordinator persistence, ILogger<DatabaseDownloadRecord> logger) : IDownloadRecord
{
    public async ValueTask<IReadOnlyDictionary<string, RecordedDownload>> FindAsync(IReadOnlyCollection<string> keys, CancellationToken cancellationToken)
    {
        if (persistence.DownloadRecord is not { } store) return new Dictionary<string, RecordedDownload>();
        try
        {
            return await store.FindAsync(keys, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger.LogWarning(exception, "The download record could not be read for {Count} items; they are not skipped by it", keys.Count);
            return new Dictionary<string, RecordedDownload>();
        }
    }

    public void Add(RecordedDownload download)
    {
        if (persistence.DownloadRecord is not { } store) return;
        _ = AddAsync(store, download);
    }

    private async Task AddAsync(DownloadRecordStore store, RecordedDownload download)
    {
        try
        {
            await store.AddAsync(download).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            logger.LogWarning(exception, "The download of job {JobId} could not be recorded; a later request for it is not skipped", download.JobId);
        }
    }
}
