using System.Collections.Concurrent;
using System.Net;
using Sockseek.Core.Settings;
using Sockseek.Core.Sharing;
using Sockseek.Core.Transfers.Uploads;

namespace Sockseek.Core.Tests;

[TestClass]
public sealed class UploadCoordinatorTests
{
    [TestMethod]
    public async Task ConfiguredBlocksTakeEffectBeforeActiveUploadsFinish()
    {
        await using var fixture = await CatalogFixture.CreateAsync(("One.bin", "one"));
        var protocol = new BlockingProtocolInvoker();
        var policy = new PeerRestrictionPolicy(new());
        await using var coordinator = new UploadCoordinator(fixture, protocol, policy,
            new UploadScheduler(new UploadSettings { Slots = 1 }));
        var active = await coordinator.AdmitAsync("active", null, @"Public\One.bin");
        await protocol.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        policy.ReloadConfigured(new() { UploadAccess = new() { BlockedUsernames = ["Blocked"] } });
        var denied = await coordinator.AdmitAsync("Blocked", null, @"Public\One.bin");
        Assert.AreEqual(UploadAdmissionRejection.Denied, denied.Rejection);
        Assert.IsNull(denied.TransferId);
        var exactPeer = await coordinator.AdmitAsync("blocked", null, @"Public\One.bin");
        Assert.IsNotNull(exactPeer.TransferId);
        policy.ReloadConfigured(new());
        var allowed = await coordinator.AdmitAsync("Blocked", null, @"Public\One.bin");
        Assert.IsNotNull(allowed.TransferId);
        Assert.AreEqual(UploadTransferState.InProgress,
            coordinator.Snapshot().Single(item => item.TransferId == active.TransferId).State);
        Assert.AreEqual(UploadTransferState.Queued,
            coordinator.Snapshot().Single(item => item.TransferId == allowed.TransferId).State);

        // Both reloads and their admission checks completed with the first
        // upload still held open. Release transfers only for test cleanup.
        protocol.Release.TrySetResult();
        await WaitForStateAsync(coordinator, active.TransferId!.Value, UploadTransferState.Completed);
        await WaitForStateAsync(coordinator, exactPeer.TransferId.Value, UploadTransferState.Completed);
        await WaitForStateAsync(coordinator, allowed.TransferId.Value, UploadTransferState.Completed);
    }

    [TestMethod]
    public async Task EachFolderKeepsOneCardWhileItsRequestsInterleaveUntilItFinishes()
    {
        await using var fixture = await CatalogFixture.CreateAsync(
            ("A/One.bin", "one"), ("B/One.bin", "one"), ("A/Two.bin", "two"), ("B/Two.bin", "two"));
        var protocol = new BlockingProtocolInvoker();
        await using var coordinator = new UploadCoordinator(fixture, protocol,
            new PeerRestrictionPolicy(new PeerRestrictionSettings()), new UploadScheduler(new UploadSettings { Slots = 1 }),
            folderRunGrace: TimeSpan.Zero);

        var aOne = await coordinator.AdmitAsync("alice", null, @"Public\A\One.bin");
        await protocol.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var bOne = await coordinator.AdmitAsync("alice", null, @"Public\B\One.bin");
        var otherPeer = await coordinator.AdmitAsync("bob", null, @"Public\A\One.bin");
        var aTwo = await coordinator.AdmitAsync("alice", null, @"Public\A\Two.bin");
        var bTwo = await coordinator.AdmitAsync("alice", null, @"Public\B\Two.bin");

        var snapshots = coordinator.Snapshot().ToDictionary(snapshot => snapshot.TransferId);
        string GroupOf(UploadCoordinatorAdmission admission) => snapshots[admission.TransferId!.Value].GroupRef!;
        Assert.AreEqual(GroupOf(aOne), GroupOf(aTwo));
        Assert.AreEqual(GroupOf(bOne), GroupOf(bTwo));
        Assert.AreNotEqual(GroupOf(aOne), GroupOf(bOne));
        Assert.AreNotEqual(GroupOf(aOne), GroupOf(otherPeer));
        Assert.AreEqual(@"Public\A", snapshots[aOne.TransferId!.Value].GroupDisplayPath);

        protocol.Release.TrySetResult();
        foreach (var admission in new[] { aOne, bOne, otherPeer, aTwo, bTwo })
            await WaitForStateAsync(coordinator, admission.TransferId!.Value, UploadTransferState.Completed);
        // Downloading the folder again after the card finished starts a new one.
        var again = await coordinator.AdmitAsync("alice", null, @"Public\A\One.bin");
        await WaitForStateAsync(coordinator, again.TransferId!.Value, UploadTransferState.Completed);
        Assert.AreNotEqual(GroupOf(aOne), coordinator.GetTransfer(again.TransferId!.Value)!.GroupRef);
    }

