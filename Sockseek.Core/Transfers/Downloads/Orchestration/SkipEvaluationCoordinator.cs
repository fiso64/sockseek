using Sockseek.Api;
using Sockseek.Core.Jobs;
using Sockseek.Core.Services;
using Sockseek.Core.Settings;

namespace Sockseek.Core.Transfers.Downloads;

internal sealed class SkipEvaluationCoordinator
{
    private sealed record Match(string Path, ExistingFileSource Source, List<string>? PlaylistTracks = null,
        DateTimeOffset? RecordedAt = null);
    private readonly Func<Job, JobContext> getContext;
    private readonly IDownloadRecord? record;
    private readonly ILogger<SkipEvaluationCoordinator> logger;

    public SkipEvaluationCoordinator(
        Func<Job, JobContext> getContext,
        ILogger<SkipEvaluationCoordinator> logger,
        IDownloadRecord? record = null)
    {
        this.record = record;
        this.getContext = getContext;
        this.logger = logger;
    }

    /// <summary>
    /// What the server's record holds for these jobs, read in one go; null where there is no
    /// record. A list hands it to each of its songs' checks in place of a read per song.
    /// </summary>
    public async ValueTask<IReadOnlyDictionary<string, RecordedDownload>?> RecordedAsync(IEnumerable<Job> jobs, CancellationToken token)
    {
        if (record == null) return null;
        var keys = jobs.Select(DownloadIdentity.Of).OfType<string>().ToHashSet(StringComparer.Ordinal);
        return keys.Count == 0 ? new Dictionary<string, RecordedDownload>() : await record.FindAsync(keys, token);
    }

    /// <param name="owner">The list or group the song belongs to.</param>
    /// <param name="recorded">What <see cref="RecordedAsync"/> found for the owner's songs.</param>
    public async ValueTask<bool> TrySetAlreadyExistsAsync(Job owner, SongJob song, DownloadSettings config,
        DownloadOutputFile? index, IReadOnlyDictionary<string, RecordedDownload>? recorded)
    {
        if (!song.CanBeSkipped || song.Cts?.IsCancellationRequested == true) return false;
        if (OnCompleteExecutor.HasUnfinishedExport(owner, song, getContext(owner))) return false;
        Match? match;
        try { match = await FindExistingAsync(song, config, index, recorded, withTracks: false, owner.Cts!.Token); }
        catch (OperationCanceledException) when (owner.Cts?.IsCancellationRequested == true) { return false; }
        if (match == null || song.Cts?.IsCancellationRequested == true) return false;

        JobOutcomeCommitter.Commit(song, JobOutcome.AlreadyExists(match.Path, match.Source, match.RecordedAt));
        AlreadyExists(song);
        return true;
    }

    public async ValueTask<JobOutcome?> TryGetJobAlreadyExistsOutcomeAsync(Job job, JobContext ctx)
    {
        // A file downloaded earlier to another place must not become the input
        // to a converter that may move or delete files. Use the transfer's own
        // destination when resuming work on an unfinished export.
        if (job is not (SongJob or AlbumJob) || !job.CanBeSkipped
            || OnCompleteExecutor.HasUnfinishedExport(job, job as SongJob, ctx))
            return null;
        var token = job.Cts!.Token;
        var match = await FindExistingAsync(job, job.Config, ctx.IndexEditor, await RecordedAsync([job], token),
            withTracks: job is AlbumJob && ctx.PlaylistEditor != null, token);
        if (match == null)
            return null;

        token.ThrowIfCancellationRequested();
        if (job is AlbumJob album) album.ExistingPlaylistTracks = match.PlaylistTracks;
        AlreadyExists(job);
        return JobOutcome.AlreadyExists(match.Path, match.Source, match.RecordedAt);
    }

