using Sockseek.Api;
using Sockseek.Core.Planning;
using Sockseek.Core.Snapshots;
using Sockseek.Core.Transfers.Downloads;

namespace Tests.Core;

[TestClass]
public sealed class DirectoryDownloadLifecycleTests
{
    [TestMethod]
    public void PeerSource_StartsUnresolved()
    {
        var source = new RemoteDirectorySource.PeerDirectory(
            new PeerDirectoryIdentity("Peer", "Root"));
        var job = new RemoteDirectoryJob(source);

        Assert.IsInstanceOfType<DirectoryExecutionState.Unresolved>(job.DirectoryState);
        Assert.IsNull(job.ActiveAttempt);
        Assert.AreSame(source, job.Source);
    }

    [TestMethod]
    public void ResolvedSource_StartsPlannedAndOwnsTheSourcePlanOnce()
    {
        var plan = Plan();
        var source = new RemoteDirectorySource.Resolved(plan);
        var job = new RemoteDirectoryJob(source);

        var state = (DirectoryExecutionState.Planned)job.DirectoryState;
        Assert.AreEqual(1, state.AttemptNumber);
        Assert.AreSame(plan, job.ActiveAttempt!.Plan);
        Assert.AreSame(plan, source.Plan);
        Assert.AreEqual(0, job.FileJobs.Count);
    }

    [TestMethod]
    public void ParentCommandsReachActiveFilesInAnAcceptedDirectory()
    {
        var directory = new RemoteDirectoryJob(new RemoteDirectorySource.Resolved(Plan()));
        var file = new RemoteFileJob(Target(@"Root\A.bin"));
        directory.MaterializeDirectoryChildren([new RemoteFileJob(Target(@"Root\B.bin")), file]);
        var root = new JobList(jobs: [directory]) { Retention = JobRetention.Memory };
        var submissionId = SubmissionIdentity.AssignAccepted(root, specification: null);

        var active = new ActiveDownloadTracker();
        using var cancellation = new CancellationTokenSource();
        var transfer = new ActiveDownload(Guid.NewGuid(), file, file.Target, "A.bin", cancellation, directory);
        active.TryAdd(transfer);
        var resolver = new DownloadCommandTargetResolver(new DownloadJobTracker(new DownloadEvents()), active);
        Assert.AreEqual(root.WorkflowId, file.WorkflowId);
        Assert.AreEqual(submissionId, file.SubmissionId);
        Assert.AreSame(transfer, resolver.ActiveDownloadsFor(root).Single());
    }

    [TestMethod]
    public void Attempt_RequiresExactlyOneChildPerEntryBeforeTransfer()
    {
        var job = new TestDirectoryJob();
        job.BeginDirectoryAttempt(Plan());
        Assert.ThrowsExactly<InvalidOperationException>(job.BeginDirectoryTransfer);
        Assert.ThrowsExactly<ArgumentException>(() =>
            job.MaterializeDirectoryChildren([new RemoteFileJob(Target(@"Root\A.bin"))]));

        job.MaterializeDirectoryChildren([
            new RemoteFileJob(Target(@"Root\A.bin")),
            new RemoteFileJob(Target(@"Root\B.bin")),
        ]);
        job.BeginDirectoryTransfer();

        var state = (DirectoryExecutionState.Transferring)job.DirectoryState;
        Assert.AreEqual(1, state.AttemptNumber);
        Assert.AreEqual(2, job.FileJobs.Count);
        Assert.ThrowsExactly<InvalidOperationException>(() => job.BeginDirectoryAttempt(Plan()));
        Assert.ThrowsExactly<InvalidOperationException>(job.ClearChildren);
    }

    [TestMethod]
    public void Retry_CreatesMonotonicallyNumberedImmutablePlanAttempts()
    {
        var job = new TestDirectoryJob();
        job.BeginDirectoryResolution();
        var firstPlan = Plan();
        var first = job.BeginDirectoryAttempt(firstPlan);
        var secondPlan = new DirectoryTransferPlan("Second", [
            new DirectoryTransferEntry(Target(@"Root\C.bin"), []),
        ]);
        var second = job.BeginDirectoryAttempt(secondPlan);

        Assert.AreEqual(1, first.AttemptNumber);
        Assert.AreSame(firstPlan, first.Plan);
        Assert.AreEqual(2, second.AttemptNumber);
        Assert.AreSame(secondPlan, second.Plan);
        Assert.AreSame(second, job.ActiveAttempt);
    }