    [TestMethod]
    public async Task Admission_RefusesFilesTheCurrentSettingsNoLongerShare()
    {
        await using var fixture = await CatalogFixture.CreateAsync(
            ("Kept.bin", "a"),
            ("Private/Gone.bin", "b"),
            ("Draft.tmp", "c"));
        var protocol = new BlockingProtocolInvoker();
        await using var coordinator = CreateCoordinator(fixture, protocol, slots: 1);
        Assert.IsTrue(fixture.TryAcquire(out var lease));
        string root;
        using (lease)
            root = (await lease!.Reader.ResolveFileAsync(RemotePathKey.Create(@"Public\Kept.bin")))!.Root.LocalPath;

        // The catalog still lists all three; the settings changed after its scan.
        coordinator.Scope = new ShareScope(new SharingSettings
        {
            Roots = [new ShareRootSettings { LocalPath = root, EffectiveAlias = "Public" }],
            ExcludedDirectories = [Path.Combine(root, "Private")],
            Filters = [@"\.tmp$"],
        });
        Assert.AreEqual(UploadAdmissionRejection.NotShared,
            (await coordinator.AdmitAsync("alice", null, @"Public\Private\Gone.bin")).Rejection);
        Assert.AreEqual(UploadAdmissionRejection.NotShared,
            (await coordinator.AdmitAsync("alice", null, @"Public\Draft.tmp")).Rejection);
        Assert.AreEqual(UploadAdmissionResultKind.Accepted,
            (await coordinator.AdmitAsync("alice", null, @"Public\Kept.bin")).Kind);

        coordinator.Scope = new ShareScope(new SharingSettings());
        Assert.AreEqual(UploadAdmissionRejection.NotShared,
            (await coordinator.AdmitAsync("bob", null, @"Public\Kept.bin")).Rejection);
        protocol.Release.TrySetResult();
    }

    [TestMethod]
    public async Task Admission_TellsAnOfflineFolderFromADeletedFile()
    {
        await using var fixture = await CatalogFixture.CreateAsync(("One.bin", "one"), ("Two.bin", "two"));
        await using var coordinator = CreateCoordinator(fixture, new BlockingProtocolInvoker(), slots: 1);
        Assert.IsTrue(fixture.TryAcquire(out var lease));
        string root;
        using (lease)
            root = (await lease!.Reader.ResolveFileAsync(RemotePathKey.Create(@"Public\One.bin")))!.Root.LocalPath;

        File.Delete(Path.Combine(root, "One.bin"));
        Assert.AreEqual(UploadAdmissionRejection.NotShared,
            (await coordinator.AdmitAsync("alice", null, @"Public\One.bin")).Rejection);
        File.Delete(Path.Combine(root, "Two.bin")); // An unmounted drive leaves an empty folder,
        Assert.AreEqual(UploadAdmissionRejection.FolderUnavailable,
            (await coordinator.AdmitAsync("alice", null, @"Public\Two.bin")).Rejection);
        Directory.Delete(root); // or none.
        Assert.AreEqual(UploadAdmissionRejection.FolderUnavailable,
            (await coordinator.AdmitAsync("alice", null, @"Public\Two.bin")).Rejection);
    }

    [TestMethod]
    public async Task QueuedUpload_TellsThePeerWhenItsFolderWentOffline()
    {
        await using var fixture = await CatalogFixture.CreateAsync(("One.bin", "one"), ("Two.bin", "two"));
        var protocol = new BlockingProtocolInvoker();
        await using var coordinator = CreateCoordinator(fixture, protocol, slots: 1);
        Assert.IsTrue(fixture.TryAcquire(out var lease));
        string root;
        using (lease)
            root = (await lease!.Reader.ResolveFileAsync(RemotePathKey.Create(@"Public\One.bin")))!.Root.LocalPath;
        await coordinator.AdmitAsync("alice", null, @"Public\One.bin");
        await protocol.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var queued = await coordinator.AdmitAsync("bob", null, @"Public\Two.bin");

        Directory.Move(root, root + "-offline");
        protocol.Release.TrySetResult();
        await WaitForStateAsync(coordinator, queued.TransferId!.Value, UploadTransferState.Failed);

        CollectionAssert.AreEqual(new[] { @"Public\Two.bin" }, protocol.ReportedFailed.ToArray());
        CollectionAssert.DoesNotContain(protocol.RemotePaths.ToArray(), @"Public\Two.bin");
    }

    [TestMethod]
    public async Task QueuedCancellation_TerminalizesWithZeroAttempts()
    {
        await using var fixture = await CatalogFixture.CreateAsync(
            ("One.bin", "one"),
            ("Two.bin", "two"));
        var protocol = new BlockingProtocolInvoker();
        await using var coordinator = CreateCoordinator(fixture, protocol, slots: 1);

        var first = await coordinator.AdmitAsync(
            "alice",
            new IPEndPoint(IPAddress.Loopback, 1),
            @"Public\One.bin");
        await protocol.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var second = await coordinator.AdmitAsync(
            "bob",
            new IPEndPoint(IPAddress.Loopback, 2),
            @"Public\Two.bin");

        UploadTransferSnapshot queued = coordinator.Snapshot()
            .Single(item => item.TransferId == second.TransferId);
        Assert.AreEqual(UploadTransferState.Queued, queued.State);
        Assert.IsNull(queued.Attempt);

        Assert.IsTrue(coordinator.Cancel(second.TransferId!.Value));
        UploadTransferSnapshot cancelled = coordinator.Snapshot()
            .Single(item => item.TransferId == second.TransferId);
        Assert.AreEqual(UploadTransferState.Cancelled, cancelled.State);
        Assert.IsNull(cancelled.Attempt);

        protocol.Release.TrySetResult();
        await WaitForStateAsync(coordinator, first.TransferId!.Value, UploadTransferState.Completed);
    }

