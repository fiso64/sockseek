using Sockseek.Api;
using TransferFailureReason = Sockseek.Core.Events.TransferFailureReason;
using Soulseek;
using Sockseek.Core.Events;
using Sockseek.Core.Services;
using Sockseek.Core.Settings;
using Sockseek.Core.Transfers.Downloads;
using Tests.ClientTests;
using Directory = System.IO.Directory;
using File = System.IO.File;

namespace Tests.Core;

[TestClass]
public sealed class ExactFileTransferRunnerTests
{
    private readonly List<DownloadFileOperations> fileWorkers = [];

    [TestCleanup]
    public void CloseFileWorkers()
    {
        foreach (var closer in fileWorkers) closer.Dispose();
    }

    [TestMethod]
    public async Task FinalOutputBarrierPrecedesDeferredDocumentsWithoutOvertakingEarlierFileWork()
    {
        string root = CreateTempDirectory();
        using var release = new ManualResetEventSlim();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var files = new DownloadFileOperations(1);
        Task earlier = files.WithCacheAsync(_ => { entered.SetResult(); release.Wait(); return true; }).AsTask();
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var song = new SongJob(new SongQuery { Title = "Track" });
            var queue = new JobList("Tracks", [song]);
            var background = new DownloadOutputFile(Path.Combine(root, "background.csv"), queue, OutputFileKind.Index, false);
            var finishing = new DownloadOutputFile(Path.Combine(root, "finishing.csv"), queue, OutputFileKind.Index, false);
            song.SetDone("track.mp3");
            background.Observe(song);
            finishing.Observe(song);
            files.RequestOutputUpdate(background);
            files.RequestOutputUpdate(finishing);
            Task<Exception?> final = files.FlushOutputAsync(finishing);
            Task<bool> later = files.WithCacheAsync(_ =>
                File.Exists(finishing.Path) && !File.Exists(background.Path)).AsTask();
            Assert.IsFalse(final.IsCompleted, "Finalization cannot overtake the earlier serialized operation.");
            release.Set();
            Assert.IsNull(await final.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.IsTrue(await later.WaitAsync(TimeSpan.FromSeconds(5)),
                "A final output must not wait for idle document maintenance or other workflows to finish.");
            Assert.IsNull(await files.FlushOutputAsync(background));
        }
        finally
        {
            release.Set();
            await earlier.WaitAsync(TimeSpan.FromSeconds(5));
            files.Dispose();
            Directory.Delete(root, recursive: true);
        }
    }

    [TestMethod]
    public async Task OutputFinalizationIncludesChangesArrivingDuringAnAttemptAndRecoversIndependently()
    {
        string root = CreateTempDirectory();
        string indexPath = Path.Combine(root, "index.csv");
        Directory.CreateDirectory(indexPath); // A real output-publication failure.
        using var release = new ManualResetEventSlim();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var logger = new OutputAttemptLogger(() => { entered.SetResult(); release.Wait(); });
        using var files = new DownloadFileOperations(2, logger);
        var song = new SongJob(new SongQuery { Artist = "Artist", Title = "Track" });
        var queue = new JobList("Tracks", [song]);
        var index = new DownloadOutputFile(indexPath, queue, OutputFileKind.Index, false);
        var playlist = new DownloadOutputFile(Path.Combine(root, "playlist.m3u8"), queue, OutputFileKind.Playlist, false);
        song.SetDone("first.mp3");
        index.Observe(song);
        files.RequestOutputUpdate(index);
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            // This attempt has started, so its completion cannot acknowledge
            // the later path. Healthy close work still uses the spare worker.
            await files.CloseAsync(new ClosingStream(() => { })).AsTask().WaitAsync(TimeSpan.FromSeconds(5));
            Directory.Delete(indexPath);
            song.DownloadPath = "latest.mp3";
            index.Observe(song);
            playlist.Observe(song);
            files.RequestOutputUpdate(playlist);
            Task<Exception?> finished = files.FlushOutputAsync(index);
            Assert.IsFalse(finished.IsCompleted);
            release.Set();
            Assert.IsNull(await finished.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.IsNull(await files.FlushOutputAsync(playlist));
            Assert.AreEqual("latest.mp3", new DownloadOutputFile(indexPath, queue,
                OutputFileKind.Index, true, readOnly: true).PreviousRunResult(song)?.DownloadPath);
            CollectionAssert.AreEqual(new[] { "latest.mp3" }, File.ReadAllLines(playlist.Path));
            Assert.AreEqual(1, logger.Warnings);
            Assert.AreEqual(1, logger.Recoveries);
        }
        finally
        {
            release.Set();
            files.Dispose();
            Directory.Delete(root, recursive: true);
        }
    }