    [TestMethod]
    public void Progress_TracksLocalSuccessAndRetriesWithoutCountingLocalBytes()
    {
        var job = new TestDirectoryJob();
        job.BeginDirectoryAttempt(Plan());
        var existing = new RemoteFileJob(Target(@"Root\A.bin"));
        var pending = new RemoteFileJob(Target(@"Root\B.bin"));
        job.MaterializeDirectoryChildren([existing, pending]);
        job.BeginDirectoryTransfer();
        existing.SetAlreadyExists();
        pending.BytesTransferred = 5;
        Assert.AreEqual(0.75, job.Progress);
        Assert.AreEqual(5, job.BytesTransferred);

        pending.Fail(JobFailureReason.NoMatchingResults);
        var progress = job.ProgressSummary;
        Assert.AreEqual(2, progress.TerminalFileCount);
        Assert.AreEqual(1, progress.SuccessfulFileCount);
        Assert.AreEqual(1, progress.FailedFileCount);
        Assert.AreEqual(1, progress.SkippedFileCount);
        Assert.AreEqual(0, progress.DownloadedFileCount);
        Assert.AreEqual(5, progress.BytesTransferred);

        job.BeginDirectoryAttempt(Plan());
        Assert.AreEqual(0, job.BytesTransferred);
        Assert.AreEqual(0, job.Progress);
        Assert.AreEqual(20, job.TotalKnownBytes);
        Assert.AreEqual(0, job.ProgressSummary.FileCount);
        // Detached work cannot change the new attempt's progress.
        pending.BytesTransferred = 10;
        Assert.AreEqual(0, job.BytesTransferred);
    }

    [TestMethod]
    public void Progress_CombinesConcurrentFileUpdatesAndRetryResets()
    {
        var job = new TestDirectoryJob();
        var files = Enumerable.Range(0, 16)
            .Select(i => new RemoteFileJob(Target($"Root\\{i}.bin"))).ToArray();
        job.BeginDirectoryAttempt(new DirectoryTransferPlan("Root",
            files.Select(file => new DirectoryTransferEntry(file.Target, [])).ToArray()));
        job.MaterializeDirectoryChildren(files);
        job.BeginDirectoryTransfer();
        Parallel.ForEach(files, file =>
        {
            file.BytesTransferred = 5;
            file.BytesTransferred = 0;
            file.BytesTransferred = 10;
            file.SetDone();
        });

        Assert.AreEqual(160, job.BytesTransferred);
        Assert.AreEqual(1, job.Progress);
        Assert.AreEqual(16, job.ProgressSummary.SuccessfulFileCount);
        Assert.AreEqual(16, job.ProgressSummary.DownloadedFileCount);
        Assert.AreEqual(16, job.ProgressSummary.TerminalFileCount);
        Assert.AreEqual(0, job.ProgressSummary.FailedFileCount);
    }

    [TestMethod]
    public void AlbumAndRemoteDirectoryJobs_AreSiblingDirectoryJobs()
    {
        var album = new AlbumJob(new AlbumQuery { Artist = "Artist", Album = "Album" });
        var remote = new RemoteDirectoryJob(new RemoteDirectorySource.PeerDirectory(
            new PeerDirectoryIdentity("Peer", "Root")));

        Assert.IsInstanceOfType<DirectoryDownloadJob>(album);
        Assert.IsInstanceOfType<DirectoryDownloadJob>(remote);
        Assert.AreEqual(typeof(DirectoryDownloadJob), typeof(AlbumJob).BaseType);
        Assert.AreEqual(typeof(DirectoryDownloadJob), typeof(RemoteDirectoryJob).BaseType);
    }

    private static DirectoryTransferPlan Plan()
        => new("Root", [
            new DirectoryTransferEntry(Target(@"Root\B.bin"), []),
            new DirectoryTransferEntry(Target(@"Root\A.bin"), []),
        ]);

    private static PeerFileTarget Target(string filename)
        => new(new PeerFileIdentity("Peer", filename), 10, Path.GetExtension(filename));

    private sealed class TestDirectoryJob : DirectoryDownloadJob
    {
        public override JobSnapshotKind Kind => JobSnapshotKind.Generic;
        protected override bool DefaultCanBeSkipped => false;


        public void ClearChildren()
            => ClearDirectoryChildren();
    }
}
