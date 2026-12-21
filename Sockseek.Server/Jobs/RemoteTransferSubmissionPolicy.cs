using Sockseek.Api;
using Sockseek.Core.Jobs;
using Sockseek.Core.Settings;

namespace Sockseek.Server;

public static class RemoteTransferSubmissionPolicy
{
    /// <summary>
    /// Refuses settings given with a remote file or folder itself that do not apply to it. Settings it
    /// shares with other jobs, from a list or the submission, are for those they apply to.
    /// Start, Review and local CLI validate the same tree.
    /// </summary>
    /// <param name="own">The settings given with this job itself.</param>
    /// <returns>Whether the job leads to nothing but remote files and folders.</returns>
    public static bool ValidateOverrides(
        Job job,
        DownloadSettings settings,
        DownloadSettingsPatchDto? own,
        Func<DownloadSettings, Job, DownloadSettings> resolveChildSettings,
        IReadOnlyList<JobDraftDto>? childDrafts = null)
    {
        if (job is not JobList list)
        {
            bool remote = ((JobSettingsContext)job).IsOrdinaryRemoteTransfer(settings);
            if (remote && own != null) RemoteTransferSettingsValidator.ValidateExplicitPatch(own);
            return remote;
        }

        bool onlyRemote = list.Jobs.Count > 0;
        for (int index = 0; index < list.Jobs.Count; index++)
        {
            // Without settings of their own, the first other job settles it.
            if (childDrafts is null && !onlyRemote) break;
            Job child = list.Jobs[index];
            JobDraftDto? draft = childDrafts is not null && index < childDrafts.Count ? childDrafts[index] : null;
            onlyRemote &= ValidateOverrides(child, resolveChildSettings(settings, child),
                draft?.DownloadSettings, resolveChildSettings, (draft as JobListJobDraftDto)?.Jobs);
        }
        return onlyRemote;
    }
}