    private sealed class OutputAttemptLogger(Action firstWarning) : ILogger
    {
        public int Warnings;
        public int Recoveries;
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel level, EventId id, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (level == LogLevel.Warning && Interlocked.Increment(ref Warnings) == 1) firstWarning();
            if (level == LogLevel.Information && formatter(state, exception).Contains("recovered")) Recoveries++;
        }
    }

    [TestMethod]
    public async Task FileOperationsRemainIndependentAndDrainAfterFailure()
    {
        using var closer = new DownloadFileOperations(2);
        using var release = new ManualResetEventSlim();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task blocked = closer.CloseAsync(new ClosingStream(() =>
        {
            Assert.IsFalse(Thread.CurrentThread.IsThreadPoolThread, "Blocking file work must not occupy shared request workers.");
            started.SetResult();
            release.Wait();
        })).AsTask();
        try
        {
            await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var failure = new IOException("close failed");
            Task failed = closer.CloseAsync(new ClosingStream(() => throw failure)).AsTask();
            Assert.AreSame(failure, await Assert.ThrowsAsync<IOException>(
                () => failed.WaitAsync(TimeSpan.FromSeconds(5))));
            var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            await closer.CloseAsync(new ClosingStream(() => closed.SetResult())).AsTask()
                .WaitAsync(TimeSpan.FromSeconds(5));
            Assert.IsTrue(closed.Task.IsCompletedSuccessfully);
            Assert.IsFalse(blocked.IsCompleted, "Another file's blocked close remains independent.");
        }
        finally
        {
            release.Set();
            await blocked.WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    [TestMethod]
    public async Task FileOperationShutdownDrainsAlreadyAcceptedWork()
    {
        using var closer = new DownloadFileOperations(1);
        string root = CreateTempDirectory();
        string nested = Path.Combine(root, "partial");
        Directory.CreateDirectory(nested);
        string incomplete = Path.Combine(nested, "file.incomplete");
        await File.WriteAllTextAsync(incomplete, "partial payload");
        string sibling = Path.Combine(root, "keep.bin");
        await File.WriteAllTextAsync(sibling, "independent payload");
        using var release = new ManualResetEventSlim();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task first = closer.CloseAsync(new ClosingStream(() =>
        {
            Assert.IsFalse(Thread.CurrentThread.IsThreadPoolThread, "Blocking file work must not occupy shared request workers.");
            started.SetResult();
            release.Wait();
        })).AsTask();
        try
        {
            await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Task queued = closer.CloseAsync(new ClosingStream(() => { })).AsTask();
            Assert.IsFalse(queued.IsCompleted);
            Task cleanup = closer.DeleteIncompleteAsync(incomplete, root).AsTask();
            Assert.IsFalse(cleanup.IsCompleted, "Cleanup shares the owned workers, away from request continuations.");
            Assert.IsTrue(File.Exists(incomplete));
            Task shutdown = Task.Run(closer.Dispose);
            release.Set();
            await Task.WhenAll(first, queued, cleanup, shutdown).WaitAsync(TimeSpan.FromSeconds(5));
            Assert.IsFalse(File.Exists(incomplete));
            Assert.IsFalse(Directory.Exists(nested));
            Assert.AreEqual("independent payload", await File.ReadAllTextAsync(sibling));
        }
        finally
        {
            release.Set();
            await first.WaitAsync(TimeSpan.FromSeconds(5));
            Directory.Delete(root, recursive: true);
        }
    }

    [TestMethod]
    public async Task QueuedOutputChangesDoNotBlockIndependentCloseAndPublishCopiesInOrder()
    {
        using var files = new DownloadFileOperations(2);
        using var release = new ManualResetEventSlim();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        string root = CreateTempDirectory();
        string original = Path.Combine(root, "original.bin");
        string copy = Path.Combine(root, "copy.bin");
        var target = Target("Exact Peer", @"Share\File.bin");
        byte[] payload = Enumerable.Range(0, (int)target.Size!.Value).Select(i => (byte)i).ToArray();
        var owner = new RemoteFileJob(target);
        Task first = files.WithCacheAsync(cache =>
        {
            Assert.IsFalse(Thread.CurrentThread.IsThreadPoolThread);
            File.WriteAllBytes(original, payload);
            entered.SetResult();
            release.Wait();
            cache.Publish(original, target, owner.WorkflowId);
            return true;
        }).AsTask();
        Task<ExactFileTransferOutcome>? copying = null;
        Task? failed = null;
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var failure = new IOException("Independent output update failed.");
            failed = files.WithCacheAsync<bool>(_ => throw failure).AsTask();
            var client = new MockSoulseekClient([Response(target.Username, target.Filename)]);
            var (runner, _, _) = CreateRunner(client, files);
            var settings = new TransferSettings { NoIncompleteExt = true };
            copying = runner.DownloadFile(target, copy, owner, settings, root, 30_000);
            Assert.IsFalse(copying.IsCompleted);
            Assert.IsFalse(failed.IsCompleted);
            // Neither queued update may occupy the spare I/O worker while
            // the first operation is blocked on its filesystem work.
            await files.CloseAsync(new ClosingStream(() => { })).AsTask().WaitAsync(TimeSpan.FromSeconds(5));
            Assert.IsFalse(File.Exists(copy));
            release.Set();
            await first.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.AreSame(failure, await Assert.ThrowsAsync<IOException>(() => failed));
            Assert.AreEqual(ExactFileTransferStatus.Completed,
                (await copying.WaitAsync(TimeSpan.FromSeconds(5))).Status);
            CollectionAssert.AreEqual(payload, await File.ReadAllBytesAsync(copy));
            Assert.AreEqual(0, client.DownloadCallCount, "The queued copy must see the first operation's published source.");
        }
        finally
        {
            release.Set();
            await first.WaitAsync(TimeSpan.FromSeconds(5));
            if (failed != null) { try { await failed; } catch (IOException) { } }
            if (copying != null) await copying.WaitAsync(TimeSpan.FromSeconds(5));
            Directory.Delete(root, recursive: true);
        }
    }

    [TestMethod]
    public async Task OwnedOutputPreservesBufferedWritesSeeksAndClose()
    {
        using var files = new DownloadFileOperations(2);
        string root = CreateTempDirectory();
        string path = Path.Combine(root, "nested", "output.bin");
        Stream? output = null;
        try
        {
            output = await files.OpenAsync(path);
            byte[] prefix = [1, 2, 3];
            byte[] tail = Enumerable.Range(0, 8192).Select(i => (byte)i).ToArray();
            await output.WriteAsync(prefix.AsMemory());
            Assert.AreEqual(3L, output.Position);
            await output.WriteAsync(tail, 0, tail.Length);
            await output.FlushAsync();
            Assert.AreEqual(8195L, output.Position);
            output.Seek(4096, SeekOrigin.Begin);
            await output.WriteAsync(new byte[] { 201 }.AsMemory());
            await files.CloseAsync(output);
            output = null;
            byte[] expected = prefix.Concat(tail).ToArray();
            expected[4096] = 201;
            CollectionAssert.AreEqual(expected, await File.ReadAllBytesAsync(path));

            // A shorter retry must discard the previous payload, including its tail.
            output = await files.OpenAsync(path);
            Assert.AreEqual(0L, output.Length);
            Assert.AreEqual(0L, output.Position);
            await output.WriteAsync(new byte[] { 42 }.AsMemory());
            await files.CloseAsync(output);
            output = null;
            CollectionAssert.AreEqual(new byte[] { 42 }, await File.ReadAllBytesAsync(path));
        }
        finally
        {
            if (output != null) await files.CloseAsync(output);
            Directory.Delete(root, recursive: true);
        }
    }

    private sealed class ClosingStream(Action close) : MemoryStream
    {
        protected override void Dispose(bool disposing)
        {
            if (disposing) close();
            base.Dispose(disposing);
        }
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task SongAndRemoteFile_UseTheSameExactWireIdentityAndOutcome(bool noIncompleteExtension)
    {
        const string username = " Peer Case ";
        const string filename = "Share\\Cafe\u0301\\File\u001B\n.bin ";
        var response = Response(username, filename);
        var client = new MockSoulseekClient([response]);
        var (runner, _, events) = CreateRunner(client);
        var target = Target(username, filename);
        var song = new SongJob(new SongQuery { Title = "File" }) { ExactTarget = target };
        var remote = new RemoteFileJob(target);
        string root = CreateTempDirectory();
        var requests = new List<(string Username, string Filename)>();
        var visiblePaths = new List<(bool Final, bool Incomplete)>();
        var outputStreams = new List<Stream>();
        var closedBeforeCompletion = new List<bool>();
        var visibleBeforeSending = new List<bool>();
        client.DownloadStreamOpened = stream =>
        {
            string destination = Path.Combine(root, outputStreams.Count == 0 ? "song.bin" : "remote.bin");
            visiblePaths.Add((File.Exists(destination), File.Exists(destination + ".incomplete")));
            outputStreams.Add(stream);
        };
        events.TransferCompleted += _ => closedBeforeCompletion.Add(outputStreams.All(stream => !stream.CanWrite));
        client.BeforeDownloadStartsAsync = (peer, path, _) =>
        {
            visibleBeforeSending.Add(Directory.EnumerateFileSystemEntries(root).Any());
            requests.Add((peer, path));
            return Task.CompletedTask;
        };

        try
        {
            var settings = new TransferSettings { NoIncompleteExt = noIncompleteExtension };
            var songOutcome = await runner.DownloadFile(
                target, Path.Combine(root, "song.bin"), song, settings, root,
                30_000, publishToDuplicateCache: false);
            var remoteOutcome = await runner.DownloadFile(
                target, Path.Combine(root, "remote.bin"), remote, settings, root,
                30_000, publishToDuplicateCache: false);

            Assert.AreEqual(ExactFileTransferStatus.Completed, songOutcome.Status);
            Assert.AreEqual(ExactFileTransferStatus.Completed, remoteOutcome.Status);
            Assert.AreEqual(target.Identity, songOutcome.Result!.Target.Identity);
            Assert.AreEqual(target.Identity, remoteOutcome.Result!.Target.Identity);
            Assert.AreEqual(2, client.DownloadCallCount);
            Assert.AreEqual(0, client.SearchCallCount);
            var expectedPaths = (noIncompleteExtension, !noIncompleteExtension);
            CollectionAssert.AreEqual(new[] { expectedPaths, expectedPaths }, visiblePaths);
            Assert.IsFalse(visibleBeforeSending[0], "A file its peer has not started to send leaves nothing on disk.");
            Assert.IsTrue(requests.All(request => request == (username, filename)));
            Assert.AreEqual(target.Size, song.BytesTransferred);
            Assert.AreEqual(target.Size, remote.BytesTransferred);
            CollectionAssert.AreEqual(new[] { true, true }, closedBeforeCompletion);
            foreach (string outputPath in new[] { songOutcome.Result.OutputPath, remoteOutcome.Result.OutputPath })
            {
                Assert.AreEqual(target.Size, new FileInfo(outputPath).Length);
                Assert.IsFalse(System.IO.File.Exists(outputPath + ".incomplete"));
                using var exclusive = System.IO.File.Open(outputPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
                Assert.AreEqual(target.Size, exclusive.Length);
            }
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [TestMethod]
    public async Task UnknownFailure_RetriesOnlyTheConfiguredExtraAttempts()
    {
        const string username = "Peer";
        const string filename = @"Share\File.bin";
        var client = new MockSoulseekClient([Response(username, filename)], failingUsers: [username]);
        var (runner, active, _) = CreateRunner(client);
        var target = Target(username, filename);
        var owner = new RemoteFileJob(target);
        string root = CreateTempDirectory();
        var settings = new TransferSettings { UnknownErrorRetries = 2, NoIncompleteExt = true };

        try
        {
            await Assert.ThrowsExactlyAsync<SoulseekClientException>(() => runner.DownloadFile(
                target, Path.Combine(root, "file.bin"), owner, settings, root,
                30_000, publishToDuplicateCache: false));

            Assert.AreEqual(3, client.DownloadCallCount);
            Assert.AreEqual(0, active.ActiveDownloads.Count());
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task RetryAfterPartialWrite_ResumesUnlessPeerReportsNewSize(bool sizeChanged)
    {
        string root = CreateTempDirectory();
        try
        {
            string source = Path.Combine(root, "published.bin");
            string destination = Path.Combine(root, "received.bin");
            byte[] original = Enumerable.Repeat((byte)1, 40_000).ToArray();
            byte[] expected = sizeChanged ? Enumerable.Repeat((byte)2, 30_000).ToArray() : original;
            await File.WriteAllBytesAsync(source, original);
            long bytesSent = 0;
            long partialBytes = 0;
            var client = new MockSoulseekClient([]);
            client.AfterDownloadProgress = (bytes, previous) =>
            {
                bytesSent += bytes - previous;
                if (client.DownloadCallCount == 1)
                {
                    partialBytes = bytes;
                    throw new IOException("The first connection closed mid-transfer.");
                }
            };
            if (sizeChanged)
                client.BeforeDownloadStartsAsync = async (_, _, ct) =>
                {
                    if (client.DownloadCallCount != 2) return;
                    await File.WriteAllBytesAsync(source, expected, ct);
                    throw new TransferSizeMismatchException(original.Length, expected.Length);
                };
            var (runner, _, _) = CreateRunner(client);
            var target = new PeerFileTarget(new PeerFileIdentity("local", source), original.Length, ".bin");
            var outcome = await runner.DownloadFile(target, destination, new RemoteFileJob(target),
                new TransferSettings { UnknownErrorRetries = 1 }, root, 30_000, publishToDuplicateCache: false);
            Assert.AreEqual(ExactFileTransferStatus.Completed, outcome.Status);
            Assert.IsTrue(partialBytes > 0 && partialBytes < original.Length);
            Assert.AreEqual(sizeChanged ? 3 : 2, client.DownloadCallCount);
            Assert.AreEqual(expected.LongLength + (sizeChanged ? partialBytes : 0), bytesSent);
            CollectionAssert.AreEqual(expected, await File.ReadAllBytesAsync(destination));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [TestMethod]
    [DataRow(30_000)]
    [DataRow(0)]
    public async Task FreshRequest_TakesTheSizeThePeerSendsUnlessItIsZero(int publishedLength)
    {
        string root = CreateTempDirectory();
        try
        {
            string source = Path.Combine(root, "published.bin");
            string destination = Path.Combine(root, "received.bin");
            byte[] published = Enumerable.Repeat((byte)2, publishedLength).ToArray();
            await File.WriteAllBytesAsync(source, published);
            var client = new MockSoulseekClient([]);
            var (runner, _, _) = CreateRunner(client);
            // The listing is older than the file the peer now shares.
            var target = new PeerFileTarget(new PeerFileIdentity("local", source), 40_000, ".bin");
            Task<ExactFileTransferOutcome> download = runner.DownloadFile(target, destination, new RemoteFileJob(target),
                new TransferSettings { UnknownErrorRetries = 1 }, root, 30_000, publishToDuplicateCache: false);

            if (publishedLength == 0)
            {
                await Assert.ThrowsExactlyAsync<TransferSizeMismatchException>(() => download);
                Assert.IsFalse(File.Exists(destination));
            }
            else
            {
                Assert.AreEqual(ExactFileTransferStatus.Completed, (await download).Status);
                CollectionAssert.AreEqual(published, await File.ReadAllBytesAsync(destination));
            }
            Assert.AreEqual(1, client.DownloadCallCount);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [TestMethod]
    public async Task FileAskedForByName_WaitsForAnOfflinePeerInsteadOfFailing()
    {
        const string username = "Peer";
        const string filename = @"Share\File.bin";
        var client = new MockSoulseekClient([Response(username, filename)]);
        int presenceChecks = 0;
        client.Presence = _ => { presenceChecks++; return UserPresence.Online; };
        client.BeforeDownloadStartsAsync = (_, _, _) => client.DownloadCallCount == 1
            ? throw new UserOfflineException("User Peer appears to be offline") : Task.CompletedTask;
        var clock = new PeerTransferMonitorTests.ManualTimeProvider();
        var (runner, _, events) = CreateRunner(client, clock: clock);
        var phases = new List<TransferPhase>();
        events.DownloadStateChanged += change => { lock (phases) phases.Add(change.Transfer.Phase); };
        var target = Target(username, filename);
        string root = CreateTempDirectory();
        // No ordinary retries: only the wait can explain the second attempt.
        var settings = new TransferSettings { UnknownErrorRetries = 0, NoIncompleteExt = true };

        try
        {
            var outcome = await runner.DownloadFile(target, Path.Combine(root, "file.bin"),
                new RemoteFileJob(target), settings, root,
                30_000, publishToDuplicateCache: false).WaitAsync(TimeSpan.FromSeconds(10));

            Assert.AreEqual(ExactFileTransferStatus.Completed, outcome.Status);
            Assert.AreEqual(2, client.DownloadCallCount);
            Assert.AreEqual(1, presenceChecks);
            lock (phases) CollectionAssert.Contains(phases, TransferPhase.QueuedForPeer);

            // The same failure ends a download that was not chosen from this peer.
            client.DownloadCallCount = 0;
            await Assert.ThrowsAsync<Exception>(() => runner.DownloadFile(target, Path.Combine(root, "other.bin"),
                new RemoteFileJob(target) { BelongsToAlbum = true }, settings, root, 30_000, publishToDuplicateCache: false));
            Assert.AreEqual(1, client.DownloadCallCount);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [TestMethod]
    public async Task HandPickedDownload_DroppedAfterThePeerAnsweredIsRetriedWithoutWaiting()
    {
        const string username = "Peer";
        const string filename = @"Share\File.bin";
        var client = new MockSoulseekClient([Response(username, filename)]);
        client.BeforeDownloadCompletesAsync = (_, _, _) => client.DownloadCallCount == 1
            ? throw new ConnectionException("Connection lost.") : Task.CompletedTask;
        var (runner, _, events) = CreateRunner(client);
        int waits = 0;
        events.DownloadStateChanged += change =>
        {
            if (change.Transfer.Phase == TransferPhase.QueuedForPeer) Interlocked.Increment(ref waits);
        };
        var target = Target(username, filename);
        string root = CreateTempDirectory();
        try
        {
            var outcome = await runner.DownloadFile(target, Path.Combine(root, "file.bin"),
                new RemoteFileJob(target) { SelectionSource = JobSelectionSource.PeerShares },
                new TransferSettings { UnknownErrorRetries = 3, NoIncompleteExt = true }, root,
                30_000, publishToDuplicateCache: false).WaitAsync(TimeSpan.FromSeconds(10));
            Assert.AreEqual(ExactFileTransferStatus.Completed, outcome.Status);
            Assert.AreEqual(2, client.DownloadCallCount);
            Assert.AreEqual(0, waits);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [TestMethod]
    public async Task HandPickedDownload_OfAPeerThatGoesSilentWaitsForItInsteadOfGoingStale()
    {
        const string username = "Peer";
        const string filename = @"Share\File.bin";
        var client = new MockSoulseekClient([Response(username, filename)]);
        var asked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        client.BeforeDownloadStartsAsync = (_, _, ct) =>
        {
            if (client.DownloadCallCount > 1) return Task.CompletedTask;
            asked.TrySetResult();
            return Task.Delay(Timeout.Infinite, ct);
        };
        var clock = new PeerTransferMonitorTests.ManualTimeProvider();
        var (runner, _, _) = CreateRunner(client, clock: clock);
        var target = Target(username, filename);
        string root = CreateTempDirectory();
        var staleTime = TimeSpan.FromSeconds(30);
        try
        {
            var download = runner.DownloadFile(target, Path.Combine(root, "file.bin"),
                new RemoteFileJob(target) { SelectionSource = JobSelectionSource.PeerShares },
                new TransferSettings { NoIncompleteExt = true }, root,
                (int)staleTime.TotalMilliseconds, publishToDuplicateCache: false);
            await asked.Task.WaitAsync(TimeSpan.FromSeconds(10));
            clock.Advance(staleTime);
            Assert.AreEqual(1, monitor.RunDueChecks());

            // The peer is tried again at the usual interval, and now answers.
            await clock.WaitForDeadlineAsync(staleTime + PeerTransferMonitor.PeerRetryInterval);
            clock.Advance(PeerTransferMonitor.PeerRetryInterval);
            var outcome = await download.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.AreEqual(ExactFileTransferStatus.Completed, outcome.Status);
            Assert.AreEqual(2, client.DownloadCallCount);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [TestMethod]
    public async Task HandPickedDownload_QueuedAtAPeerThatLogsOffWaitsForItsReturn()
    {
        const string username = "Peer";
        const string filename = @"Share\File.bin";
        var client = new MockSoulseekClient([Response(username, filename)]);
        bool online = true;
        client.Presence = _ => online ? UserPresence.Online : UserPresence.Offline;
        client.QueuePosition = (_, _) => online ? 1 : -1;
        var queued = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        client.BeforeDownloadStartsAsync = (_, _, _) => online
            ? Task.CompletedTask : throw new UserOfflineException("User Peer appears to be offline");
        client.AfterDownloadStateChangedAsync = (_, _, state, ct) =>
        {
            if (client.DownloadCallCount > 1 || !state.HasFlag(TransferStates.Queued)) return Task.CompletedTask;
            queued.TrySetResult();
            return Task.Delay(Timeout.Infinite, ct);
        };
        var clock = new PeerTransferMonitorTests.ManualTimeProvider();
        var (runner, _, events) = CreateRunner(client, clock: clock);
        var placed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        events.DownloadStateChanged += change =>
        {
            if (change.Transfer.QueuePosition == 1) placed.TrySetResult();
        };
        var target = Target(username, filename);
        string root = CreateTempDirectory();
        try
        {
            var download = runner.DownloadFile(target, Path.Combine(root, "file.bin"),
                new RemoteFileJob(target) { SelectionSource = JobSelectionSource.PeerShares },
                new TransferSettings { NoIncompleteExt = true }, root, 30_000, publishToDuplicateCache: false);
            await queued.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await placed.Task.WaitAsync(TimeSpan.FromSeconds(10));

            online = false;
            clock.Advance(PeerTransferMonitor.QueuePositionInterval);
            monitor.RunDueChecks();
            // The file asks again, finds its peer offline and waits for it.
            await clock.WaitForDeadlineAsync(PeerTransferMonitor.QueuePositionInterval + PeerTransferMonitor.PeerRetryInterval);
            Assert.IsFalse(download.IsCompleted);

            online = true;
            clock.Advance(PeerTransferMonitor.PeerRetryInterval);
            var outcome = await download.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.AreEqual(ExactFileTransferStatus.Completed, outcome.Status);
            Assert.AreEqual(3, client.DownloadCallCount);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [TestMethod]
    public async Task HandPickedDownloads_WaitForRoomInAFullPeerQueueWithoutAskingAgain()
    {
        const string username = "Peer";
        string[] names = Enumerable.Range(0, 8).Select(i => $@"Share\{i}.bin").ToArray();
        var client = new MockSoulseekClient([new SearchResponse(username, 1, true, 100_000, 0,
            names.Select(name => TestHelpers.CreateSlFile(name, size: 16)).ToList())]);
        var gate = new TestHelpers.DownloadGate();
        client.BeforeDownloadCompletesAsync = gate.BlockAsync;
        var requests = new List<string>();
        bool full = true;
        client.BeforeDownloadStartsAsync = (_, name, _) =>
        {
            lock (requests)
            {
                requests.Add(name);
                if (!full || requests.Count <= 2) return Task.CompletedTask;
            }
            throw new TransferRejectedException("Too many files");
        };
        var (runner, _, events) = CreateRunner(client, requestsAtOnce: 1);
        int waiting = 0;
        var allWaiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        events.DownloadStateChanged += change =>
        {
            if (change.Transfer.Phase != TransferPhase.QueuedForPeer) return;
            if (Interlocked.Increment(ref waiting) == 6) allWaiting.TrySetResult();
        };
        string root = CreateTempDirectory();
        var settings = new TransferSettings { UnknownErrorRetries = 0, NoIncompleteExt = true };
        // The refused file is given up by its user while it waits.
        using var refusedCts = new CancellationTokenSource();
        int attemptsCancelled = 0, cancelled = 0;
        events.TransferAttemptCancelled += _ => Interlocked.Increment(ref attemptsCancelled);
        events.TransferCancelled += _ => Interlocked.Increment(ref cancelled);
        Task<ExactFileTransferOutcome> Download(string name)
        {
            var target = new PeerFileTarget(new PeerFileIdentity(username, name), 16, ".bin");
            return runner.DownloadFile(target, Path.Combine(root, Path.GetFileName(name.Replace('\\', '/'))),
                new RemoteFileJob(target) { SelectionSource = JobSelectionSource.PeerShares }, settings, root,
                30_000, ct: name == names[2] ? refusedCts.Token : null, publishToDuplicateCache: false);
        }

        try
        {
            // All are chosen together. One is being sent and one waits in the
            // peer's queue when the third is refused; the rest are still in line.
            var downloads = names.Select(Download).ToList();
            await allWaiting.Task.WaitAsync(TimeSpan.FromSeconds(5));
            lock (requests) Assert.AreEqual(3, requests.Count, "Files behind a refused one wait without being asked for.");

            // Its refused request stays a failed one: cancelling the wait is not its end.
            refusedCts.Cancel();
            await Assert.ThrowsAsync<OperationCanceledException>(() => downloads[2].WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.AreEqual((0, 1), (attemptsCancelled, cancelled));
            downloads.RemoveAt(2);

            lock (requests) full = false;
            gate.Open();
            var outcomes = await Task.WhenAll(downloads).WaitAsync(TimeSpan.FromSeconds(10));
            Assert.IsTrue(outcomes.All(outcome => outcome.Status == ExactFileTransferStatus.Completed));
            // They are asked for once ours have left the peer's queue, without a timer.
            lock (requests) Assert.AreEqual(8, requests.Count);
        }
        finally
        {
            gate.Open();
            Directory.Delete(root, recursive: true);
        }
    }

    [TestMethod]
    public async Task HandPickedDownloads_OfAnUnreachablePeerWaitWhileOneOfThemTriesIt()
    {
        const string username = "Peer";
        string[] names = Enumerable.Range(0, 4).Select(i => $@"Share\{i}.bin").ToArray();
        var client = new MockSoulseekClient([new SearchResponse(username, 1, true, 100_000, 0,
            names.Select(name => TestHelpers.CreateSlFile(name, size: 16)).ToList())]);
        var requested = new SemaphoreSlim(0);
        int requests = 0;
        bool reachable = false;
        client.BeforeDownloadStartsAsync = (_, _, _) =>
        {
            Interlocked.Increment(ref requests);
            requested.Release();
            return Volatile.Read(ref reachable) ? Task.CompletedTask : throw new ConnectionException("No connection could be made.");
        };
        var clock = new PeerTransferMonitorTests.ManualTimeProvider();
        var (runner, active, events) = CreateRunner(client, clock: clock);
        var waiting = new SemaphoreSlim(0);
        events.DownloadStateChanged += change =>
        {
            if (change.Transfer.Phase == TransferPhase.QueuedForPeer) waiting.Release();
        };
        string root = CreateTempDirectory();
        // Every file has retries left. A peer that cannot be reached is not asked
        // again at once all the same: it is held, and one file at a time tries it.
        var settings = new TransferSettings { UnknownErrorRetries = 2, NoIncompleteExt = true };
        Task<ExactFileTransferOutcome> Download(string name)
        {
            var target = new PeerFileTarget(new PeerFileIdentity(username, name), 16, ".bin");
            return runner.DownloadFile(target, Path.Combine(root, Path.GetFileName(name.Replace('\\', '/'))),
                new RemoteFileJob(target) { SelectionSource = JobSelectionSource.PeerShares }, settings, root,
                30_000, publishToDuplicateCache: false);
        }

        try
        {
            var downloads = new List<Task<ExactFileTransferOutcome>> { Download(names[0]) };
            Assert.IsTrue(await waiting.WaitAsync(TimeSpan.FromSeconds(5)));
            downloads.AddRange(names.Skip(1).Select(Download));
            for (int i = 1; i < names.Length; i++) Assert.IsTrue(await waiting.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.AreEqual(1, requests, "Files of a peer that cannot be reached wait without trying it themselves.");
            Assert.IsTrue(await requested.WaitAsync(TimeSpan.FromSeconds(5)));

            for (int wait = 1; wait <= 3; wait++)
            {
                await clock.WaitForDeadlineAsync(PeerTransferMonitor.PeerRetryInterval * wait);
                clock.Advance(PeerTransferMonitor.PeerRetryInterval);
                Assert.IsTrue(await requested.WaitAsync(TimeSpan.FromSeconds(5)), "Each pause ends with one file trying the peer.");
                // The file that tried waits again.
                Assert.IsTrue(await waiting.WaitAsync(TimeSpan.FromSeconds(5)));
            }
            Assert.AreEqual(4, requests);

            // The peer can be reached again: the file that finds out lets the others ask.
            Volatile.Write(ref reachable, true);
            await clock.WaitForDeadlineAsync(PeerTransferMonitor.PeerRetryInterval * 4);
            clock.Advance(PeerTransferMonitor.PeerRetryInterval);
            var outcomes = await Task.WhenAll(downloads).WaitAsync(TimeSpan.FromSeconds(10));
            Assert.IsTrue(outcomes.All(outcome => outcome.Status == ExactFileTransferStatus.Completed));
            Assert.AreEqual(4 + names.Length, requests);
            Assert.AreEqual(0, active.ActiveDownloads.Count());
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task FileThatArrivedWhileItWaitedForItsPeer_IsKeptInsteadOfTransferred(bool callerCompletes)
    {
        const string username = "Peer";
        const string filename = @"Share\File.bin";
        var client = new MockSoulseekClient([Response(username, filename)]);
        string root = CreateTempDirectory();
        string destination = Path.Combine(root, "file.bin");
        string fetched = Path.Combine(root, "fetched.bin");
        var target = Target(username, filename);
        string kept = new('k', (int)target.Size!.Value);
        var owner = new RemoteFileJob(target);
        using var files = new DownloadFileOperations(2);
        // The peer answers after another job of the workflow has fetched the same file.
        client.BeforeDownloadStartsAsync = async (_, _, ct) =>
        {
            await File.WriteAllTextAsync(fetched, kept, ct);
            await files.WithCacheAsync(cache => { cache.Publish(fetched, target, owner.WorkflowId); return true; });
        };
        var (runner, active, events) = CreateRunner(client, files);
        int ended = 0, completed = 0;
        events.TransferFailed += _ => ended++;
        events.TransferCancelled += _ => ended++;
        events.TransferCompleted += _ => completed++;

        try
        {
            var outcome = await runner.DownloadFile(target, destination, owner,
                new TransferSettings { UnknownErrorRetries = 3 }, root, 30_000, publishToDuplicateCache: false,
                completeAfterPlacement: callerCompletes);

            Assert.AreEqual(ExactFileTransferStatus.Completed, outcome.Status);
            Assert.AreEqual(1, client.DownloadCallCount);
            // A caller that completes the transfer itself receives it to complete.
            Assert.AreEqual((0, callerCompletes ? 0 : 1), (ended, completed), "The download ends as complete, once.");
            Assert.AreEqual(callerCompletes, outcome.Result!.TransferId.HasValue);
            Assert.AreEqual(kept, await File.ReadAllTextAsync(destination));
            Assert.AreEqual(2, Directory.EnumerateFileSystemEntries(root).Count(), "No partial file may remain.");
            Assert.AreEqual(0, active.ActiveDownloads.Count());
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [TestMethod]
    public async Task EmptyFile_IsDownloadedAsAnEmptyFile()
    {
        const string username = "Peer";
        const string filename = @"Share\Empty.bin";
        var client = new MockSoulseekClient([new SearchResponse(username, 1, true, 100, 0,
            [TestHelpers.CreateSlFile(filename, size: 0)])]);
        var (runner, active, _) = CreateRunner(client);
        var target = new PeerFileTarget(new PeerFileIdentity(username, filename), 0, ".bin");
        string root = CreateTempDirectory();
        string destination = Path.Combine(root, "empty.bin");

        try
        {
            var outcome = await runner.DownloadFile(target, destination, new RemoteFileJob(target),
                new TransferSettings(), root, 30_000, publishToDuplicateCache: false);

            Assert.AreEqual(ExactFileTransferStatus.Completed, outcome.Status);
            Assert.AreEqual(0, new FileInfo(destination).Length);
            Assert.AreEqual(1, Directory.EnumerateFileSystemEntries(root).Count());
            Assert.AreEqual(0, active.ActiveDownloads.Count());
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [TestMethod]
    public async Task MissingPeer_IsNotRetriedAndLeavesNoLiveTransfer()
    {
        var client = new MockSoulseekClient([]);
        var (runner, active, _) = CreateRunner(client);
        var target = Target("Missing", @"Share\File.bin");
        var owner = new RemoteFileJob(target);
        string root = CreateTempDirectory();
        var settings = new TransferSettings { UnknownErrorRetries = 5, NoIncompleteExt = true };

        try
        {
            await Assert.ThrowsExactlyAsync<UserNotFoundException>(() => runner.DownloadFile(
                target, Path.Combine(root, "file.bin"), owner, settings, root,
                30_000, publishToDuplicateCache: false));

            Assert.AreEqual(1, client.DownloadCallCount);
            Assert.AreEqual(0, active.ActiveDownloads.Count());
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [TestMethod]
    [DataRow(TransferFailureReason.ConnectionFailed)]
    [DataRow(TransferFailureReason.LocalStorageError)]
    [DataRow(TransferFailureReason.TimedOut)]
    [DataRow(TransferFailureReason.FileChanged)]
    [DataRow(TransferFailureReason.PeerFailure)]
    public async Task FailedAttemptAndTerminalTransferReportTheSameCause(TransferFailureReason expected)
    {
        const string username = "Peer";
        const string filename = @"Share\File.bin";
        var client = new MockSoulseekClient([Response(username, filename)]);
        Exception error = expected switch
        {
            TransferFailureReason.ConnectionFailed => new OperationCanceledException("Transport ended early"),
            TransferFailureReason.LocalStorageError => new IOException("Transfer failed",
                new DownloadDestinationException("Could not write the local file.", new IOException("Disk full"))),
            TransferFailureReason.TimedOut => new ConnectionException("Transfer failed", new TimeoutException()),
            TransferFailureReason.FileChanged => new TransferSizeMismatchException(16, 0),
            _ => new IOException("Transfer failed"),
        };
        client.BeforeDownloadStartsAsync = (_, _, _) => throw error;
        var (runner, active, events) = CreateRunner(client);
        var target = Target(username, filename);
        var owner = new RemoteFileJob(target) { BelongsToAlbum = true };
        string root = CreateTempDirectory();
        TransferFailedChange? failed = null;
        TransferCancelledChange? cancelled = null;
        TransferAttemptFailedChange? failedAttempt = null;
        events.TransferFailed += change => failed = change;
        events.TransferCancelled += change => cancelled = change;
        events.TransferAttemptFailed += change => failedAttempt = change;

        try
        {
            var thrown = await Assert.ThrowsAsync<Exception>(() => runner.DownloadFile(
                target, Path.Combine(root, "file.bin"), owner,
                new TransferSettings { NoIncompleteExt = true, UnknownErrorRetries = 0 }, root,
                30_000, publishToDuplicateCache: false));

            Assert.IsNotNull(failed);
            Assert.AreSame(error, thrown);
            Assert.AreEqual(expected, failed.Reason);
            Assert.IsNotNull(failedAttempt);
            Assert.AreEqual(expected, failedAttempt.Reason);
            Assert.AreEqual(1, client.DownloadCallCount);
            Assert.IsNull(cancelled);
            Assert.AreEqual(0, active.ActiveDownloads.Count());
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task RequestedTokenCancellation_IsTransferCancellation(bool songOwner)
    {
        const string username = "Peer";
        const string filename = @"Share\File.bin";
        using var cancellation = new CancellationTokenSource();
        var client = new MockSoulseekClient([Response(username, filename)]);
        client.BeforeDownloadStartsAsync = (_, _, _) =>
        {
            cancellation.Cancel();
            throw new OperationCanceledException(cancellation.Token);
        };
        var (runner, active, events) = CreateRunner(client);
        var target = Target(username, filename);
        FileDownloadJob owner = songOwner
            ? new SongJob(new SongQuery { Title = "File" })
            {
                ActiveCandidate = new FileCandidate(target, new SearchPeerSnapshot(username, 1, 1234, false)),
            }
            : new RemoteFileJob(target);
        string root = CreateTempDirectory();
        TransferFailedChange? failed = null;
        TransferCancelledChange? cancelled = null;
        events.TransferFailed += change => failed = change;
        events.TransferCancelled += change => cancelled = change;

        try
        {
            await Assert.ThrowsExactlyAsync<OperationCanceledException>(() => runner.DownloadFile(
                target, Path.Combine(root, "file.bin"), owner,
                new TransferSettings { NoIncompleteExt = true }, root,
                30_000, cancellation.Token,
                publishToDuplicateCache: false));

            Assert.IsNotNull(cancelled);
            Assert.AreEqual(TransferCancellationReason.OwningJob, cancelled.Reason,
                "A cancelled token without a user request is not attributed to the user.");
            Assert.IsNull(failed);
            Assert.AreEqual(0, active.ActiveDownloads.Count());
            if (owner is SongJob song)
            {
                song.ActiveCandidate = null;
                Assert.AreEqual(target.Identity, song.LastAttemptedCandidate?.Target.Identity);
                Assert.IsNull(song.ResolvedTarget);
                Assert.IsNull(song.ExactTarget);
                var snapshot = (Sockseek.Core.Snapshots.SongJobSnapshotPayload)
                    Sockseek.Core.Snapshots.CoreSnapshotFactory.CreateJob(song, 1).Payload;
                Assert.AreEqual(filename, snapshot.LastAttemptedCandidate?.Filename);
                Assert.AreEqual(1234, snapshot.LastAttemptedCandidate?.Peer.UploadSpeed);
                Assert.AreEqual(false, snapshot.LastAttemptedCandidate?.Peer.HasFreeUploadSlot);
                Assert.IsNull(snapshot.ResolvedTarget);
            }
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [TestMethod]
    public async Task FailureAfterProgress_ReportsTheCurrentTransferredByteCount()
    {
        const string username = "Peer";
        const string filename = @"Share\File.bin";
        var client = new MockSoulseekClient([Response(username, filename)]);
        client.AfterDownloadProgress = (_, _) => throw new IOException("failed after progress");
        var (runner, _, events) = CreateRunner(client);
        var target = Target(username, filename);
        var owner = new RemoteFileJob(target) { BelongsToAlbum = true };
        string root = CreateTempDirectory();
        TransferFailedChange? failed = null;
        events.TransferFailed += change => failed = change;

        try
        {
            var settings = new TransferSettings { NoIncompleteExt = true, UnknownErrorRetries = 0 };
            await Assert.ThrowsExactlyAsync<IOException>(() => runner.DownloadFile(
                target, Path.Combine(root, "file.bin"), owner,
                settings, root,
                30_000, publishToDuplicateCache: false));

            Assert.IsNotNull(failed);
            Assert.AreEqual(target.Size, owner.BytesTransferred);
            Assert.AreEqual(target.Size, failed.Transfer.BytesTransferred);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task ReusedCopy_RespectsPublicationPolicyBeforeOutputOrganization(bool publishCopy)
    {
        var target = Target("Peer", @"Share\File.bin");
        using var files = new DownloadFileOperations(2);
        var client = new MockSoulseekClient([Response(target.Username, target.Filename)]);
        var (runner, _, _) = CreateRunner(client, files);
        string root = CreateTempDirectory();
        string original = Path.Combine(root, "final.bin");
        string copy = Path.Combine(root, "staged", "copy.bin");
        var settings = new TransferSettings { NoIncompleteExt = true };
        var song = new SongJob(new SongQuery { Title = "File" })
        {
            ActiveCandidate = new FileCandidate(target, new SearchPeerSnapshot(target.Username, 1, 1234, true)),
        };
        try
        {
            System.IO.File.WriteAllBytes(original, new byte[checked((int)target.Size!.Value)]);
            await files.WithCacheAsync(cache => { cache.Publish(original, target, song.WorkflowId); return true; });
            var outcome = await runner.DownloadFile(target, copy, song, settings, root,
                30_000, publishToDuplicateCache: publishCopy);
            Assert.AreEqual(ExactFileTransferStatus.Completed, outcome.Status);
            Assert.AreEqual(0, client.DownloadCallCount);
            Assert.AreEqual(target.Size, new FileInfo(copy).Length);
            Assert.IsNull(song.LastAttemptedCandidate, "A local reused copy is not a new peer attempt.");
            var reusable = await ReusableAsync(files, target, song.WorkflowId);
            Assert.IsNotNull(reusable);
            Assert.AreEqual(publishCopy ? copy : original, reusable.OutputPath,
                "An unpublished staging copy must not replace the stable source used by concurrent duplicates.");
            if (publishCopy) File.Delete(reusable.OutputPath);
            else
            {
                DateTime originalTime = File.GetLastWriteTimeUtc(reusable.OutputPath);
                File.WriteAllBytes(reusable.OutputPath, Enumerable.Repeat((byte)1, checked((int)target.Size.Value)).ToArray());
                File.SetLastWriteTimeUtc(reusable.OutputPath, originalTime.AddSeconds(10));
            }
            Assert.IsNull(await ReusableAsync(files, target, song.WorkflowId));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task SelectedFilesResolveEqualLengthConflictsAcrossRequestsAndReuseKnownSources(bool direct)
    {
        var target = Target("Peer", @"Live\Disc 1\Opening.bin");
        var client = new MockSoulseekClient([Response(target.Username, target.Filename)]);
        var (runner, _, events) = CreateRunner(client);
        string root = CreateTempDirectory();
        string path = Path.Combine(root, "Opening.bin");
        string second = Path.Combine(root, "Opening (2).bin");
        var completed = new List<string>();
        events.TransferCompleted += change => completed.Add(change.FinalLocalPath);
        var owner = new RemoteFileJob(target) { SelectionSource = JobSelectionSource.ManualSearch };
        owner.Config = DefaultJobSettingsResolver.Instance.Resolve(new DownloadSettings { Transfer = { NoIncompleteExt = direct } }, owner);
        Task<ExactFileTransferOutcome> Download(bool skipExisting) => runner.DownloadFile(target, path,
            owner, owner.Config.Transfer, root, 30_000, allowOverwrite: !skipExisting, allowReuse: skipExisting);
        try
        {
            byte[] original = new byte[16];
            File.WriteAllBytes(path, original);
            var forced = await Download(false);
            Assert.AreEqual(second, forced.Result?.OutputPath);
            var repeated = await Download(true);
            Assert.AreEqual(ExactFileTransferStatus.AlreadyExists, repeated.Status);
            Assert.AreEqual(second, repeated.Result?.OutputPath);
            Assert.AreEqual(1, client.DownloadCallCount);

            owner.WorkflowId = Guid.NewGuid();
            Assert.AreEqual(second, (await Download(true)).Result?.OutputPath);
            CollectionAssert.AreEqual(new[] { second, second }, completed);
            CollectionAssert.AreEqual(original, File.ReadAllBytes(path));
            CollectionAssert.AreEqual(Enumerable.Range(0, 16).Select(i => (byte)i).ToArray(), File.ReadAllBytes(second));
            Assert.HasCount(2, Directory.GetFiles(root, "*", SearchOption.AllDirectories));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [TestMethod]
    public async Task PublishingReplacement_InvalidatesEveryPriorIdentityForThatPath()
    {
        string root = CreateTempDirectory();
        string output = Path.Combine(root, "file.bin");
        using var files = new DownloadFileOperations(2);
        var first = Target("first-peer", @"Share\First.bin");
        var second = Target("second-peer", @"Share\Second.bin");
        Guid firstWorkflow = Guid.NewGuid(), secondWorkflow = Guid.NewGuid();
        try
        {
            System.IO.File.WriteAllBytes(output, new byte[16]);
            await files.WithCacheAsync(cache => { cache.Publish(output, first, firstWorkflow); return true; });
            System.IO.File.WriteAllBytes(output, Enumerable.Repeat((byte)1, 16).ToArray());
            await files.WithCacheAsync(cache => { cache.Publish(output, second, secondWorkflow); return true; });

            Assert.IsNull(await ReusableAsync(files, first, firstWorkflow));
            var retained = await ReusableAsync(files, second, secondWorkflow);
            Assert.IsNotNull(retained);
            Assert.AreEqual(Path.GetFullPath(output), retained.OutputPath);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [TestMethod]
    public async Task ConcurrentDifferentTargets_SharingOutput_DoNotOverwriteWhenSkipExistingApplies()
    {
        var firstTarget = Target("first-peer", @"Share\First.bin");
        var secondTarget = Target("second-peer", @"Share\Second.bin");
        var client = new MockSoulseekClient(
        [
            Response(firstTarget.Username, firstTarget.Filename),
            Response(secondTarget.Username, secondTarget.Filename),
        ]);
        var firstOwner = new RemoteFileJob(firstTarget);
        var secondOwner = new RemoteFileJob(secondTarget);
        var firstEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        client.BeforeDownloadStartsAsync = async (_, remotePath, cancellationToken) =>
        {
            if (remotePath != firstTarget.Filename)
                return;
            firstEntered.TrySetResult();
            await releaseFirst.Task.WaitAsync(cancellationToken);
        };
        using var files = new DownloadFileOperations(2);
        var (runner, _, _) = CreateRunner(client, files);
        string root = CreateTempDirectory();
        string output = Path.Combine(root, "file.bin");
        var settings = new TransferSettings { NoIncompleteExt = true };

        try
        {
            Task<ExactFileTransferOutcome> first = runner.DownloadFile(
                firstTarget,
                output,
                firstOwner,
                settings,
                root,
                30_000,
                allowOverwrite: false);
            await firstEntered.Task;
            Task<ExactFileTransferOutcome> second = runner.DownloadFile(
                secondTarget,
                output,
                secondOwner,
                settings,
                root,
                30_000,
                allowOverwrite: false);

            releaseFirst.TrySetResult();
            Assert.AreEqual(ExactFileTransferStatus.Completed, (await first).Status);
            Assert.AreEqual(ExactFileTransferStatus.AlreadyExists, (await second).Status);
            Assert.AreEqual(1, client.DownloadCallCount);
            Assert.IsNotNull(await ReusableAsync(files, firstTarget, firstOwner.WorkflowId));
            Assert.IsNull(await ReusableAsync(files, secondTarget, secondOwner.WorkflowId));
        }
        finally
        {
            releaseFirst.TrySetResult();
            Directory.Delete(root, recursive: true);
        }
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task SkipExistingProtectsTheDestinationEvenWhenItsSizeDiffers(bool changeSize)
    {
        using var files = new DownloadFileOperations(2);
        var target = Target("Peer", @"Share\File.bin");
        var client = new MockSoulseekClient([Response(target.Username, target.Filename)]);
        var (runner, _, _) = CreateRunner(client, files);
        string root = CreateTempDirectory();
        string path = Path.Combine(root, "output.bin");
        var settings = new TransferSettings();
        try
        {
            Assert.AreEqual(ExactFileTransferStatus.Completed, (await runner.DownloadFile(target, path,
                new RemoteFileJob(target), settings, root, 30_000)).Status);
            if (changeSize) File.WriteAllBytes(path, [1, 2]);
            Assert.AreEqual(ExactFileTransferStatus.AlreadyExists, (await runner.DownloadFile(target, path,
                new RemoteFileJob(target), settings, root, 30_000, allowOverwrite: false)).Status);
            Assert.AreEqual(1, client.DownloadCallCount);
            Assert.AreEqual(changeSize ? 2 : target.Size, new FileInfo(path).Length);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    private static ValueTask<DownloadFileOperations.Cache.CachedDownload?> ReusableAsync(
        DownloadFileOperations files, PeerFileTarget target, Guid workflowId)
        => files.WithCacheAsync(cache => cache.TryGetReusable(target, workflowId, out var found) ? found : null);

    // The monitor of the runner created last.
    private PeerTransferMonitor monitor = null!;

    private (ExactPeerFileTransferRunner Runner, ActiveDownloadTracker Active, DownloadEvents Events)
        CreateRunner(MockSoulseekClient client, DownloadFileOperations? files = null, TimeProvider? clock = null,
            int? requestsAtOnce = null)
    {
        var engineSettings = new EngineSettings { Username = "test", Password = "test" };
        var active = new ActiveDownloadTracker();
        var events = new DownloadEvents();
        var closer = files ?? new DownloadFileOperations(engineSettings.ConcurrentJobs);
        if (files == null) fileWorkers.Add(closer);
        return (
            new ExactPeerFileTransferRunner(
                client,
                TestHelpers.CreateMockClientManager(client, engineSettings),
                active,
                events,
                monitor = new PeerTransferMonitor(active, clock), closer,
                new DownloadSlots(requestsAtOnce ?? engineSettings.ConcurrentJobs)),
            active,
            events);
    }

    private static SearchResponse Response(string username, string filename)
        => new(
            username,
            token: 1,
            hasFreeUploadSlot: true,
            uploadSpeed: 100,
            queueLength: 0,
            fileList: [new Soulseek.File(1, filename, 16, ".bin")]);

    private static PeerFileTarget Target(string username, string filename)
        => new(new PeerFileIdentity(username, filename), 16, ".bin");

    private static string CreateTempDirectory()
    {
        string path = Path.Combine(Path.GetTempPath(), "sockseek-exact-runner-" + Guid.NewGuid());
        Directory.CreateDirectory(path);
        return path;
    }
}
