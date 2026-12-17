using Sockseek.Api;
using Sockseek.Persistence.Read;
using Sockseek.Server.Persistence;
using Sockseek.Server.Wishlists;

namespace Sockseek.Server;

/// <summary>
/// An automatic download that fetched the wrong thing is searched for again
/// without the peer it came from. The action belongs to the job; a wishlist
/// item behind it keeps the exclusion for its later checks.
/// </summary>
public sealed class WrongDownloads(JobSubmissions submissions, JobReadService jobs, PersistenceCoordinator persistence,
    WishlistService wishlists, ILogger<WrongDownloads> logger)
{
    /// <returns>Null when the job does not exist.</returns>
    /// <exception cref="ArgumentException">The job is not an automatic song or album download.</exception>
    /// <exception cref="InvalidOperationException">The job has nothing downloaded to call wrong.</exception>
    public async Task<WrongDownloadResponseDto?> MarkAsync(Guid jobId, WrongDownloadRequestDto request, CancellationToken ct)
    {
        if ((await jobs.LookupJobsAsync(new JobLookupRequestDto([jobId]), ct)).FirstOrDefault() is not { } job) return null;
        if (job.Lifecycle is not ({ TerminalOutcome: JobTerminalOutcome.Succeeded or JobTerminalOutcome.PartialSuccess }
            or { TerminalOutcome: JobTerminalOutcome.Skipped, SkipReason: JobSkipReason.AlreadyExists }))
            throw new InvalidOperationException("Only a finished download can be marked as wrong.");
        if (!await submissions.CanSearchAgainAsync(jobId, ct))
            throw new ArgumentException("Only a song or album that was searched for and chosen automatically can be searched again.");

        // The record forgets it before anything searches again: otherwise the next request for it,
        // a wishlist's later check included, would be skipped as already downloaded.
        if (persistence.DownloadRecord is { } record && await submissions.DownloadIdentityAsync(jobId, ct) is { } identity)
            await record.RemoveAsync(identity, ct);

        var files = await ReadDownloadedFilesAsync(job, ct);
        // One peer serves a song or an album folder; a fallback download has none to exclude.
        string? peer = files.Select(file => file.Username).FirstOrDefault(username => username != null);
        // Without a new search the job and its wishlist item stay as they are: the caller runs it again itself.
        var item = request.SearchAgain ? await wishlists.RetryWrongDownloadAsync(job, peer, ct) : null;
        var rerun = !request.SearchAgain ? null
            : item?.Job ?? await submissions.SearchAgainAsync(jobId, peer, ct)
            ?? throw new InvalidOperationException("The job's saved request is no longer available.");
        if (item is { Job: null } && rerun != null) await wishlists.FollowAsync(item.Value.ItemId, rerun, ct);
        // Only once the new search is accepted: a refused request leaves the files alone.
        int deleted = request.DeleteFiles ? Delete(files, album: job.Display.Kind == ServerJobKind.Album) : 0;
        logger.LogInformation(
            "Job {JobId} marked as a wrong download: searching again as job {RerunJobId}, peer excluded: {PeerExcluded}, {DeletedFiles} files deleted",
            jobId, rerun?.JobId, rerun != null && peer != null, deleted);
        return new(rerun, peer, deleted, item?.WishlistId, item?.ItemId);
    }

    // A song's transfer belongs to the job; an album's files are grouped under it.
    private async Task<List<PersistedTransfer>> ReadDownloadedFilesAsync(JobSummaryDto job, CancellationToken ct)
    {
        if (persistence.TransferHistory is not { } history) return [];
        await persistence.WaitForJobHandoffAsync(job.JobId, ct, includeSearchResults: false);
        var files = new List<PersistedTransfer>();
        foreach (var query in new[]
        {
            new TransferQuery(JobId: job.JobId, Direction: "Download", TerminalOutcome: "Succeeded"),
            new TransferQuery(GroupRef: job.JobId.ToString("D"), Direction: "Download", TerminalOutcome: "Succeeded"),
        })
        {
            string? cursor = null;
            do
            {
                var page = await history.GetTransfersAsync(query with { Cursor = cursor, Limit = 500 }, ct);
                files.AddRange(page.Items.Where(file => files.All(known => known.Id != file.Id)));
                cursor = page.NextCursor;
            } while (cursor != null);
        }
        return files;
    }

    private int Delete(List<PersistedTransfer> files, bool album)
    {
        int deleted = 0;
        var folders = new HashSet<string>(StringComparer.Ordinal);
        foreach (var path in files.Select(file => file.LocalPath).OfType<string>())
        {
            try
            {
                if (!File.Exists(path)) continue;
                File.Delete(path);
                deleted++;
                if (album && Path.GetDirectoryName(path) is { Length: > 0 } folder) folders.Add(folder);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                logger.LogWarning(exception, "A wrongly downloaded file could not be deleted");
            }
        }
        // An album leaves its folder behind; remove it only when nothing else is in it.
        // A song sits in a folder it shares, which stays.
        foreach (string folder in folders)
        {
            try
            {
                if (Directory.Exists(folder) && !Directory.EnumerateFileSystemEntries(folder).Any()) Directory.Delete(folder);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                logger.LogDebug(exception, "The emptied folder of a wrong download was left in place");
            }
        }
        return deleted;
    }
}
