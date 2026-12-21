using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.Extensions.Options;
using Sockseek.Api;
using Sockseek.Core;
using Sockseek.Core.Services;
using Sockseek.Core.Settings;
using Sockseek.Core.Snapshots;
using Sockseek.Persistence.Lidarr;
using Sockseek.Server.Persistence;

namespace Sockseek.Server.Lidarr;

public enum LidarrDownloadState { Queued, Downloading, Completed, Failed }

/// <param name="Directory">Where the album is once it is completed.</param>
public sealed record LidarrDownload(Guid Id, LidarrOffer Offer, LidarrDownloadState State, double Percent, string Directory, string? Failure);

/// <summary>
/// The albums Lidarr has downloading here, as with any download client. Each has a directory of its own
/// and keeps its ID through a restart.
/// </summary>
public sealed class LidarrDownloads(LidarrConnection connection, LidarrImports imports, PersistenceCoordinator persistence,
    JobSubmissions submissions, JobReadService jobs, EngineSupervisor supervisor, IOptions<ServerOptions> options,
    ILogger<LidarrDownloads> logger) : BackgroundService
{
    /// <summary>
    /// Where every download for Lidarr gets a directory of its own. Created when asked for, as Lidarr reports one
    /// that is not there as a problem.
    /// </summary>
    public string DownloadDirectory
    {
        get
        {
            var settings = submissions.SettingsResolver.ResolveWithOptions(submissions.DefaultDownloadSettings,
                new JobSettingsContext(Guid.Empty, null, JobSnapshotKind.Album, SourceInputType: InputType.Lidarr),
                new SubmissionOptionsDto(OutputParentDir: options.Value.Lidarr.OutputDir), JobSettingsInheritance.None);
            return Directory.CreateDirectory(OutputScope.OutputParentDir(settings.Output)).FullName;
        }
    }

    public override async Task StartAsync(CancellationToken ct)
    {
        if (persistence.Lidarr != null) await ForgetInterruptedJobsAsync(ct);
        await base.StartAsync(ct);
    }

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        try { await RestartInterruptedAsync(ct); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
    }

    /// <returns>What Lidarr knows the download by.</returns>
    public async Task<Guid> DownloadAsync(LidarrOffer offer, CancellationToken ct)
    {
        if (LidarrQuality.All.All(quality => quality.Name != offer.Quality)) throw new ArgumentException("This offer cannot be downloaded.");
        _ = connection.Store;
        var id = Guid.CreateVersion7();
        await StartAsync(id, offer, ct);
        return id;
    }

    private async Task StartAsync(Guid id, LidarrOffer offer, CancellationToken ct)
    {
        string name = Utils.FitPathComponent(offer.Title.ReplaceInvalidChars(" ", windows: true).Trim(' ', '.'));
        string parent = DownloadDirectory, directory = Path.Join(parent, name);
        for (int copy = 2; Directory.Exists(directory); copy++) directory = Path.Join(parent, $"{name} ({copy})");
        Directory.CreateDirectory(directory);
        var quality = LidarrQuality.All.First(quality => quality.Name == offer.Quality);
        var job = await submissions.SubmitJobAsync(new AlbumJobDraftDto(LidarrMatching.Query(offer.Artist, offer.Album)), new SubmissionOptionsDto(
            DownloadSettings: new(
                // Lidarr names and sorts the files: here they keep the names that tell which track they are.
                // It imports everything in the directory, so nothing of a folder that failed may stay there.
                Output: new(ParentDir: directory, NameFormat: "", IncompleteAlbumAction: new(Kind: IncompleteAlbumActionKind.Delete)),
                Skip: new(SkipExisting: false, SkipNotFound: false),
                Search: new(NecessaryCond: quality.Conditions, StrictAlbumQuality: true,
                    NecessaryFolderCond: new(MinTrackCount: offer.TrackCount, MaxTrackCount: offer.TrackCount)))), ct, prepare: run => run.SourceInputType = InputType.Lidarr);
        await connection.Store.SaveDownloadAsync(new(id, job.JobId, JsonSerializer.Serialize(offer), directory), CancellationToken.None);
        logger.LogInformation("Lidarr download {DownloadId} of album {AlbumId} started as job {JobId}", id, offer.AlbumId, job.JobId);
    }

    /// <summary>The downloads Lidarr started and has not removed.</summary>
    public async Task<IReadOnlyList<LidarrDownload>> GetDownloadsAsync(CancellationToken ct)
    {
        var downloads = new List<LidarrDownload>();
        var rows = await connection.Store.ReadDownloadsAsync(ct);
        var known = (await jobs.LookupJobsAsync(new([.. rows.Select(row => row.JobId)]), ct)).ToDictionary(job => job.JobId);
        foreach (var row in rows)
        {
            var lifecycle = known.GetValueOrDefault(row.JobId)?.Lifecycle;
            var (current, failure) = lifecycle switch
            {
                // Between its old job and its new one.
                _ when interrupted.ContainsKey(row.Id) => (LidarrDownloadState.Queued, null),
                // Its history entry was removed. The files tell whether it had finished.
                null => Directory.Exists(row.Directory) && Directory.EnumerateFiles(row.Directory, "*", SearchOption.AllDirectories).Any()
                    ? (LidarrDownloadState.Completed, null) : (LidarrDownloadState.Failed, "Sockseek no longer has this download."),
                { LifecycleState: not JobLifecycleState.Terminal } => (LidarrDownloadState.Downloading, null),
                { TerminalOutcome: JobTerminalOutcome.Succeeded } => (LidarrDownloadState.Completed, (string?)null),
                // Started again once the daemon is back.
                _ when Interrupted(lifecycle) => (LidarrDownloadState.Queued, null),
                _ => (LidarrDownloadState.Failed, lifecycle.FailureMessage ?? $"The download failed: {(lifecycle.FailureReason == JobFailureReason.None ? lifecycle.TerminalOutcome : lifecycle.FailureReason)}."),
            };
            double? percent = current == LidarrDownloadState.Downloading
                ? ((await jobs.GetJobAsync(row.JobId, ct))?.Payload as AlbumJobPayloadDto)?.Directory.ProgressPercent : null;
            downloads.Add(new(row.Id, LidarrOffer.Of(row), current, percent ?? 0, row.Directory, failure));
        }
        return downloads;
    }

    /// <summary>Lidarr is done with a download, or gave it up. Nothing happens when it is not known.</summary>
    public async Task RemoveAsync(Guid id, bool deleteFiles, CancellationToken ct)
    {
        await changing.WaitAsync(ct);
        try
        {
            if ((await connection.Store.ReadDownloadsAsync(ct)).FirstOrDefault(row => row.Id == id) is not { } row) return;
            if (supervisor.CancelJob(row.JobId)) await jobs.WaitForEndAsync(row.JobId, ct);
            await connection.Store.RemoveDownloadAsync(id, CancellationToken.None);
            imports.Forget(id);
            interrupted.TryRemove(id, out _);
            if (deleteFiles) DeleteFiles(row);
            logger.LogInformation("Lidarr removed download {DownloadId} (job {JobId})", id, row.JobId);
        }
        finally { changing.Release(); }
    }

    private void DeleteFiles(StoredLidarrDownload row)
    {
        try { if (Directory.Exists(row.Directory)) Directory.Delete(row.Directory, recursive: true); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(exception, "The files of Lidarr download {DownloadId} could not be deleted", row.Id);
        }
    }

    private static bool Interrupted(JobLifecycleFieldsDto lifecycle) => lifecycle.FailureReason == JobFailureReason.Interrupted
        || lifecycle is { TerminalOutcome: JobTerminalOutcome.Cancelled, CancellationSource: JobCancellationSource.InternalEngine };

    // A restart stops every download. The engine resumes only the files that had begun, which rarely makes
    // an album, so those of Lidarr are started again as a whole instead.
    private readonly ConcurrentDictionary<Guid, StoredLidarrDownload> interrupted = [];
    // Starting a download again would bring back one that Lidarr removes at that moment.
    private readonly SemaphoreSlim changing = new(1);

    private async Task ForgetInterruptedJobsAsync(CancellationToken ct)
    {
        foreach (var row in await connection.Store.ReadDownloadsAsync(ct))
        {
            try
            {
                if (await persistence.JobHistory!.GetJobAsync(row.JobId, ct) is not { } stored
                    || !Interrupted(HistoricalJobDtoMapper.ToSummary(stored).Lifecycle)) continue;
                await jobs.DeleteSubmissionAsync(stored.SubmissionId!.Value, ct);
                DeleteFiles(row);
                interrupted[row.Id] = row;
            }
            // One download must not keep the daemon from starting.
            catch (Exception exception) when (!ct.IsCancellationRequested)
            {
                logger.LogError(exception, "Interrupted Lidarr download {DownloadId} could not be prepared to start again", row.Id);
            }
        }
    }

    private async Task RestartInterruptedAsync(CancellationToken ct)
    {
        foreach (var row in interrupted.Values.OrderBy(row => row.Id))
        {
            await changing.WaitAsync(ct);
            try
            {
                // Lidarr may have removed it meanwhile.
                if (interrupted.ContainsKey(row.Id)) await StartAsync(row.Id, LidarrOffer.Of(row), ct);
            }
            catch (Exception exception) when (!ct.IsCancellationRequested)
            {
                logger.LogError(exception, "Lidarr download {DownloadId} could not be started again", row.Id);
            }
            finally
            {
                interrupted.TryRemove(row.Id, out _);
                changing.Release();
            }
        }
    }
}
