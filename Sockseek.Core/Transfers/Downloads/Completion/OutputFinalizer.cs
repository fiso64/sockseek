using Sockseek.Api;
using Sockseek.Core.Jobs;
using Sockseek.Core.Models;
using Sockseek.Core.Settings;
using Microsoft.Extensions.Logging.Abstractions;

namespace Sockseek.Core.Services;

internal sealed record InitialDownloadTarget(string Path, bool PublishToDuplicateCache);

internal sealed record OutputFinalizationResult(JobOutcome Outcome, FileOrganizationException? OrganizationException)
{
    public static OutputFinalizationResult Completed(JobOutcome outcome)
        => new(outcome, null);

    public static OutputFinalizationResult Failed(FileOrganizationException exception, string? retainedPath = null)
        => new(
            JobOutcome.Failed(
                JobFailureReason.Other,
                retainedPath == null
                    ? exception.Message
                    : $"{exception.Message}{Environment.NewLine}Downloaded payload retained at: {retainedPath}",
                Diagnostics.ExceptionText.Detail(exception)),
            exception);
}

// Owns the post-download boundary where a temporary/staged path becomes the
// user-visible final path. A job should not commit success until this layer has
// either published the final duplicate-cache entry or returned a failure outcome.
internal sealed class OutputFinalizer
{
    private readonly DownloadFileOperations files;
    private readonly DownloadEvents? events;
    private readonly ILogger<OutputFinalizer> logger;

    public OutputFinalizer(
        DownloadFileOperations files,
        DownloadEvents? events = null,
        ILogger<OutputFinalizer>? logger = null)
    {
        this.files = files;
        this.events = events;
        this.logger = logger ?? NullLogger<OutputFinalizer>.Instance;
    }

    public static InitialDownloadTarget GetInitialDownloadTarget(
        DownloadSettings config, FileDownloadJob file, FileManager organizer, PeerFileTarget target)
    {
        if (!config.Output.PlacesAfterDownload)
        {
            // An earlier attempt staged under a format that read the file has no final path to keep.
            string? retained = OutputStaging.Contains(file.RetainedDestination, config.Output) ? null : file.RetainedDestination;
            return new(retained ?? organizer.PlannedPath(file, target), PublishToDuplicateCache: true);
        }
        string sourceName = Utils.FitPathComponent(Utils.GetFileNameSlsk(target.Filename).CleanPath(config.Output.InvalidReplaceStr));
        return new(Path.Join(OutputStaging.Root(config.Output), file.Id.ToString("N"), sourceName), PublishToDuplicateCache: false);
    }

    /// <summary>Where a fallback source writes the song, without the extension it chooses.</summary>
    public static string GetFallbackDownloadPathNoExt(
        DownloadSettings config, SongJob song, FileManager organizer, string sourceName)
    {
        if (!config.Output.PlacesAfterDownload)
            return organizer.PlannedPath(song, target: null, fallbackFilename: sourceName + ".mp3", withExtension: false);
        // yt-dlp stages its partial files beside this path, so it shares the staging root.
        return Path.Join(OutputStaging.Root(config.Output),
            Utils.FitPathComponent(sourceName.ReplaceInvalidChars(config.Output.InvalidReplaceStr)));
    }

    public ValueTask<OutputFinalizationResult> FinalizeSongPlacementAsync(
        SongJob song,
        Job parentJob,
        JobOutcome outcome,
        FileManager organizer,
        bool finalizePlacement,
        bool allowOverwrite)
    {
        if (outcome.TerminalOutcome != JobTerminalOutcome.Succeeded || !finalizePlacement)
            return ValueTask.FromResult(OutputFinalizationResult.Completed(outcome));

        return files.WithCacheAsync(cache =>
        {
            song.UpdateActivity(JobActivityPhase.Organizing);
            try
            {
                bool skipped = false;
                organizer.OrganizeDownloadedFile(song, (file, destination, cleanupRoot) =>
                    PlaceFile(cache, file, destination, cleanupRoot, parentJob, allowOverwrite, out skipped));
                if (skipped)
                    return OutputFinalizationResult.Completed(JobOutcome.AlreadyExists(song.DownloadPath));
                EnsureFileLeftStaging(song, parentJob.Config.Output);
                PublishDownloadedFileCache(cache, song, outcome);
                return OutputFinalizationResult.Completed(outcome);
            }
            catch (Exception ex)
            {
                var organizationException = AsOrganizationException(ex, song.DownloadPath, targetPath: null);
                LogOrganizationFailure(song, organizationException);
                return OutputFinalizationResult.Failed(
                    organizationException,
                    RetainedStagedPayload(song.DownloadPath, parentJob.Config.Output));
            }
        });
    }

