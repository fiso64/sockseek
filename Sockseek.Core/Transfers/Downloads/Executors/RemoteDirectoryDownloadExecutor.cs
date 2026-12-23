using Sockseek.Api;
using Sockseek.Core.Jobs;
using Sockseek.Core.Models;
using Sockseek.Core.Services;
using Sockseek.Core.Transfers.Downloads;

namespace Sockseek.Core;

internal sealed class RemoteDirectoryDownloadExecutor
{
    private readonly DownloadExecutionContext context;
    private readonly DirectoryTransferRunner transfers;

    public RemoteDirectoryDownloadExecutor(DownloadExecutionContext context, JobOrchestrator jobs, DownloadExecutorCoordinator downloads)
    {
        this.context = context;
        transfers = new DirectoryTransferRunner(context, jobs, downloads);
    }

    public async Task<JobOutcome> Process(RemoteDirectoryJob job)
    {
        try
        {
            var plan = await ResolvePlan(job);
            if (plan is null)
                return JobOutcome.Done();

            var placement = new PlacementPlanner(context.Ctx(job).OutputScope);
            var placements = placement.PlanDirectory(plan, job.Config, selection: job.IsHandPicked);
            var children = placements
                .Select(item => new RemoteFileJob(item.Target, item.RelativePath))
                .ToArray();
            var work = children.Zip(placements, (child, item) =>
                new DirectoryTransferWorkItem(child, item.Target, item.OutputPath)).ToArray();

            var outcome = await transfers.Run(job, work, job.Config);
            var outputs = children.Where(child => child.IsSuccessfulTerminal && child.DownloadPath != null)
                .Select(child => child.DownloadPath!).ToArray();
            string? root = outputs.Length > 0 ? Utils.GreatestCommonDirectory(outputs)
                : placements.Count == 0 ? null : Utils.GreatestCommonDirectory(placements.Select(item => item.OutputPath));
            return WithDownloadPath(outcome, root);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return JobOutcome.Failed(
                JobFailureReason.DownloadFailed,
                ex.Message,
                Diagnostics.ExceptionText.Detail(ex));
        }
    }

    private async Task<DirectoryTransferPlan?> ResolvePlan(RemoteDirectoryJob job)
    {
        if (job.ActiveAttempt is { } existing)
            return existing.Plan;

        if (job.Source is not RemoteDirectorySource.PeerDirectory peer)
            throw new InvalidOperationException("A resolved directory source must own its plan at construction time.");

        job.BeginDirectoryResolution();
        job.UpdateActivity(JobActivityPhase.RetrievingFolder);
        // An answer that spells the excluded files differently would download them.
        var excluded = new PeerDirectorySnapshot(
            peer.Directory,
            [.. peer.ExcludedFilenames.Select(filename => new PeerFileTarget(new(peer.Directory.Username, filename), null, null))],
            isComplete: false);
        var snapshot = await context.Runtime.Searcher.RetrieveDirectory(peer.Directory, excluded, job, job.Cts!.Token);
        job.ResolvedDirectory = snapshot;
        // A complete directory with every file explicitly deselected is valid
        // empty work, not a failed download. Incomplete/empty peer responses still
        // follow the planner's validation rather than being mistaken for success.
        if (snapshot.IsComplete && snapshot.Files.Count > 0
            && snapshot.Files.All(file => peer.ExcludedFilenames.Contains(file.Filename)))
            return null;
        var plan = DirectoryTransferPlanner.FromSnapshot(snapshot, peer.ExcludedFilenames);
        job.BeginDirectoryAttempt(plan);
        return plan;
    }

    private static JobOutcome WithDownloadPath(JobOutcome outcome, string? root)
        => outcome.TerminalOutcome switch
        {
            JobTerminalOutcome.Succeeded => JobOutcome.Done(root),
            JobTerminalOutcome.PartialSuccess => JobOutcome.PartialSuccess(
                outcome.FailureMessage,
                outcome.CancellationSource,
                root),
            JobTerminalOutcome.Cancelled => JobOutcome.Cancelled(
                outcome.CancellationSource,
                outcome.FailureMessage,
                outcome.FailureDetail,
                root),
            JobTerminalOutcome.Failed => JobOutcome.Failed(
                outcome.FailureReason,
                outcome.FailureMessage,
                outcome.FailureDetail,
                root),
            _ => outcome,
        };
}
