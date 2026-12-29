using Sockseek.Api;
using Sockseek.Core.Services;
using Sockseek.Persistence.Read;
using Sockseek.Persistence.Wishlists;
using Sockseek.Server.Persistence;
using Sockseek.Server.Wishlists;

namespace Sockseek.Server;

/// <summary>
/// Runs a job again: as it was, as it was edited, or in place of a wrong download. This alone decides
/// what that means for a wishlist: it runs its own items, and any other job runs by itself. So does the song
/// or album of a source that cannot be read or no longer lists it; its item then follows that job.
/// </summary>
public sealed class JobReruns(JobSubmissions submissions, JobReadService jobs, PersistenceCoordinator persistence,
    WishlistService wishlists, ILogger<JobReruns> logger)
{
    /// <summary>What a job asked for, to change and give to <see cref="RunAsync"/>. A wishlist item says what it asks for itself.</summary>
    /// <returns>Null when the job or its saved request does not exist.</returns>
    public async Task<JobRerunDraftDto?> ReadDraftAsync(Guid jobId, CancellationToken ct)
        => await ReadItemDraftAsync(jobId, ct) ?? await submissions.GetRerunDraftAsync(jobId, ct);

    /// <returns>Null when the job is not the run of a wishlist item.</returns>
    public async Task<JobRerunDraftDto?> ReadItemDraftAsync(Guid jobId, CancellationToken ct)
        => await wishlists.FindByRunAsync(jobId, ct) is { } item ? WishlistService.DraftOf(item) : null;

    /// <param name="edited">The job's rerun draft, changed. A wishlist item is changed to it.</param>
    /// <returns>Null when the job or its saved request does not exist.</returns>
    /// <exception cref="InvalidOperationException">Its wishlist cannot run it now.</exception>
    public async Task<JobSummaryDto?> RunAsync(Guid jobId, JobRerunDraftDto? edited, bool extractAgain, CancellationToken ct)
    {
        if (edited != null && extractAgain)
            throw new ArgumentException("An edited job reads its source anyway: leave out extractAgain.");
        var item = await wishlists.FindByRunAsync(jobId, ct);
        if (item != null && edited != null) item = await wishlists.EditAsync(item, edited, ct);
        // An excluded item is not wanted again by running its last job.
        if (item is { Excluded: false } && await wishlists.RunAgainAsync(item, ct) is { } run) return run;
        return await RunAloneAsync(jobId, item, edited, ct, extractAgain);
    }

    /// <returns>Null when the submission does not exist.</returns>
    /// <exception cref="InvalidOperationException">Its wishlist cannot run it now.</exception>
    public async Task<JobSummaryDto?> RunSubmissionAsync(Guid submissionId, bool extractAgain, CancellationToken ct)
        => (await wishlists.FindBySubmissionAsync(submissionId, ct) is { } item ? await wishlists.RunAgainAsync(item, ct) : null)
            ?? await submissions.RerunSubmissionAsync(submissionId, ct, extractAgain);

    private async Task<JobSummaryDto?> RunAloneAsync(Guid jobId, StoredWishlistItem? item, JobRerunDraftDto? edited, CancellationToken ct,
        bool extractAgain = false, DownloadSettingsPatchDto? over = null)
    {
        if (item is { Excluded: false }) wishlists.EnsureNotChecked(item);
        // A source's song or album keeps its changes itself by now.
        if (item is { ParentId: not null }) edited = await wishlists.DraftAloneAsync(item, ct);
        var job = await submissions.RerunJobAsync(jobId, ct, extractAgain, edited, over);
        if (job != null && item is { Excluded: false }) await wishlists.FollowAsync(item.Id, job);
        return job;
    }

    /// <summary>
    /// An automatic download that fetched the wrong thing is forgotten, then searched for again without
    /// the peer it came from, or given up. For a job that was skipped, that is the download it was skipped for.
    /// </summary>
    /// <returns>Null when the job does not exist.</returns>
    /// <exception cref="ArgumentException">The job is not an automatic song or album download.</exception>
    /// <exception cref="InvalidOperationException">The job has nothing downloaded to call wrong, or its wishlist is still checking it.</exception>
    public async Task<WrongDownloadResponseDto?> ReplaceWrongAsync(Guid jobId, WrongDownloadRequestDto request, CancellationToken ct)
    {
        if (request is { SearchAgain: false, Edited: not null })
            throw new ArgumentException("Edited options are for searching again.");
        if (request.Edited is { Job: not (SongJobDraftDto or AlbumJobDraftDto) })
            throw new ArgumentException("A wrong download is replaced by a song or an album.");
        if ((await jobs.LookupJobsAsync(new JobLookupRequestDto([jobId]), ct)).FirstOrDefault() is not { } job) return null;
        bool skipped = job.Lifecycle is { TerminalOutcome: JobTerminalOutcome.Skipped, SkipReason: JobSkipReason.AlreadyExists };
        if (!skipped && job.Lifecycle.TerminalOutcome is not (JobTerminalOutcome.Succeeded or JobTerminalOutcome.PartialSuccess))
            throw new InvalidOperationException("Only a finished download can be marked as wrong.");
        var download = await submissions.ReadAutomaticDownloadAsync(jobId, ct)
            ?? throw new ArgumentException("Only a song or album that was searched for and chosen automatically can be searched again.");
        var item = await wishlists.FindByRunAsync(jobId, ct);
        if (item != null) wishlists.EnsureNotChecked(item);

        // Forgotten before anything searches again: otherwise the next request for it, a wishlist's
        // later check included, would be skipped as already downloaded.
        var recorded = persistence.DownloadRecord is { } record && DownloadIdentity.Of(download) is { } identity
            ? await record.RemoveAsync(identity, ct) : null;
        List<PersistedTransfer> files;
        string? peer;
        JobSummaryDto? rerun = null;
        try
        {
            files = (skipped ? recorded?.JobId : jobId) is Guid fetchedBy ? await ReadDownloadedFilesAsync(fetchedBy, ct) : [];
            // One peer serves a song or an album folder; a fallback download has none to exclude.
            peer = !request.SearchAgain || !request.ExcludePeer ? null
                : skipped ? recorded?.Username : files.Select(file => file.Username).FirstOrDefault(username => username != null);
            if (request.SearchAgain) rerun = await SearchAgainAsync(jobId, item, request.Edited, peer, ct);
            else if (item != null) await wishlists.GiveUpAsync(item, ct);
        }
        catch
        {
            if (recorded != null) await persistence.DownloadRecord!.AddAsync(recorded, CancellationToken.None);
            if (item != null) await wishlists.RestoreAsync(item);
            throw;
        }
        // Only once that is accepted: a refused request leaves the files alone.
        int deleted = request.DeleteFiles ? Delete(files, album: job.Display.Kind == ServerJobKind.Album) : 0;
        if (rerun == null) logger.LogInformation("Job {JobId} marked as a wrong download and given up, {DeletedFiles} files deleted", jobId, deleted);
        else logger.LogInformation(
            "Job {JobId} marked as a wrong download: searching again as job {RerunJobId}, edited: {Edited}, peer excluded: {PeerExcluded}, {DeletedFiles} files deleted",
            jobId, rerun.JobId, request.Edited != null, peer != null, deleted);
        return new(rerun, peer, deleted, item?.WishlistId, item?.Id);
    }

    private async Task<JobSummaryDto> SearchAgainAsync(Guid jobId, StoredWishlistItem? item, JobRerunDraftDto? edited, string? withoutPeer, CancellationToken ct)
    {
        var over = withoutPeer == null ? null
            : new DownloadSettingsPatchDto(Search: new(NecessaryCond: new(BannedUsers: new(Append: [withoutPeer]))));
        if (item != null && await wishlists.RetryWrongDownloadAsync(item, edited, over, ct) is { } run) return run;
        // One song of a playlist or file is searched for alone, so the peer is not excluded for the others.
        // Its item is wanted again by now.
        return await RunAloneAsync(jobId, item == null ? null : item with { Excluded = false }, edited, ct,
                over: DownloadSettingsPatchDtoMapper.Combine(new(Skip: new(SkipExisting: false)), over))
            ?? throw new InvalidOperationException("The job's saved request is no longer available.");
    }

    private async Task<List<PersistedTransfer>> ReadDownloadedFilesAsync(Guid jobId, CancellationToken ct)
    {
        if (persistence.TransferHistory is not { } history) return [];
        await persistence.WaitForJobHandoffAsync(jobId, ct, includeSearchResults: false);
        // Cleared from the downloads list, a download is still where these came from.
        var files = new List<PersistedTransfer>();
        string? cursor = null;
        do
        {
            var page = await history.GetTransfersAsync(new(cursor, 500, jobId,
                Direction: TransferDirection.Download, TerminalOutcome: TransferTerminalOutcome.Succeeded, IncludeRemoved: true), ct);
            files.AddRange(page.Items);
            cursor = page.NextCursor;
        } while (cursor != null);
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