    public ValueTask<OutputFinalizationResult> FinalizeAlbumPlacementAsync(
        AlbumJob album,
        FileManager organizer,
        List<FileDownloadJob>? chosenFiles,
        JobOutcome outcome,
        bool allowOverwrite)
    {
        var filesToOrganize = (chosenFiles ?? []).Distinct().ToList();
        if (filesToOrganize.Count == 0)
            return ValueTask.FromResult(OutputFinalizationResult.Completed(outcome));

        return files.WithCacheAsync(cache =>
        {
            var previousPaths = filesToOrganize.Select(file => (File: file, Path: file.DownloadPath)).ToArray();
            try
            {
                if (!string.IsNullOrEmpty(album.DownloadPath))
                    organizer.OrganizeAlbum(album, filesToOrganize,
                        placeFile: (file, destination, cleanupRoot) =>
                        {
                            string path = PlaceFile(cache, file, destination, cleanupRoot, album, allowOverwrite, out bool skipped);
                            if (skipped) JobOutcomeCommitter.Commit(file, JobOutcome.AlreadyExists(path));
                            return path;
                        });
                EnsureAlbumFilesLeftStaging(album, chosenFiles, outcome);
                RefreshSuccessfulAlbumPath(album, filesToOrganize, outcome);
                PublishDownloadedFileCache(cache, chosenFiles);
                return OutputFinalizationResult.Completed(outcome);
            }
            catch (Exception ex)
            {
                var strandedPath = SuccessfulFiles(chosenFiles)
                    .Select(file => file.DownloadPath)
                    .FirstOrDefault(path => OutputStaging.Contains(path, album.Config.Output));
                var organizationException = AsOrganizationException(ex, strandedPath, album.DownloadPath);
                LogOrganizationFailure(album, organizationException);
                return OutputFinalizationResult.Failed(
                    organizationException,
                    RetainedStagedPayload(strandedPath, album.Config.Output));
            }
            finally
            {
                // Album-owned placement can move children that are already
                // terminal. Their live/retained metadata still needs the new
                // path, including files moved before a later sibling failed.
                foreach (var (file, previousPath) in previousPaths)
                    if (!string.Equals(previousPath, file.DownloadPath, StringComparison.Ordinal))
                    {
                        if (file.DownloadPath is { } path) events?.RaiseTransferOutputChanged(file, path);
                        events?.RaiseJobStateChanged(file);
                    }
            }
        });
    }

    private void LogOrganizationFailure(Job job, FileOrganizationException exception)
    {
        DownloadLogMessages.ComponentFailed(
            logger,
            exception,
            "output-organization",
            job.Id);
        events?.RaiseJobMessage(
            job,
            LogLevel.Error,
            null,
            "download completed, but organizing the output failed");
    }

    private static void PublishDownloadedFileCache(DownloadFileOperations.Cache cache, SongJob song, JobOutcome outcome)
    {
        if (outcome.TerminalOutcome == JobTerminalOutcome.Succeeded)
            PublishDownloadedFile(cache, song);
    }

    private static void PublishDownloadedFileCache(DownloadFileOperations.Cache cache, IEnumerable<FileDownloadJob>? files)
    {
        if (files == null) return;
        foreach (var file in files)
            if (file.TerminalOutcome == JobTerminalOutcome.Succeeded)
                PublishDownloadedFile(cache, file);
    }

    private static void PublishDownloadedFile(DownloadFileOperations.Cache cache, FileDownloadJob file)
    {
        PeerFileTarget? target = file switch
        {
            SongJob song => song.ResolvedPeerTarget,
            RemoteFileJob remote => remote.Target,
            _ => null,
        };
        if (target == null || string.IsNullOrEmpty(file.DownloadPath)) return;
        if (file.Config != null && OutputStaging.Contains(file.DownloadPath, file.Config.Output)) return;
        cache.Publish(file.DownloadPath, target, file.WorkflowId);
    }