    [TestMethod]
    public async Task ChangedFile_IsUploadedAtItsCurrentSize()
    {
        await using var fixture = await CatalogFixture.CreateAsync(("Active.bin", "active"), ("Changed.bin", "changed"));
        var protocol = new BlockingProtocolInvoker();
        await using var coordinator = CreateCoordinator(fixture, protocol, slots: 1);
        var file = (await fixture.ResolveFileAsync(RemotePathKey.Create(@"Public\Changed.bin")))!;
        string path = Path.Combine(file.Root.LocalPath, file.File.RelativePath);
        await coordinator.AdmitAsync("alice", null, @"Public\Active.bin");
        await protocol.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // Changed since the scan, and again while it waits for a slot.
        await File.WriteAllTextAsync(path, "retagged since the scan");
        var admission = await coordinator.AdmitAsync("bob", null, @"Public\Changed.bin");
        Assert.AreEqual(23, coordinator.GetTransfer(admission.TransferId!.Value)!.SizeBytes);
        await File.WriteAllTextAsync(path, "retagged");

        protocol.Release.TrySetResult();
        var completed = await WaitForStateAsync(coordinator, admission.TransferId.Value, UploadTransferState.Completed);
        Assert.AreEqual(8, completed.SizeBytes);
        Assert.AreEqual(8, completed.File!.Size);
        Assert.AreEqual(8, completed.BytesTransferred);
    }

    [TestMethod]
    public async Task DeletedQueuedFile_FailsOnlyTheAffectedUpload()
    {
        await using var fixture = await CatalogFixture.CreateAsync(
            ("Active.bin", "active"), ("Deleted.bin", "deleted"), ("Healthy.bin", "healthy"));
        var protocol = new BlockingProtocolInvoker();
        await using var coordinator = CreateCoordinator(fixture, protocol, slots: 1);
        await coordinator.AdmitAsync("alice", null, @"Public\Active.bin");
        await protocol.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var deleted = await coordinator.AdmitAsync("bob", null, @"Public\Deleted.bin");
        var healthy = await coordinator.AdmitAsync("carol", null, @"Public\Healthy.bin");
        var file = (await fixture.ResolveFileAsync(RemotePathKey.Create(@"Public\Deleted.bin")))!;
        File.Delete(Path.Combine(file.Root.LocalPath, file.File.RelativePath));

        protocol.Release.TrySetResult();
        var failed = await WaitForStateAsync(coordinator, deleted.TransferId!.Value, UploadTransferState.Failed);
        await WaitForStateAsync(coordinator, healthy.TransferId!.Value, UploadTransferState.Completed);

        Assert.AreEqual(UploadFailureReason.Unavailable, failed.FailureReason);
        Assert.IsFalse(string.IsNullOrWhiteSpace(failed.FailureMessage));
        Assert.AreEqual(0, failed.BytesTransferred);
        // The peer is never contacted for it, and asking again is declined
        // until a rescan catches up.
        CollectionAssert.DoesNotContain(protocol.RemotePaths.ToArray(), @"Public\Deleted.bin");
        Assert.IsEmpty(protocol.ReportedFailed);
        var again = await coordinator.AdmitAsync("bob", null, @"Public\Deleted.bin");
        Assert.AreEqual(UploadAdmissionRejection.NotShared, again.Rejection);
        Assert.IsNull(again.TransferId);
    }

