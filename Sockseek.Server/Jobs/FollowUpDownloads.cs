using Sockseek.Api;
using Sockseek.Core;
using Sockseek.Core.Jobs;
using Sockseek.Core.Models;
using Sockseek.Core.Services;
using Sockseek.Core.Settings;

namespace Sockseek.Server;

/// <summary>The job exists but is not taking an answer: it never waited for one, or its selection closed.</summary>
internal sealed class SelectionNotAcceptedException() : InvalidOperationException("The job is not accepting a selection.");

/// <summary>What starting a follow-up download needs from the process that runs the engine.</summary>
internal interface IFollowUpHost
{
    DownloadEngine? Engine { get; }
    DownloadSettings ResolveSettings(Job? sourceJob, Job followUp, SubmissionOptionsDto? options);
    void ValidateRequestedNameFormat(SubmissionOptionsDto? options);
    void ApplyManualSelectionOptions(Job source, Job selected, SubmissionOptionsDto? options);
    Task AcceptAsync(Guid sourceJobId, Job? sourceJob, Job followUp, DownloadSettings settings,
        SubmissionOptionsDto? options, CancellationToken ct);
    JobSummaryDto Summarize(Job job, Guid sourceJobId);
}

/// <summary>
/// Starts downloads from a source job's own results, or resumes a job that is
/// awaiting a selection. The daemon and the local CLI share this implementation.
/// </summary>
internal sealed class FollowUpDownloads(SearchResultReader results, IFollowUpHost host)
{
    /// <summary>
    /// Answers a job whose selection is open (awaiting one, or failed with its
    /// choice still changeable); the same job continues. The engine decides.
    /// </summary>
    public async Task<IReadOnlyList<JobSummaryDto>?> ResumeAsync(
        Guid jobId, JobResultSelectionDto request, CancellationToken ct)
    {
        Validate(request);
        if (request.RequestedMode is not null)
            throw new ArgumentException("requestedMode applies to new downloads, not to an awaited selection.");
        var source = await results.GetSourceAsync(jobId, ct).ConfigureAwait(false);
        if (source is null) return null;
        if (source.RuntimeJob is not { } job)
            throw new SelectionNotAcceptedException();

        if (request.Folder is { } folderRef)
        {
            if (job is not (AlbumJob or AlbumGroupsJob))
                throw new ArgumentException("This job does not take a folder selection.");
            var (folder, albumQuery) = await results.GetFolderAsync(source, folderRef, request.AlbumQuery,
                forRetrieval: false, ct).ConfigureAwait(false);
            folder = JobRequestMapper.ApplyFolderDownloadSelection(folder, request.FolderSelection);
            if (host.Engine?.TryStartManualAlbumSelection(
                jobId,
                folder,
                albumQuery,
                album =>
                {
                    JobRequestMapper.ApplyFolderDownloadSelection(album, request.FolderSelection);
                    host.ApplyManualSelectionOptions(job, album, request.Options);
                },
                out var selectedAlbum) != true)
                throw new SelectionNotAcceptedException();
            return [host.Summarize(selectedAlbum!, jobId)];
        }

        if (job is SongJob)
        {
            if (request.Files!.Count != 1)
                throw new ArgumentException("Manual song jobs require exactly one selected file.");
        }
        else if (job is not SongGroupsJob)
            throw new ArgumentException("This job does not take a file selection.");

        var summaries = new List<JobSummaryDto>();
        foreach (var file in request.Files!)
        {
            var (candidate, _) = await results.GetFileAsync(source, file, ct).ConfigureAwait(false);
            if (host.Engine?.TryStartManualSongSelection(jobId, candidate,
                    song => host.ApplyManualSelectionOptions(job, song, request.Options), out var selectedSong) != true)
                throw new SelectionNotAcceptedException();
            summaries.Add(host.Summarize(selectedSong ?? job, jobId));
        }
        return summaries;
    }