    private static string PlaceFile(
        DownloadFileOperations.Cache cache, FileDownloadJob file, string destination, string cleanupRoot,
        Job parentJob, bool allowOverwrite, out bool skipped)
    {
        string source = file.DownloadPath!;
        var output = parentJob.Config.Output;
        // Interactive selections never replace or skip existing files; collisions get numbered names.
        bool selection = file.IsHandPicked || parentJob.IsHandPicked;
        var placed = cache.PlaceFile(source, destination, cleanupRoot,
            allowOverwrite: !selection && allowOverwrite,
            replaceExisting: selection ? null : path => !DownloadedFiles.KeepExistingOutput(file as SongJob, path, inFolder: parentJob is DirectoryDownloadJob));
        skipped = placed.Matched && !selection;
        if (placed.Matched && OutputStaging.Contains(source, output))
            Utils.DeleteFileAndParentsIfEmpty(source, cleanupRoot);
        return placed.Path;
    }

    // TODO: The original transfers of restored files keep their incomplete-album
    // path in transfer history. A retry's file jobs are new, so the server would
    // have to find those transfers by workflow, peer file and old path, store the
    // new path, and republish any still in live state.
    public async ValueTask RestoreCompletedAlbumFiles(AlbumJob album)
        => _ = await files.WithCacheAsync(cache =>
        {
            foreach (var child in album.FolderJobs)
            {
                if (child.PathBeforeIncompleteMove is not { } destination || child.DownloadPath is not { } source) continue;
                var placed = cache.PlaceFile(source, destination, album.Config.ResolveIncompleteAlbumAction().Path);
                cache.InvalidatePath(source);
                child.DownloadPath = placed.Path;
                child.PathBeforeIncompleteMove = null;
                events?.RaiseJobStateChanged(child);
            }
            return true;
        });

    public async Task HandleIncompleteAlbumAsync(AlbumJob job, AlbumFolder folder, ResolvedIncompleteAlbumAction action, DownloadSettings config)
    {
        if (action.Kind == IncompleteAlbumActionKind.Keep)
            return;

        var failedAlbumPath = action.Path;
        var outputParentDir = config.Output.ParentDir;
        var tracks = job.EnsureFolderJobs(folder);
        var filesToHandle = await files.WithCacheAsync(_ => tracks
            .Where(song => IsIncompleteAlbumActionFile(song, config.Output)).ToList());

        if (filesToHandle.Count == 0)
        {
            DownloadLogMessages.JobDecision(
                logger,
                job.Id,
                "incomplete album action not needed",
                0);
            return;
        }

        if (action.Kind == IncompleteAlbumActionKind.Delete)
        {
            events?.RaiseJobStatus(job, "deleting files");
        }
        else if (action.Kind == IncompleteAlbumActionKind.Move)
        {
            if (string.IsNullOrEmpty(outputParentDir))
                throw new InvalidOperationException("Cannot move incomplete album files because Output.ParentDir is not set.");
            if (string.IsNullOrEmpty(failedAlbumPath))
                throw new InvalidOperationException("Cannot move incomplete album files because incomplete album action path is not set.");

            events?.RaiseJobStatus(job, $"moving to {failedAlbumPath}");
        }

        foreach (var af in filesToHandle)
        {
            var downloadPath = af.DownloadPath!;
            try
            {
                await files.WithCacheAsync(cache =>
                {
                    if (action.Kind == IncompleteAlbumActionKind.Delete)
                    {
                        cache.InvalidatePath(downloadPath);
                        File.Delete(downloadPath);
                    }
                    else if (action.Kind == IncompleteAlbumActionKind.Move)
                    {
                        var relativeBase = outputParentDir
                            ?? throw new InvalidOperationException("Cannot move incomplete album files because Output.ParentDir is not set.");
                        var targetBase = failedAlbumPath
                            ?? throw new InvalidOperationException("Cannot move incomplete album files because incomplete album action path is not set.");
                        var newPath = Path.Join(targetBase, Path.GetRelativePath(relativeBase, downloadPath));
                        Directory.CreateDirectory(Path.GetDirectoryName(newPath)!);
                        if (config.Skip.SkipExisting && File.Exists(newPath))
                            throw new IOException($"Output path already exists: '{newPath}'.");
                        cache.InvalidatePath(newPath);
                        cache.InvalidatePath(downloadPath);
                        Utils.Move(downloadPath, newPath);
                        af.PathBeforeIncompleteMove = downloadPath;
                        af.DownloadPath = newPath;
                        events?.RaiseTransferOutputChanged(af, newPath);
                        events?.RaiseJobStateChanged(af);
                    }

                    var downloadParent = Path.GetDirectoryName(downloadPath);
                    if (!string.IsNullOrEmpty(downloadParent) && !string.IsNullOrEmpty(outputParentDir))
                        Utils.DeleteAncestorsIfEmpty(downloadParent, outputParentDir);
                    return true;
                });
            }
            catch (Exception e)
            {
                DownloadLogMessages.ComponentFailed(
                    logger,
                    e,
                    "incomplete-album-action",
                    job.Id);
                events?.RaiseJobMessage(
                    job,
                    LogLevel.Error,
                    null,
                    "unable to move or delete a completed file after the album failed");
            }
        }

        if (action.Kind == IncompleteAlbumActionKind.Delete)
            events?.RaiseJobStatus(job, "deleted files");
        else if (action.Kind == IncompleteAlbumActionKind.Move)
            events?.RaiseJobStatus(job, $"moved to {failedAlbumPath}");
    }