    [TestMethod]
    [DataRow(0)]
    [DataRow(2)]
    [DataRow(6)]
    public async Task ResumeFactory_ReturnsExactlyRemainingBytesAndCreatesOneAttempt(int startOffset)
    {
        await using var fixture = await CatalogFixture.CreateAsync(("Track.bin", "abcdef"));
        var protocol = new ReadingProtocolInvoker(startOffset);
        await using var coordinator = CreateCoordinator(fixture, protocol, slots: 1);

        var admission = await coordinator.AdmitAsync(
            "alice",
            new IPEndPoint(IPAddress.Loopback, 1),
            @"Public\Track.bin");
        // A peer that resumes at the end receives nothing: not a completed upload.
        UploadTransferSnapshot completed = await WaitForStateAsync(
            coordinator,
            admission.TransferId!.Value,
            startOffset < 6 ? UploadTransferState.Completed : UploadTransferState.Cancelled);
        Assert.AreEqual(startOffset < 6 ? UploadCancellationSource.None : UploadCancellationSource.Peer,
            completed.CancellationSource);
        Assert.AreEqual(startOffset < 6 ? null : UploadCoordinator.PeerAlreadyHasFile, completed.FailureMessage);

        CollectionAssert.AreEqual("abcdef"u8.ToArray()[startOffset..], protocol.Bytes);
        Assert.AreEqual(@"Public\Track.bin", protocol.RemotePath);
        Assert.AreEqual(protocol.RemotePath, completed.RemotePath);
        Assert.IsNotNull(completed.Attempt);
        Assert.AreEqual(1, completed.Attempt.Number);
        Assert.AreEqual(6, completed.BytesTransferred);
        Assert.AreEqual(6 - startOffset, completed.Attempt.BytesTransferred);
        Assert.AreEqual(startOffset < 6 ? 100 : 0, coordinator.AdvertisedUploadSpeed,
            "An EOF-only resume provides no new speed sample.");
    }

    [TestMethod]
    [DataRow(UploadFailureReason.Unavailable)]
    [DataRow(UploadFailureReason.Denied)]
    [DataRow(UploadFailureReason.ConnectionFailed)]
    [DataRow(UploadFailureReason.TimedOut)]
    [DataRow(UploadFailureReason.InternalFailure)]
    public async Task WrappedFailureRetainsOriginalReasonAndMessage(UploadFailureReason expected)
    {
        await using var fixture = await CatalogFixture.CreateAsync(("Track.bin", "abcdef"));
        Exception cause = expected switch
        {
            UploadFailureReason.Unavailable => new SharedFileOpenException(SharedFileOpenFailureReason.MissingOrInaccessible,
                "The file cannot be opened.", new FileNotFoundException("The shared file was removed.")),
            UploadFailureReason.Denied => new Soulseek.TransferRejectedException("Transfer rejected: Banned"),
            UploadFailureReason.ConnectionFailed => new Soulseek.ConnectionException("Peer disconnected"),
            UploadFailureReason.TimedOut => new Soulseek.ConnectionException("Connection failed", new TimeoutException("Peer timed out")),
            _ => new InvalidOperationException("Unexpected implementation failure"),
        };
        var protocol = new ReadingProtocolInvoker(0, new IOException("Protocol upload failed.", cause));
        await using var coordinator = CreateCoordinator(fixture, protocol, slots: 1);
        var admission = await coordinator.AdmitAsync("alice", null, @"Public\Track.bin");
        var failed = await WaitForStateAsync(coordinator, admission.TransferId!.Value, UploadTransferState.Failed);
        Assert.AreEqual(expected, failed.FailureReason);
        Assert.AreEqual(cause.GetBaseException().Message, failed.FailureMessage);
    }

    [TestMethod]
    public async Task StalledUpload_FailsAsTimedOutAndKeepsLastProgressTime()
    {
        await using var fixture = await CatalogFixture.CreateAsync(("Track.bin", "abcdef"));
        var protocol = new StallingProtocolInvoker();
        await using var coordinator = new UploadCoordinator(fixture, protocol,
            new PeerRestrictionPolicy(new PeerRestrictionSettings()), new UploadScheduler(new UploadSettings { Slots = 1 }),
            stallTimeout: TimeSpan.FromMilliseconds(200));

        var admission = await coordinator.AdmitAsync("alice", null, @"Public\Track.bin");
        await protocol.Stalled.Task.WaitAsync(TimeSpan.FromSeconds(5));
        DateTimeOffset? lastByte = coordinator.GetTransfer(admission.TransferId!.Value)!.LastProgressAtUtc;
        var failed = await WaitForStateAsync(coordinator, admission.TransferId!.Value, UploadTransferState.Failed);

        Assert.AreEqual(UploadFailureReason.TimedOut, failed.FailureReason);
        Assert.AreEqual(UploadCancellationSource.None, failed.CancellationSource);
        Assert.IsNotNull(lastByte);
        Assert.AreEqual(lastByte, failed.LastProgressAtUtc, "The library's final position report is not progress.");
        Assert.AreEqual(@"Public\Track.bin", await protocol.ReportedFailed.Task.WaitAsync(TimeSpan.FromSeconds(5)),
            "The peer asks again only for an upload that failed.");
    }