    /// <summary>Starts new downloads from a job's results, in that job's workflow.</summary>
    public async Task<IReadOnlyList<JobSummaryDto>?> StartAsync(
        Guid sourceJobId, JobResultSelectionDto request, CancellationToken ct)
    {
        Validate(request);
        if (request.Folder is not null && request.RequestedMode == ExtractionMode.Song)
            throw new ArgumentException("A directory selection cannot be interpreted as one song.");
        if (request.Folder is null && request.RequestedMode == ExtractionMode.Album)
            throw new ArgumentException("A file selection cannot be interpreted as an album.");
        var source = await results.GetSourceAsync(sourceJobId, ct).ConfigureAwait(false);
        if (source is null) return null;
        var sourceJob = source.RuntimeJob;

        if (request.Folder is { } folderRef)
        {
            var (folder, albumQuery) = await results.GetFolderAsync(source, folderRef, request.AlbumQuery,
                forRetrieval: false, ct).ConfigureAwait(false);
            folder = JobRequestMapper.ApplyFolderDownloadSelection(folder, request.FolderSelection);

            if (request.RequestedMode == ExtractionMode.General)
            {
                var directoryJob = JobRequestMapper.CreateRemoteDirectoryDownload(folder, request.FolderSelection);
                directoryJob.ItemName = source.ItemName;
                directoryJob.WorkflowId = source.WorkflowId;
                host.ValidateRequestedNameFormat(request.Options);
                return [await AcceptAsync(sourceJobId, sourceJob, directoryJob, request.Options, ct).ConfigureAwait(false)];
            }
            if (albumQuery == null)
                throw new ArgumentException("Album downloads from this job require an album query.");

            AlbumJob albumJob = sourceJob is not null
                ? JobRequestMapper.CreateAlbumSelectionFollowUp(sourceJob, folder, albumQuery, request.FolderSelection)
                : new AlbumJob(new AlbumQuery(albumQuery))
                    {
                        ResolvedTarget = folder,
                        ItemName = source.ItemName,
                        WorkflowId = source.WorkflowId,
                        DownloadBehaviorPolicy = new DownloadBehaviorPolicy(),
                    };
            if (sourceJob is null) JobRequestMapper.ApplyFolderDownloadSelection(albumJob, request.FolderSelection);
            albumJob.SelectionSource = JobSelectionSource.ManualSearch;
            return [await AcceptAsync(sourceJobId, sourceJob, albumJob, request.Options, ct).ConfigureAwait(false)];
        }

        // Every file is found before the first one starts, so a request that names a missing one starts none.
        var followUps = new List<Job>();
        foreach (var file in request.Files!)
        {
            var (candidate, searchQuery) = await results.GetFileAsync(source, file, ct).ConfigureAwait(false);
            Job followUp = sourceJob is not null
                ? JobRequestMapper.CreateFileSelectionFollowUp(sourceJob, candidate, request.RequestedMode)
                : request.RequestedMode == ExtractionMode.General || !Utils.IsMusicFile(candidate.Filename)
                    ? new RemoteFileJob(candidate.Target)
                    : new SongJob(Searcher.InferSongQuery(candidate.Filename, new SongQuery { Title = searchQuery ?? "" }))
                        { ResolvedTarget = candidate, ExactTarget = candidate.Target };
            followUp.SelectionSource = JobSelectionSource.ManualSearch;
            followUp.ItemName = source.ItemName;
            followUp.WorkflowId = source.WorkflowId;
            followUps.Add(followUp);
        }
        if (followUps.All(followUp => followUp is RemoteFileJob)) host.ValidateRequestedNameFormat(request.Options);
        var summaries = new List<JobSummaryDto>();
        foreach (var followUp in followUps)
            summaries.Add(await AcceptAsync(sourceJobId, sourceJob, followUp, request.Options, ct).ConfigureAwait(false));
        return summaries;
    }

    private static void Validate(JobResultSelectionDto request)
    {
        ArgumentNullException.ThrowIfNull(request);
        bool files = request.Files is { Count: > 0 };
        if (files == (request.Folder is not null))
            throw new ArgumentException("Choose either files or one folder.");
    }

    private async Task<JobSummaryDto> AcceptAsync(
        Guid sourceJobId, Job? sourceJob, Job followUp, SubmissionOptionsDto? options, CancellationToken ct)
    {
        var settings = host.ResolveSettings(sourceJob, followUp, options);
        await host.AcceptAsync(sourceJobId, sourceJob, followUp, settings, options, ct).ConfigureAwait(false);
        return host.Summarize(followUp, sourceJobId);
    }
}