    static bool IsIncompleteAlbumActionFile(FileDownloadJob file, OutputSettings output)
        => file.TerminalOutcome == JobTerminalOutcome.Succeeded
            && !string.IsNullOrEmpty(file.DownloadPath)
            && !OutputStaging.Contains(file.DownloadPath, output)
            && !file.DownloadPath.EndsWith(".incomplete", StringComparison.OrdinalIgnoreCase)
            && File.Exists(file.DownloadPath);

    private static void EnsureFileLeftStaging(SongJob song, OutputSettings output)
    {
        if (!OutputStaging.Contains(song.DownloadPath, output))
            return;

        throw new FileOrganizationException(
            $"Finalization left the downloaded file in Sockseek staging: '{song.DownloadPath}'.",
            song.DownloadPath!,
            "",
            new InvalidOperationException("A leaf that owns final placement cannot commit from staging."));
    }

    private static void EnsureAlbumFilesLeftStaging(
        AlbumJob album,
        IEnumerable<FileDownloadJob>? chosenFiles,
        JobOutcome outcome)
    {
        if (outcome.TerminalOutcome != JobTerminalOutcome.Succeeded)
            return;

        var stranded = SuccessfulFiles(chosenFiles)
            .FirstOrDefault(file => OutputStaging.Contains(file.DownloadPath, album.Config.Output));
        if (stranded == null)
            return;

        throw new FileOrganizationException(
            $"Album finalization left a downloaded file in Sockseek staging: '{stranded.DownloadPath}'.",
            stranded.DownloadPath!,
            album.DownloadPath ?? "",
            new InvalidOperationException("A successful album cannot retain a successfully downloaded child in staging."));
    }

    private static IEnumerable<FileDownloadJob> SuccessfulFiles(IEnumerable<FileDownloadJob>? chosenFiles)
        => (chosenFiles ?? [])
            .Where(file => file.TerminalOutcome == JobTerminalOutcome.Succeeded)
            .Distinct();

    private static void RefreshSuccessfulAlbumPath(
        AlbumJob album,
        IEnumerable<FileDownloadJob> files,
        JobOutcome outcome)
    {
        if (outcome.TerminalOutcome != JobTerminalOutcome.Succeeded)
            return;

        var finalizedPaths = files
            .Where(file => file.IsSuccessfulTerminal)
            .Select(file => file.DownloadPath)
            .Where(path => !string.IsNullOrWhiteSpace(path) && !OutputStaging.Contains(path, album.Config.Output))
            .Cast<string>()
            .ToList();
        if (finalizedPaths.Count > 0)
            album.DownloadPath = Utils.GreatestCommonDirectory(finalizedPaths);
    }

    private static FileOrganizationException AsOrganizationException(
        Exception exception,
        string? sourcePath,
        string? targetPath)
        => exception as FileOrganizationException
            ?? new FileOrganizationException(
                "Failed to finalize downloaded file placement.",
                sourcePath ?? "",
                targetPath ?? "",
                exception);

    private static string? RetainedStagedPayload(string? path, OutputSettings output)
        => OutputStaging.Contains(path, output) && File.Exists(path)
            ? path
            : null;
}