    [TestMethod]
    [DataRow("refuses")]
    [DataRow("never starts")]
    [DataRow("offline")]
    public async Task UnreachablePeer_IsQueuedAgainOnTheSameFolderCard(string peer)
    {
        await using var fixture = await CatalogFixture.CreateAsync(("Track.bin", "abcdef"));
        bool neverStarts = peer == "never starts";
        // A peer that never answers leaves the library waiting until the start deadline.
        // Without the server, the library refuses to upload at all.
        var protocol = peer switch
        {
            "never starts" => new ReadingProtocolInvoker(0) { Hangs = 1 },
            "offline" => new ReadingProtocolInvoker(0, new InvalidOperationException("The server connection must be connected and logged in"))
                { Failures = 1, DropsSession = true },
            _ => new ReadingProtocolInvoker(0, new Soulseek.ConnectionException("Failed to establish a direct or indirect message connection")) { Failures = 1 },
        };
        await using var coordinator = new UploadCoordinator(fixture, protocol,
            new PeerRestrictionPolicy(new PeerRestrictionSettings()), new UploadScheduler(new UploadSettings { Slots = 1 }),
            connectRetryDelay: TimeSpan.FromMilliseconds(10), startTimeout: TimeSpan.FromMilliseconds(100));
        var retried = new TaskCompletionSource<UploadTransferSnapshot>(TaskCreationOptions.RunContinuationsAsynchronously);
        coordinator.TransferChanged += snapshot =>
        {
            if (snapshot.State == UploadTransferState.Completed) retried.TrySetResult(snapshot);
        };

        var admission = await coordinator.AdmitAsync("alice", null, @"Public\Track.bin");
        if (peer == "offline")
        {
            // The retry holds its slot until the server is back, without contacting the peer.
            await protocol.WaitingForSession.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.AreEqual(1, protocol.Calls);
            protocol.Session.TrySetResult();
        }
        var completed = await retried.Task.WaitAsync(TimeSpan.FromSeconds(5));

        UploadTransferSnapshot first = coordinator.GetTransfer(admission.TransferId!.Value)!;
        Assert.AreEqual(UploadTransferState.Failed, first.State);
        Assert.AreEqual(neverStarts ? UploadFailureReason.TimedOut : UploadFailureReason.ConnectionFailed, first.FailureReason);
        Assert.AreNotEqual(first.TransferId, completed.TransferId);
        Assert.AreEqual(first.GroupRef, completed.GroupRef);
        Assert.AreEqual("abcdef", System.Text.Encoding.ASCII.GetString(protocol.Bytes));
    }

    [TestMethod]
    public async Task ZeroByteFile_CompletesThroughExactEofOffset()
    {
        await using var fixture = await CatalogFixture.CreateAsync(("Empty.bin", ""));
        var protocol = new ReadingProtocolInvoker(startOffset: 0);
        await using var coordinator = CreateCoordinator(fixture, protocol, slots: 1);

        var admission = await coordinator.AdmitAsync(
            "alice",
            new IPEndPoint(IPAddress.Loopback, 1),
            @"Public\Empty.bin");
        UploadTransferSnapshot completed = await WaitForStateAsync(
            coordinator,
            admission.TransferId!.Value,
            UploadTransferState.Completed);

        Assert.AreEqual(0, protocol.Bytes.Length);
        Assert.AreEqual(0, completed.BytesTransferred);
        Assert.IsNotNull(completed.Attempt);
    }

    [TestMethod]
    public async Task DuplicateRequest_CoalescesWithoutNewTransfer()
    {
        await using var fixture = await CatalogFixture.CreateAsync(("Track.bin", "abcdef"));
        var protocol = new BlockingProtocolInvoker();
        await using var coordinator = CreateCoordinator(fixture, protocol, slots: 1);

        var first = await coordinator.AdmitAsync(
            "Alice",
            null,
            @"Public\Track.bin");
        await protocol.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var duplicate = await coordinator.AdmitAsync(
            "Alice",
            null,
            @"Public\Track.bin");

        Assert.AreEqual(UploadAdmissionResultKind.Duplicate, duplicate.Kind);
        Assert.AreEqual(first.TransferId, duplicate.TransferId);
        Assert.AreEqual(1, coordinator.Snapshot().Count);

        protocol.Release.TrySetResult();
        await WaitForStateAsync(coordinator, first.TransferId!.Value, UploadTransferState.Completed);
    }

    [TestMethod]
    public async Task ForcedShutdownInterruptsActiveAndQueuedAndReleasesSchedulerOnce()
    {
        await using var fixture = await CatalogFixture.CreateAsync(
            ("One.bin", "one"),
            ("Two.bin", "two"));
        var protocol = new NonCooperativeProtocolInvoker();
        var coordinator = CreateCoordinator(
            fixture,
            protocol,
            slots: 1,
            shutdownGrace: TimeSpan.FromMilliseconds(50));

        var active = await coordinator.AdmitAsync("alice", null, @"Public\One.bin");
        await protocol.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var queued = await coordinator.AdmitAsync("bob", null, @"Public\Two.bin");

        await coordinator.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(2));

        UploadTransferSnapshot activeSnapshot =
            coordinator.GetTransfer(active.TransferId!.Value)!;
        UploadTransferSnapshot queuedSnapshot =
            coordinator.GetTransfer(queued.TransferId!.Value)!;
        Assert.AreEqual(UploadTransferState.Interrupted, activeSnapshot.State);
        Assert.AreEqual(
            UploadCancellationSource.DaemonShutdown,
            activeSnapshot.CancellationSource);
        Assert.IsNotNull(activeSnapshot.Attempt);
        Assert.AreEqual(UploadTransferState.Interrupted, queuedSnapshot.State);
        Assert.IsNull(queuedSnapshot.Attempt);
        Assert.AreEqual(0, coordinator.GetQueueSnapshot().ActiveSlots);
        Assert.AreEqual(0, coordinator.GetQueueSnapshot().QueuedFiles);