    public bool TrySetNotFoundLastTime(SongJob song, DownloadOutputFile? indexEditor)
    {
        if (!song.CanBeSkipped || indexEditor == null) return false;
        var prev = indexEditor.PreviousRunResult(song);
        if (prev == null) return false;
        if (IsNotFoundFailure(prev.FailureReason) || prev.State == JobStateOld.NotFoundLastTime)
        {
            JobOutcomeCommitter.Commit(song, JobOutcome.Skipped(JobSkipReason.NotFoundLastTime, NotFoundFailureReasonOrDefault(prev.FailureReason)));
            NotFoundPreviously(song);
            return true;
        }
        return false;
    }

    public JobOutcome? TryGetNotFoundLastTimeOutcome(Job job)
    {
        if (!job.CanBeSkipped) return null;
        var jobCtx = getContext(job);
        if (jobCtx.IndexEditor == null) return null;
        var prev = PreviousRunResult(job, jobCtx.IndexEditor);

        if (prev == null) return null;
        if (!IsNotFoundFailure(prev.FailureReason) && prev.State != JobStateOld.NotFoundLastTime)
            return null;

        NotFoundPreviously(job);
        return JobOutcome.Skipped(JobSkipReason.NotFoundLastTime, NotFoundFailureReasonOrDefault(prev.FailureReason));
    }

    private void AlreadyExists(Job job)
        => DownloadLogMessages.JobDecision(
            logger,
            job.Id,
            "skipped existing output");

    private void NotFoundPreviously(Job job)
        => DownloadLogMessages.JobDecision(
            logger,
            job.Id,
            "skipped because a previous search found no results");

    /// <summary>
    /// The earlier download of a song or album, as long as its files pass skip-check. The
    /// server's record counts exactly as an index entry does, and is asked first.
    /// </summary>
    /// <param name="withTracks">Also find the album's audio files, for a playlist.</param>
    private static async ValueTask<Match?> FindExistingAsync(Job candidate, DownloadSettings config, DownloadOutputFile? index,
        IReadOnlyDictionary<string, RecordedDownload>? recorded, bool withTracks, CancellationToken token)
    {
        if (recorded != null && DownloadIdentity.Of(candidate) is { } key && recorded.TryGetValue(key, out var download)
            && await CheckAsync(new(download.Path, ExistingFileSource.DownloadRecord, RecordedAt: download.DownloadedAt)) is { } known)
            return known;
        var entry = candidate is SongJob listed ? index?.PreviousRunResult(listed, config.Search)
            : index?.PreviousRunResult((AlbumJob)candidate);
        return entry?.State is JobStateOld.Done or JobStateOld.AlreadyExists
            ? await CheckAsync(new(entry.DownloadPath, ExistingFileSource.CompletionHistory)) : null;

        async ValueTask<Match?> CheckAsync(Match match)
        {
            // Without skip-check the entry is enough. Staying synchronous then lets fresh
            // songs enter the download queue in the order the user selected them.
            if (config.Skip.SkipCheck == SkipCheck.Off && !withTracks) return match;
            return await Task.Run(() => CheckFiles(match), token).WaitAsync(token).ConfigureAwait(false);
        }

        Match? CheckFiles(Match match)
        {
            token.ThrowIfCancellationRequested();
            if (candidate is SongJob song)
                return DownloadedFiles.SongPasses(song.Query, match.Path, config) ? match : null;
            var album = ((AlbumJob)candidate).Query;
            if (!DownloadedFiles.AlbumPasses(album, match.Path, config, token)) return null;
            return withTracks ? match with { PlaylistTracks = DownloadedFiles.AlbumTracks(match.Path, album, token) } : match;
        }
    }

    private static IndexEntry? PreviousRunResult(Job job, DownloadOutputFile indexEditor)
        => job switch
        {
            SongJob song => indexEditor.PreviousRunResult(song),
            AlbumJob album => indexEditor.PreviousRunResult(album),
            _ => null,
        };

    private static bool IsNotFoundFailure(JobFailureReason reason)
        => reason is JobFailureReason.NoSearchResults or JobFailureReason.NoMatchingResults;

    private static JobFailureReason NotFoundFailureReasonOrDefault(JobFailureReason reason)
        => IsNotFoundFailure(reason) ? reason : JobFailureReason.NoMatchingResults;
}
