using Microsoft.Extensions.Logging;
using Sockseek.Api;
using Sockseek.Core.Jobs;
using Sockseek.Core.Snapshots;
using Sockseek.Persistence.Runtime;

namespace Sockseek.Server.Persistence;

// A folder interrupted by an unclean shutdown keeps the counts of its last saved
// snapshot, while its members' outcomes can be newer. Recount it from them with
// the live folder's progress rules.
internal static class InterruptedDirectoryRecovery
{
    internal static string? Recount(InterruptedDirectory directory, ILogger logger)
    {
        try
        {
            var folder = RetainedJobPayloadCodec.Read(directory.Folder);
            if (folder is not (AlbumExecutionPayload or RemoteDirectoryExecutionPayload)) return null;
            var progress = new DirectoryProgress();
            progress.EnsureCapacity(directory.Members.Count);
            foreach (var member in directory.Members)
            {
                if (member.LifecycleState != nameof(JobLifecycleState.Terminal)) return null;
                var file = RetainedJobPayloadCodec.Read(member) switch
                {
                    SongJobSnapshotPayload song => song.File,
                    RemoteFileJobSnapshotPayload remote => remote.File,
                    _ => null,
                };
                if (file is null) return null;
                progress.Add(member.Id, file.BytesTransferred, file.FileSize, JobLifecycleState.Terminal,
                    Enum.Parse<JobTerminalOutcome>(member.TerminalOutcome), Enum.Parse<JobSkipReason>(member.SkipReason),
                    file.Reused);
            }
            var summary = progress.Summary;
            JobExecutionPayload recounted = folder switch
            {
                AlbumExecutionPayload album => album with
                {
                    Directory = summary.ApplyTo(album.Directory, directory.PlannedBytes, directory.UnknownFileSizeCount),
                },
                RemoteDirectoryExecutionPayload remote => remote with
                {
                    Directory = summary.ApplyTo(remote.Directory, directory.PlannedBytes, directory.UnknownFileSizeCount),
                },
                _ => throw new InvalidOperationException("Only folder jobs are recounted."),
            };
            return RetainedJobPayloadCodec.Capture(recounted).Value;
        }
        catch (Exception exception)
        {
            logger.LogWarning(exception, "Could not recount interrupted folder {JobId}; it keeps its saved progress.",
                directory.Folder.Id);
            return null;
        }
    }
}