        protocol.Release.TrySetResult();
        await Task.Delay(25);
        Assert.AreEqual(
            UploadTransferState.Interrupted,
            coordinator.GetTransfer(active.TransferId.Value)!.State);
    }

    [TestMethod]
    public async Task ObserverFailureCannotAffectTransferLifecycle()
    {
        await using var fixture = await CatalogFixture.CreateAsync(("Track.bin", "abcdef"));
        var protocol = new ReadingProtocolInvoker(startOffset: 0);
        await using var coordinator = CreateCoordinator(fixture, protocol, slots: 1);
        int observed = 0;
        coordinator.TransferChanged += _ => throw new InvalidOperationException("observer");
        coordinator.TransferChanged += _ => Interlocked.Increment(ref observed);

        var admission = await coordinator.AdmitAsync("alice", null, @"Public\Track.bin");
        UploadTransferSnapshot completed = await WaitForStateAsync(
            coordinator,
            admission.TransferId!.Value,
            UploadTransferState.Completed);

        Assert.AreEqual(UploadTransferState.Completed, completed.State);
        Assert.IsTrue(observed >= 2);
    }

    [TestMethod]
    public async Task AdmissionPropagatesCallerCancellation()
    {
        var catalogs = new BlockingCatalogProvider();
        await using var coordinator = new UploadCoordinator(
            catalogs,
            new ReadingProtocolInvoker(startOffset: 0),
            new PeerRestrictionPolicy(new PeerRestrictionSettings()),
            new UploadScheduler(new UploadSettings { Slots = 1 }));
        using var cancellation = new CancellationTokenSource();

        Task<UploadCoordinatorAdmission> admission = coordinator.AdmitAsync(
            "alice",
            endpoint: null,
            @"Public\Track.bin",
            cancellation.Token).AsTask();
        await catalogs.ResolveStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        cancellation.Cancel();

        await Assert.ThrowsExactlyAsync<TaskCanceledException>(() => admission);
    }

    private static UploadCoordinator CreateCoordinator(
        CatalogFixture fixture,
        IUploadProtocolInvoker protocol,
        int slots,
        TimeSpan? shutdownGrace = null)
        => new(
            fixture,
            protocol,
            new PeerRestrictionPolicy(new PeerRestrictionSettings()),
            new UploadScheduler(new UploadSettings { Slots = slots }),
            shutdownGrace);

    private static async Task<UploadTransferSnapshot> WaitForStateAsync(
        UploadCoordinator coordinator,
        Guid transferId,
        UploadTransferState state)
    {
        var reached = new TaskCompletionSource<UploadTransferSnapshot>(
            TaskCreationOptions.RunContinuationsAsynchronously);

        void Observe(UploadTransferSnapshot snapshot)
        {
            if (snapshot.TransferId == transferId && snapshot.State == state)
                reached.TrySetResult(snapshot);
        }

        coordinator.TransferChanged += Observe;
        try
        {
            UploadTransferSnapshot? current = coordinator.GetTransfer(transferId);
            if (current is not null)
                Observe(current);
            return await reached.Task.WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally
        {
            coordinator.TransferChanged -= Observe;
        }
    }

    private sealed class ReadingProtocolInvoker(long startOffset, Exception? failure = null) : IUploadProtocolInvoker
    {
        public byte[] Bytes { get; private set; } = [];
        public string? RemotePath { get; private set; }
        /// <summary>How many calls throw <c>failure</c> before uploads succeed.</summary>
        public int Failures { get; init; } = int.MaxValue;
        /// <summary>How many calls wait until cancelled before sending anything.</summary>
        public int Hangs { get; init; }
        /// <summary>The first failure also takes the server session down until <see cref="Session"/> completes.</summary>
        public bool DropsSession { get; init; }
        public TaskCompletionSource Session { get; private set; } = Completed();
        public TaskCompletionSource WaitingForSession { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Calls => Volatile.Read(ref calls);
        private int calls;

        private static TaskCompletionSource Completed()
        {
            var session = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            session.SetResult();
            return session;
        }

        public bool HasSession => Session.Task.IsCompleted;

        public Task WaitForSessionAsync(CancellationToken cancellationToken)
        {
            if (!HasSession) WaitingForSession.TrySetResult();
            return Session.Task.WaitAsync(cancellationToken);
        }

        public async Task<UploadProtocolOutcome> UploadAsync(
            string username,
            string remotePath,
            long sizeBytes,
            Func<long, Task<Stream>> streamFactory,
            Action initializingCompleted,
            Action<long, double> progress,
            CancellationToken cancellationToken)
        {
            RemotePath = remotePath;
            int call = Interlocked.Increment(ref calls);
            if (call <= Hangs) await Task.Delay(Timeout.Infinite, cancellationToken);
            if (failure is not null && call - Hangs <= Failures)
            {
                if (DropsSession) Session = new(TaskCreationOptions.RunContinuationsAsynchronously);
                throw failure;
            }
            await using Stream stream = await streamFactory(startOffset);
            initializingCompleted();
            progress(startOffset, 0);
            using var output = new MemoryStream();
            await stream.CopyToAsync(output, cancellationToken);
            Bytes = output.ToArray();
            // Match the library's final update, not just bytes read this attempt.
            progress(stream.Position, 100);
            return UploadProtocolOutcome.Completed;
        }
    }

    private sealed class StallingProtocolInvoker : IUploadProtocolInvoker
    {
        public TaskCompletionSource Stalled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<string> ReportedFailed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task ReportFailedAsync(string username, string remotePath, long sizeBytes)
        {
            ReportedFailed.TrySetResult(remotePath);
            return Task.CompletedTask;
        }

        public async Task<UploadProtocolOutcome> UploadAsync(
            string username,
            string remotePath,
            long sizeBytes,
            Func<long, Task<Stream>> streamFactory,
            Action initializingCompleted,
            Action<long, double> progress,
            CancellationToken cancellationToken)
        {
            await using Stream stream = await streamFactory(0);
            initializingCompleted();
            progress(0, 0);
            progress(2, 100);
            Stalled.TrySetResult();
            try
            {
                await Task.Delay(Timeout.Infinite, cancellationToken);
            }
            finally
            {
                // Soulseek.NET reports the stream position once more as it fails.
                progress(2, 0);
            }
            return UploadProtocolOutcome.Completed;
        }
    }

    private sealed class BlockingProtocolInvoker : IUploadProtocolInvoker
    {
        public TaskCompletionSource Started { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        // The test owns this handoff; completing it inline avoids making the
        // asserted terminal transition depend on CI thread-pool availability.
        public TaskCompletionSource Release { get; } = new();
        public ConcurrentQueue<string> RemotePaths { get; } = new();
        public ConcurrentQueue<string> ReportedFailed { get; } = new();

        public Task ReportFailedAsync(string username, string remotePath, long sizeBytes)
        {
            ReportedFailed.Enqueue(remotePath);
            return Task.CompletedTask;
        }

        public async Task<UploadProtocolOutcome> UploadAsync(
            string username,
            string remotePath,
            long sizeBytes,
            Func<long, Task<Stream>> streamFactory,
            Action initializingCompleted,
            Action<long, double> progress,
            CancellationToken cancellationToken)
        {
            RemotePaths.Enqueue(remotePath);
            await using Stream stream = await streamFactory(0);
            initializingCompleted();
            Started.TrySetResult();
            await Release.Task.WaitAsync(cancellationToken);
            await stream.CopyToAsync(Stream.Null, cancellationToken);
            progress(sizeBytes, 100);
            return UploadProtocolOutcome.Completed;
        }
    }

    private sealed class NonCooperativeProtocolInvoker : IUploadProtocolInvoker
    {
        public TaskCompletionSource Started { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<UploadProtocolOutcome> UploadAsync(
            string username,
            string remotePath,
            long sizeBytes,
            Func<long, Task<Stream>> streamFactory,
            Action initializingCompleted,
            Action<long, double> progress,
            CancellationToken cancellationToken)
        {
            await using Stream stream = await streamFactory(0);
            initializingCompleted();
            Started.TrySetResult();
            await Release.Task;
            return UploadProtocolOutcome.Cancelled;
        }
    }

    private sealed class CatalogFixture :
        IShareCatalogProvider,
        IShareCatalogReader,
        IAsyncDisposable
    {
        private readonly TemporaryDirectory temporary;
        private readonly ConcurrentDictionary<RemotePathKey, ShareCatalogResolvedFile> files;

        private CatalogFixture(
            TemporaryDirectory temporary,
            ConcurrentDictionary<RemotePathKey, ShareCatalogResolvedFile> files)
        {
            this.temporary = temporary;
            this.files = files;
        }

        public ShareCatalogMetadata Metadata { get; } = new(
            Guid.NewGuid(),
            DateTimeOffset.UtcNow,
            "settings",
            1,
            0,
            0,
            ShareBrowseStatus.Ready,
            ShareCatalogVersions.BrowseWire,
            1,
            new string('A', 64));

        public static async ValueTask<CatalogFixture> CreateAsync(
            params (string Name, string Contents)[] entries)
        {
            var temporary = new TemporaryDirectory();
            string rootPath = Path.Combine(temporary.Path, "root");
            Directory.CreateDirectory(rootPath);
            var root = new ShareCatalogRoot(
                1,
                "Public",
                rootPath,
                RemotePathKey.CreateAlias("Public"));
            var directory = new ShareCatalogDirectory(
                1,
                1,
                "",
                "Public",
                RemotePathKey.Create("Public"));
            var files = new ConcurrentDictionary<RemotePathKey, ShareCatalogResolvedFile>();
            long id = 0;
            foreach (var entry in entries)
            {
                // A name may include subfolders, written with '/'.
                string relativePath = entry.Name.Replace('/', Path.DirectorySeparatorChar);
                string localPath = Path.Combine(rootPath, relativePath);
                Directory.CreateDirectory(Path.GetDirectoryName(localPath)!);
                await File.WriteAllTextAsync(localPath, entry.Contents);
                await using var opened = SafeSharedFileOpener.Open(rootPath, relativePath);
                string remotePath = $@"Public\{entry.Name.Replace('/', '\\')}";
                var file = new ShareCatalogFile(
                    ++id,
                    1,
                    1,
                    relativePath,
                    remotePath,
                    RemotePathKey.Create(remotePath),
                    opened.Fingerprint.SizeBytes,
                    opened.Fingerprint.LastWriteTimeUtc,
                    1,
                    "bin",
                    []);
                files[file.ComparisonPath] = new ShareCatalogResolvedFile(root, file);
            }
            return new CatalogFixture(temporary, files);
        }

        public bool TryAcquire(out IShareCatalogLease? lease)
        {
            lease = new Lease(this);
            return true;
        }

        public ValueTask<ShareCatalogResolvedFile?> ResolveFileAsync(
            RemotePathKey remotePath,
            CancellationToken cancellationToken = default)
            => ValueTask.FromResult(
                files.TryGetValue(remotePath, out var file) ? file : null);

        public ValueTask<IReadOnlyList<Soulseek.File>> SearchAsync(
            string query,
            int limit,
            IReadOnlyList<string> excludedWords,
            IReadOnlyList<string> excludedPhrases,
            CancellationToken cancellationToken = default)
            => ValueTask.FromResult<IReadOnlyList<Soulseek.File>>([]);

        public ValueTask<ShareCatalogBrowseDirectory?> GetDirectoryAsync(
            RemotePathKey remotePath,
            CancellationToken cancellationToken = default)
            => ValueTask.FromResult<ShareCatalogBrowseDirectory?>(null);

        public async IAsyncEnumerable<ShareCatalogBrowseRow> EnumerateBrowseRowsAsync(
            [System.Runtime.CompilerServices.EnumeratorCancellation]
            CancellationToken cancellationToken = default)
        {
            await Task.CompletedTask;
            yield break;
        }

        public ValueTask DisposeAsync() => temporary.DisposeAsync();

        private sealed class Lease(IShareCatalogReader reader) : IShareCatalogLease
        {
            public IShareCatalogReader Reader { get; } = reader;
            public ShareCatalogMetadata Metadata => Reader.Metadata;
            public ShareBrowseStream OpenBrowseStream(TimeSpan idleTimeout) => throw new NotSupportedException();
            public void Dispose() { }
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }

    private sealed class BlockingCatalogProvider : IShareCatalogProvider
    {
        public TaskCompletionSource ResolveStarted { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public bool TryAcquire(out IShareCatalogLease? lease)
        {
            lease = new BlockingLease(this);
            return true;
        }

        private sealed class BlockingLease(BlockingCatalogProvider owner) :
            IShareCatalogLease,
            IShareCatalogReader
        {
            public IShareCatalogReader Reader => this;
            public ShareCatalogMetadata Metadata => throw new NotSupportedException();

            public async ValueTask<ShareCatalogResolvedFile?> ResolveFileAsync(
                RemotePathKey remotePath,
                CancellationToken cancellationToken = default)
            {
                owner.ResolveStarted.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                return null;
            }

            public ValueTask<IReadOnlyList<Soulseek.File>> SearchAsync(
                string query,
                int limit,
                IReadOnlyList<string> excludedWords,
                IReadOnlyList<string> excludedPhrases,
                CancellationToken cancellationToken = default)
                => throw new NotSupportedException();

            public ValueTask<ShareCatalogBrowseDirectory?> GetDirectoryAsync(
                RemotePathKey remotePath,
                CancellationToken cancellationToken = default)
                => throw new NotSupportedException();

            public async IAsyncEnumerable<ShareCatalogBrowseRow> EnumerateBrowseRowsAsync(
                [System.Runtime.CompilerServices.EnumeratorCancellation]
                CancellationToken cancellationToken = default)
            {
                await Task.CompletedTask;
                yield break;
            }

            public ShareBrowseStream OpenBrowseStream(TimeSpan idleTimeout) => throw new NotSupportedException();

            public void Dispose() { }
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }

    private sealed class TemporaryDirectory : IAsyncDisposable
    {
        public TemporaryDirectory()
        {
            Path = System.IO.Path.Combine(
                System.IO.Path.GetTempPath(),
                $"sockseek-upload-{Guid.NewGuid():N}");
            Directory.CreateDirectory(Path);
        }

        public string Path { get; }

        public ValueTask DisposeAsync()
        {
            if (Directory.Exists(Path))
                Directory.Delete(Path, recursive: true);
            return ValueTask.CompletedTask;
        }
    }
}
