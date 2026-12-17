using Sockseek.Api;
using Sockseek.Core.Jobs;
using Sockseek.Core.Services;

namespace Sockseek.Core.Transfers.Downloads;

internal sealed class SkipEvaluationCoordinator
{
    internal sealed record Match(string Path, ExistingFileSource Source, List<string>? PlaylistTracks = null,
        DateTimeOffset? RecordedAt = null);
    private readonly Func<Job, JobContext> getContext;
    private readonly IDownloadRecord? record;
    private readonly Action<Job> raiseBuildingMusicDirectoryIndex;
    private readonly ILogger<SkipEvaluationCoordinator> logger;

    public SkipEvaluationCoordinator(
        Func<Job, JobContext> getContext,
        Action<Job> raiseBuildingMusicDirectoryIndex,
        ILogger<SkipEvaluationCoordinator> logger,
        IDownloadRecord? record = null)
    {
        this.record = record;
        this.getContext = getContext;
        this.raiseBuildingMusicDirectoryIndex = raiseBuildingMusicDirectoryIndex;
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

    public async ValueTask<bool> TrySetAlreadyExistsAsync(Job job, SongJob song, TrackSkipperContext skipCtx)
    {
        if (!song.CanBeSkipped || song.Cts?.IsCancellationRequested == true) return false;
        var ctx = getContext(job);
        if (OnCompleteExecutor.HasUnfinishedExport(job, song, ctx)) return false;
        Match? match;
        try
        {
            skipCtx.recorded ??= await RecordedAsync([song], job.Cts!.Token);
            match = await FindExistingAsync(job, ctx, song, skipCtx);
        }
        catch (OperationCanceledException) when (job.Cts?.IsCancellationRequested == true) { return false; }
        if (song.Cts?.IsCancellationRequested == true) return false;

        if (match != null)
        {
            JobOutcomeCommitter.Commit(song, JobOutcome.AlreadyExists(match.Path, match.Source, match.RecordedAt));
            AlreadyExists(song);
        }

        return match != null;
    }

    public async ValueTask<JobOutcome?> TryGetJobAlreadyExistsOutcomeAsync(Job job, JobContext ctx)
    {
        // A name or tag match in a separate library must not become the input
        // to a converter that may move or delete files. Use the transfer's own
        // destination when resuming work on an unfinished export.
        if (!job.CanBeSkipped || OnCompleteExecutor.HasUnfinishedExport(job, job as SongJob, ctx))
            return null;
        var skipCtx = TrackSkipperContext.From(ctx, job.Config.Skip, job.Config.ResolveSearchSettings());
        if (job is not (SongJob or AlbumJob)) return null;
        skipCtx.recorded = await RecordedAsync([job], job.Cts!.Token);
        var match = await FindExistingAsync(job, ctx, job, skipCtx);
        if (match == null)
            return null;

        job.Cts!.Token.ThrowIfCancellationRequested();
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

    private ValueTask<Match?> FindExistingAsync(Job owner, JobContext ctx, Job candidate, TrackSkipperContext skipCtx)
        => FindExistingAsync(ctx, candidate, skipCtx, owner.Cts!.Token, () => raiseBuildingMusicDirectoryIndex(owner));

    internal static async ValueTask<Match?> FindExistingAsync(JobContext ctx, Job candidate,
        TrackSkipperContext skipCtx, CancellationToken token, Action? buildingLibrary = null)
    {
        skipCtx.CancellationToken = token;
        if (ctx.IndexSkipper is { } index)
        {
            // The server's record counts exactly as an index entry does, and is asked first.
            if (skipCtx.Recorded(candidate) is { } recorded)
            {
                var recordCtx = skipCtx;
                recordCtx.recordedPath = recorded.Path;
                if (await LookupAsync(index, recordCtx) is { } known)
                    return known with { Source = ExistingFileSource.DownloadRecord, RecordedAt = recorded.DownloadedAt };
            }
            if (await LookupAsync(index, skipCtx) is { } listed) return listed;
        }
        foreach (var folder in ctx.MusicFolderSkippers)
        {
            if (!folder.IndexIsBuilt)
                await folder.EnsureIndexAsync(token, buildingLibrary);
            if (await LookupAsync(folder, skipCtx) is { } match) return match;
        }
        return null;

        async ValueTask<Match?> LookupAsync(TrackSkipper skipper, TrackSkipperContext skipCtx)
        {
            if (skipper is IndexSkipper)
            {
                // A miss needs no disk access. Keep it synchronous so fresh songs
                // enter the download queue in the order the user selected them.
                var path = IndexSkipper.CompletedPath(candidate, skipCtx);
                if (path == null) return null;
                if (!skipCtx.checkFileExists && (candidate is SongJob || ctx.PlaylistEditor == null))
                    return new(path, ExistingFileSource.CompletionHistory);
            }
            return await Task.Run(() => MatchIn(skipper, skipCtx), token).WaitAsync(token).ConfigureAwait(false);
        }

        Match? MatchIn(TrackSkipper skipper, TrackSkipperContext skipCtx)
        {
            token.ThrowIfCancellationRequested();
            string? path;
            if (candidate is SongJob song)
            {
                if (!skipper.SongExists(song, skipCtx, out path) || path == null) return null;
            }
            else
            {
                var album = (AlbumJob)candidate;
                List<string>? tracks = ctx.PlaylistEditor is null ? null : [];
                if (!skipper.AlbumExists(album, skipCtx, out path, tracks) || path == null) return null;
                return new(path, SourceOf(skipper), tracks);
            }
            return new(path, SourceOf(skipper));
        }
    }

    private static ExistingFileSource SourceOf(TrackSkipper skipper)
        => skipper is IndexSkipper
            ? ExistingFileSource.CompletionHistory : ExistingFileSource.Library;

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
