using System.Diagnostics.CodeAnalysis;
using System.Diagnostics;
using System.Collections.Concurrent;
using Microsoft.Extensions.Logging.Abstractions;
using Sockseek.Core.Models;
using Sockseek.Core.Jobs;

namespace Sockseek.Core.Services;

/// <summary>
/// Owns output I/O and duplicate publication for an engine run. Cache-sensitive
/// operations run one at a time; stream writes/close/cleanup remain independent.
/// Waiting output updates stay queued, rather than occupying a request or file
/// worker behind another operation's disk I/O. Only files a peer has begun to send
/// are open. Shutdown drains all accepted operations.
/// </summary>
internal sealed class DownloadFileOperations : IDisposable
{
    private readonly int concurrency;
    private readonly ILogger logger;
    private readonly object gate = new();
    private readonly Queue<Work> operations = [];
    private readonly Queue<Work> outputUpdates = [];
    private readonly LinkedList<Work> outputDocuments = [];
    private readonly List<Thread> workers = [];
    private readonly Cache cache = new();
    private readonly Dictionary<DownloadOutputFile, OutputWrite> outputWrites = [];
    private readonly Dictionary<string, OutputPathClaim> outputPathClaims = new(PathComparer);
    private int runningWorkers;
    private bool updatingOutput;
    private bool preferOutputUpdate;
    private bool stopping;

    internal static StringComparer PathComparer { get; } = OperatingSystem.IsWindows()
        ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    public DownloadFileOperations(int concurrency, ILogger? logger = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(concurrency);
        this.concurrency = concurrency;
        this.logger = logger ?? NullLogger.Instance;
    }

    // The cache is accessible only inside serialized output operations. No lock
    // protecting an in-memory index is held across filesystem work or callbacks.
    public ValueTask<T> WithCacheAsync<T>(Func<Cache, T> work)
        => ExecuteAsync(() => work(cache), outputUpdate: true);

    public DownloadIndexStore Indexes { get; } = new();
    public void RetireWorkflow(Guid workflowId)
    {
        cache.RetireWorkflow(workflowId);
        Indexes.RetireWorkflow(workflowId);
    }
    internal int CachedDownloadCount => cache.Count;

    private sealed class OutputWrite
    {
        public Task<Exception?> Completion = Task.FromResult<Exception?>(null);
        public bool Queued;
        public bool Failing;
        public readonly long StartedAt = Stopwatch.GetTimestamp();
        public int Publications;
        public LinkedListNode<Work>? Pending;
    }

    public void RequestOutputUpdate(DownloadOutputFile document)
    {
        if (!document.IsWritable) return;
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(stopping, this);
            if (!outputWrites.TryGetValue(document, out var state))
                outputWrites.Add(document, state = new());
            if (state.Queued) return;
            state.Queued = true;
            var work = new Work<Exception?>(() =>
            {
                // Coalesce only work which has not started. A request arriving
                // during capture/write owns a later completion and cannot be
                // acknowledged by a snapshot which predates its facts.
                lock (gate) { state.Queued = false; state.Pending = null; }
                try
                {
                    if (document.PublishPending()) state.Publications++;
                    if (state.Failing)
                        DownloadLogMessages.OutputPublicationRecovered(logger, document.OperationId);
                    state.Failing = false;
                    return null;
                }
                catch (Exception exception)
                {
                    if (!state.Failing)
                        DownloadLogMessages.OutputPublicationDegraded(logger, document.OperationId);
                    state.Failing = true;
                    // The owning workflow reports a terminal failure once.
                    // A superseded background attempt has no unobserved fault.
                    return exception;
                }
            });
            state.Completion = work.Completion.Task;
            // A burst of payload work should produce a coalesced document,
            // not another complete replacement between each file operation.
            state.Pending = outputDocuments.AddLast(work);
            WakeWorker();
        }
    }

    public async Task<Exception?> FlushOutputAsync(DownloadOutputFile document)
    {
        if (!document.IsWritable) return null;
        OutputWrite state;
        Task<Exception?> completion;
        lock (gate)
        {
            RequestOutputUpdate(document);
            state = outputWrites[document];
            completion = state.Completion;
            if (state.Pending is { List: not null } pending)
            {
                // Finalization is a barrier, not idle maintenance: other live
                // workflows cannot indefinitely postpone a completed root.
                outputDocuments.Remove(pending);
                outputUpdates.Enqueue(pending.Value);
                state.Pending = null;
                WakeWorker();
            }
        }
        Exception? failure = await completion.ConfigureAwait(false);
        lock (gate)
            if (ReferenceEquals(outputWrites.GetValueOrDefault(document), state)
                && ReferenceEquals(state.Completion, completion) && !state.Queued)
                outputWrites.Remove(document);
        if (failure is null)
            DownloadLogMessages.OutputPublicationCompleted(logger,
                document.OperationId, (long)Stopwatch.GetElapsedTime(state.StartedAt).TotalMilliseconds, state.Publications);
        return failure;
    }

    /// <summary>
    /// Decides, before a peer is asked, whether the file needs a transfer at
    /// all. With <paramref name="incompletePath"/> it also fails for a
    /// destination that is visibly blocked, without leaving anything on disk:
    /// the file itself is only opened when the peer starts sending.
    /// </summary>
    public ValueTask<ExactFileTransferOutcome?> TryReuseAsync(PeerFileTarget target, string outputPath, Guid jobId, Guid workflowId,
        bool publish, bool allowOverwrite, bool allowReuse = true, SongJob? song = null, bool selectionLayout = false,
        string? incompletePath = null)
        => WithCacheAsync(state =>
        {
            var reused = TryReuse(state, target, outputPath, jobId, workflowId, publish, allowOverwrite, allowReuse, song, selectionLayout);
            if (reused == null && incompletePath != null)
                CheckDestination(incompletePath, numbersCollisions: selectionLayout && PathEquals(incompletePath, outputPath));
            return reused;
        });

    private static void CheckDestination(string path, bool numbersCollisions)
    {
        if (!numbersCollisions && Directory.Exists(path))
            throw new DownloadPreparationException($"Sockseek could not open '{path}' for writing.",
                new IOException("A directory has this name."), path);
        string directory = Path.GetDirectoryName(path)!;
        for (string? ancestor = directory; ancestor != null; ancestor = Path.GetDirectoryName(ancestor))
        {
            if (Directory.Exists(ancestor)) return;
            if (File.Exists(ancestor))
                throw new DownloadPreparationException($"Sockseek could not create directory '{directory}'.",
                    new IOException($"'{ancestor}' is a file."), directory, isDirectory: true);
        }
    }

    public ValueTask<(ExactFileTransferOutcome? Reused, DownloadOutput? Output)> PrepareAsync(
        PeerFileTarget target, string outputPath, string incompletePath, Guid jobId, Guid workflowId,
        bool publish, bool allowOverwrite, bool allowReuse = true, SongJob? song = null, bool selectionLayout = false)
        => WithCacheAsync<(ExactFileTransferOutcome?, DownloadOutput?)>(state =>
        {
            var reused = TryReuse(state, target, outputPath, jobId, workflowId, publish, allowOverwrite, allowReuse, song, selectionLayout);
            // No callback/queue gap between the final reuse decision and opening
            // a new output: another completed publication cannot be missed here.
            if (reused != null) return (reused, null);
            var output = selectionLayout && PathEquals(incompletePath, outputPath)
                ? OpenNewSelection(state, outputPath)
                : Open(state, incompletePath);
            return (null, output);
        });

    private DownloadOutput OpenNewSelection(Cache state, string path)
    {
        // Reserve a visible numbered filename before writing if another selection owns this name.
        DownloadOutput? output = null;
        Utils.ResolvePathCollision(path, candidate =>
        {
            if (Directory.Exists(candidate)) return false;
            try { output = Open(state, candidate, FileMode.CreateNew); }
            catch (DownloadDestinationException ex) when (ex.InnerException is IOException && File.Exists(candidate)) { return false; }
            return true;
        });
        return output!;
    }

    public ValueTask<Stream> OpenAsync(string path) => WithCacheAsync(state => Open(state, path).Stream);

    private static void CreateOutputDirectory(string path)
    {
        var directory = Path.GetDirectoryName(path)!;
        try { Directory.CreateDirectory(directory); }
        catch (Exception ex) when (DownloadDestinationException.IsFileError(ex))
        {
            throw new DownloadPreparationException($"Sockseek could not create directory '{directory}'.", ex, directory, isDirectory: true);
        }
    }

    private DownloadOutput Open(Cache state, string path, FileMode mode = FileMode.OpenOrCreate)
    {
        try
        {
            // FileMode.Create unconditionally ftruncates even a new file on Unix.
            // On ext4 that can force buffered downloads through the journal at close,
            // stalling unrelated FULL-WAL commits. Only truncate an actual old payload.
            var output = Utils.InCreatedDirectory(() => CreateOutputDirectory(path), () => new FileStream(path, mode,
                FileAccess.ReadWrite, FileShare.Read, bufferSize: 1, FileOptions.SequentialScan));
            try
            {
                state.InvalidatePath(path);
                if (mode == FileMode.OpenOrCreate && output.Length != 0) output.SetLength(0);
            }
            catch { output.Dispose(); throw; }
            // Data mostly arrives a few KB at a time, and every write through WorkerStream
            // is a handoff to these owned I/O workers. Collect it into one full chunk first.
            return new DownloadOutput(output.Name,
                new BufferedStream(new WorkerStream(output, this), SoulseekClientManager.TransferBufferBytes), this);
        }
        catch (Exception ex) when (DownloadDestinationException.IsFileError(ex) && ex is not DownloadPreparationException)
        {
            throw new DownloadPreparationException($"Sockseek could not open '{path}' for writing.", ex, path);
        }
    }

    internal sealed class DownloadOutput(string path, Stream stream, DownloadFileOperations owner) : IAsyncDisposable
    {
        public string Path { get; } = path;
        public Stream Stream { get; } = stream;
        public ValueTask DisposeAsync() => Stream.CanWrite ? owner.CloseAsync(Stream) : ValueTask.CompletedTask;
    }

    private ExactFileTransferOutcome? TryReuse(Cache cache, PeerFileTarget target, string outputPath,
        Guid jobId, Guid workflowId, bool publishToDuplicateCache, bool allowOverwrite, bool allowReuse, SongJob? song, bool selectionLayout)
    {
        if (!selectionLayout && !allowOverwrite && File.Exists(outputPath))
        {
            // Outside a folder download, a song has the selection layout.
            if (DownloadedFiles.KeepExistingOutput(song, outputPath, inFolder: true))
                return ExactFileTransferOutcome.AlreadyExists(target, outputPath);
            cache.InvalidatePath(outputPath);
            allowOverwrite = true;
        }
        if (!allowReuse || !cache.TryGetReusable(target, workflowId, out var existingDownload)) return null;
        var existingPath = existingDownload.OutputPath;

        DownloadLogMessages.JobDecision(
            logger,
            jobId,
            "reusing existing transfer");

        try
        {
            if (selectionLayout)
            {
                var placed = cache.PlaceFile(existingPath, outputPath, cleanupRoot: null);
                if (placed.Matched) return ExactFileTransferOutcome.AlreadyExists(target, placed.Path);
                outputPath = placed.Path;
            }
            else if (!PathEquals(existingPath, outputPath))
            {
                DownloadLogMessages.JobDecision(
                    logger,
                    jobId,
                    "copying reused transfer");
                cache.InvalidatePath(outputPath);
                CreateOutputDirectory(outputPath);
                try { Utils.CopyToDestination(existingPath, outputPath, allowOverwrite); }
                catch (IOException) when (!allowOverwrite && File.Exists(outputPath))
                {
                    return ExactFileTransferOutcome.AlreadyExists(target, outputPath);
                }
            }
        }
        catch (Exception ex) when (ex is not DownloadPreparationException && DownloadDestinationException.IsFileError(ex))
        {
            throw new DownloadDestinationException($"Sockseek could not copy '{existingPath}' to '{outputPath}'.", ex);
        }

        // A reused path belongs to this workflow too. Staging copies remain
        // private until their finalizer publishes the organized path.
        if (publishToDuplicateCache) cache.Publish(outputPath, target, workflowId);

        return ExactFileTransferOutcome.Completed(new ExactFileTransferResult(outputPath, target));
    }

    internal static bool PathEquals(string left, string right)
        => string.Equals(Path.GetFullPath(left), Path.GetFullPath(right), OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    public ValueTask ResetPartialAsync(Stream output) => Enqueue(() =>
    {
        if (output.Length == 0) return;
        output.SetLength(0);
        output.Position = 0;
    });

    public ValueTask CloseAsync(Stream stream) => Enqueue(stream.Dispose);

    public ValueTask DeleteIncompleteAsync(string path, string? cleanupRoot = null)
        => Enqueue(() =>
        {
            if (!File.Exists(path)) return;
            if (string.IsNullOrWhiteSpace(cleanupRoot)) File.Delete(path);
            else Utils.DeleteFileAndParentsIfEmpty(path, cleanupRoot);
        });

    private ValueTask Enqueue(Action action, bool outputUpdate = false)
        => new(ExecuteAsync(() => { action(); return true; }, outputUpdate).AsTask());

    private ValueTask<T> ExecuteAsync<T>(Func<T> action, bool outputUpdate = false)
    {
        var work = new Work<T>(action);
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(stopping, this);
            (outputUpdate ? outputUpdates : operations).Enqueue(work);
            WakeWorker();
        }
        return new(work.Completion.Task);
    }

    private void WakeWorker()
    {
        int runnable = operations.Count + (!updatingOutput && (outputUpdates.Count > 0 || outputDocuments.Count > 0) ? 1 : 0);
        if (runnable > workers.Count - runningWorkers && workers.Count < concurrency)
        {
            var worker = new Thread(Run) { IsBackground = true, Name = "Sockseek file I/O" };
            worker.UnsafeStart();
            workers.Add(worker);
        }
        Monitor.Pulse(gate);
    }

    private abstract class Work
    {
        public abstract void Execute();
    }

    private sealed class Work<T>(Func<T> action) : Work
    {
        private Func<T>? pending = action;
        public TaskCompletionSource<T> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override void Execute()
        {
            // Idle workers may retain their last Work. Release its callback so
            // a finished document cannot keep a retired workflow tree alive.
            var execute = Interlocked.Exchange(ref pending, null)!;
            try { Completion.SetResult(execute()); }
            catch (Exception exception) { Completion.SetException(exception); }
        }
    }

    private void Run()
    {
        while (true)
        {
            Work next;
            bool outputUpdate;
            lock (gate)
            {
                while (operations.Count == 0 && (updatingOutput || outputUpdates.Count == 0 && outputDocuments.Count == 0))
                {
                    if (stopping && outputUpdates.Count == 0 && outputDocuments.Count == 0) return;
                    Monitor.Wait(gate);
                }
                outputUpdate = !updatingOutput && (outputUpdates.Count > 0
                    && (operations.Count == 0 || preferOutputUpdate)
                    || operations.Count == 0 && outputDocuments.Count > 0);
                if (outputUpdate && outputUpdates.Count == 0)
                {
                    next = outputDocuments.First!.Value;
                    outputDocuments.RemoveFirst();
                }
                else next = (outputUpdate ? outputUpdates : operations).Dequeue();
                preferOutputUpdate = !outputUpdate;
                if (outputUpdate) updatingOutput = true;
                runningWorkers++;
            }
            try
            {
                next.Execute();
            }
            finally
            {
                lock (gate)
                {
                    runningWorkers--;
                    if (outputUpdate)
                    {
                        updatingOutput = false;
                        // Only one further output update can run. During drain,
                        // also let idle workers observe the final empty queue.
                        if (stopping) Monitor.PulseAll(gate);
                        else Monitor.Pulse(gate);
                    }
                }
            }
        }
    }

    public async ValueTask<IDisposable> ClaimOutputPathAsync(string outputPath, CancellationToken cancellationToken,
        Action? beforeWaiting = null)
    {
        string path = Path.GetFullPath(outputPath);
        OutputPathClaim claim;
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(stopping, this);
            if (!outputPathClaims.TryGetValue(path, out claim!))
                outputPathClaims.Add(path, claim = new OutputPathClaim());
            claim.ReferenceCount++;
        }
        try
        {
            // An uncontended claim adds no cancellation checkpoint before normal
            // transfer lifecycle publication. Cancellation still aborts a wait.
            if (!claim.Semaphore.Wait(0))
            {
                beforeWaiting?.Invoke();
                await claim.Semaphore.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
            return new OutputPathLease(this, path, claim);
        }
        catch { ReleaseClaim(path, claim, acquired: false); throw; }
    }

    private void ReleaseClaim(string path, OutputPathClaim claim, bool acquired)
    {
        if (acquired) claim.Semaphore.Release();
        lock (gate)
        {
            if (--claim.ReferenceCount == 0)
            {
                outputPathClaims.Remove(path);
                claim.Semaphore.Dispose();
            }
        }
    }

    public void Dispose()
    {
        Thread[] draining;
        lock (gate)
        {
            stopping = true;
            Monitor.PulseAll(gate);
            draining = workers.ToArray();
        }
        foreach (var worker in draining) worker.Join();
        Indexes.Clear();
    }

    private sealed class OutputPathClaim
    {
        public SemaphoreSlim Semaphore { get; } = new(1, 1);
        public int ReferenceCount { get; set; }
    }

    private sealed class OutputPathLease(DownloadFileOperations owner, string path, OutputPathClaim claim) : IDisposable
    {
        private int disposed;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref disposed, 1) == 0) owner.ReleaseClaim(path, claim, acquired: true);
        }
    }

    // Output I/O remains serialized by WithCacheAsync. Retirement only changes
    // metadata under this lock; it never waits for filesystem work or deletes files.
    internal sealed class Cache
    {
        internal sealed record CachedDownload(string OutputPath, long Length, DateTime LastWriteTimeUtc);
        private readonly record struct Key(Guid WorkflowId, PeerFileIdentity Identity);
        private readonly Lock gate = new();
        private readonly ConcurrentDictionary<Key, CachedDownload> downloadedFiles = new();
        private readonly Dictionary<string, Key> identitiesByPath = new(PathComparer);
        private readonly Dictionary<Guid, HashSet<PeerFileIdentity>> identitiesByWorkflow = [];

        public int Count => downloadedFiles.Count;

        // Reuse fulfills duplicate work within one request. A later, unrelated
        // submission must not silently receive an old same-path/same-size file.
        public bool TryGetReusable(PeerFileTarget target, Guid workflowId, [NotNullWhen(true)] out CachedDownload? result)
        {
            var key = new Key(workflowId, target.Identity);
            if (!downloadedFiles.TryGetValue(key, out var cached)) { result = null; return false; }
            var file = new FileInfo(cached.OutputPath);
            if (file.Exists && file.Length == cached.Length && file.LastWriteTimeUtc == cached.LastWriteTimeUtc
                && (target.Size is null || target.Size == cached.Length))
            {
                result = cached;
                return true;
            }
            lock (gate)
                if (ReferenceEquals(downloadedFiles.GetValueOrDefault(key), cached)) Remove(key);
            result = null;
            return false;
        }

        // A null cleanup root copies from a reusable download. A transfer or organizer
        // supplies its cleanup root to move the completed payload into place.
        public (string Path, bool Matched) PlaceFile(string source, string destination, string? cleanupRoot,
            bool allowOverwrite = false, Func<string, bool>? replaceExisting = null)
        {
            bool matched = false;
            string path = Utils.ResolvePathCollision(destination, candidate =>
            {
                if (!allowOverwrite && replaceExisting is null && Directory.Exists(candidate)) return false;
                bool overwrite = allowOverwrite;
                if (!overwrite && File.Exists(candidate))
                {
                    overwrite = replaceExisting?.Invoke(candidate) == true;
                    if (!overwrite)
                    {
                        matched = PathEquals(source, candidate) || FilesMatch(source, candidate);
                        return matched;
                    }
                }

                try
                {
                    if (cleanupRoot != null)
                        Utils.MoveAndDeleteParent(source, candidate, cleanupRoot, overwrite);
                    else
                    {
                        CreateOutputDirectory(candidate);
                        Utils.CopyToDestination(source, candidate, overwrite);
                    }
                }
                catch (IOException) when (!overwrite && File.Exists(source) && File.Exists(candidate))
                {
                    matched = FilesMatch(source, candidate);
                    return matched;
                }
                InvalidatePath(candidate);
                return true;
            });
            return (path, matched);
        }

        private static bool FilesMatch(string firstPath, string secondPath)
        {
            using var first = File.OpenRead(firstPath);
            using var second = File.OpenRead(secondPath);
            if (first.Length != second.Length) return false;
            Span<byte> left = stackalloc byte[8192];
            Span<byte> right = stackalloc byte[8192];
            int read;
            while ((read = first.Read(left)) != 0)
            {
                if (second.ReadAtLeast(right[..read], read, throwOnEndOfStream: false) != read
                    || !left[..read].SequenceEqual(right[..read])) return false;
            }
            return second.ReadByte() == -1;
        }

        public void Publish(string outputPath, PeerFileTarget target, Guid workflowId)
        {
            string path = Path.GetFullPath(outputPath);
            var key = new Key(workflowId, target.Identity);
            var file = new FileInfo(path);
            var entry = file.Exists && (target.Size is null || file.Length == target.Size)
                ? new CachedDownload(path, file.Length, file.LastWriteTimeUtc) : null;
            lock (gate)
            {
                InvalidatePath(path);
                Remove(key);
                if (entry is null) return;
                downloadedFiles[key] = entry;
                identitiesByPath[path] = key;
                if (!identitiesByWorkflow.TryGetValue(workflowId, out var identities))
                    identitiesByWorkflow.Add(workflowId, identities = []);
                identities.Add(target.Identity);
            }
        }

        public void RetireWorkflow(Guid workflowId)
        {
            lock (gate)
            {
                if (!identitiesByWorkflow.TryGetValue(workflowId, out var identities)) return;
                foreach (var identity in identities.ToArray()) Remove(new(workflowId, identity));
            }
        }

        public void InvalidatePath(string outputPath)
        {
            lock (gate)
                if (identitiesByPath.TryGetValue(Path.GetFullPath(outputPath), out var key)) Remove(key);
        }

        private void Remove(Key key)
        {
            if (!downloadedFiles.TryRemove(key, out var previous)) return;
            identitiesByPath.Remove(previous.OutputPath);
            if (identitiesByWorkflow.TryGetValue(key.WorkflowId, out var identities))
            {
                identities.Remove(key.Identity);
                if (identities.Count == 0) identitiesByWorkflow.Remove(key.WorkflowId);
            }
        }
    }

    // Stream's synchronous surface is used by BufferedStream.Dispose on an I/O
    // worker. Network async reads/writes/flushes must override both overloads:
    // Stream's default array overload otherwise schedules blocking work on the pool.
    private sealed class WorkerStream(FileStream file, DownloadFileOperations owner) : Stream
    {
        public override bool CanRead => file.CanRead;
        public override bool CanSeek => file.CanSeek;
        public override bool CanWrite => file.CanWrite;
        public override long Length => file.Length;
        public override long Position { get => file.Position; set => file.Position = value; }
        public override long Seek(long offset, SeekOrigin origin) => file.Seek(offset, origin);
        public override void SetLength(long value)
        {
            try { file.SetLength(value); }
            catch (Exception e) when (value >= 0 && DownloadDestinationException.IsFileError(e))
            {
                throw new DownloadDestinationException($"Sockseek could not resize '{file.Name}'.", e);
            }
        }
        public override void Flush()
        {
            try { file.Flush(); }
            catch (Exception e) when (DownloadDestinationException.IsFileError(e)) { throw new DownloadDestinationException($"Sockseek could not flush '{file.Name}'.", e); }
        }
        public override int Read(byte[] buffer, int offset, int count) => file.Read(buffer, offset, count);
        public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));
        public override void Write(ReadOnlySpan<byte> buffer)
        {
            try { file.Write(buffer); }
            catch (Exception e) when (DownloadDestinationException.IsFileError(e)) { throw new DownloadDestinationException($"Sockseek could not write to '{file.Name}'.", e); }
        }
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
            => owner.Enqueue(() => { cancellationToken.ThrowIfCancellationRequested(); Write(buffer.Span); });
        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            => WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            => owner.ExecuteAsync(() => { cancellationToken.ThrowIfCancellationRequested(); return file.Read(buffer.Span); });
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
        public override Task FlushAsync(CancellationToken cancellationToken)
            => owner.Enqueue(() => { cancellationToken.ThrowIfCancellationRequested(); Flush(); }).AsTask();
        protected override void Dispose(bool disposing)
        {
            try { if (disposing) file.Dispose(); }
            catch (Exception e) when (DownloadDestinationException.IsFileError(e)) { throw new DownloadDestinationException($"Sockseek could not finish writing '{file.Name}'.", e); }
            base.Dispose(disposing);
        }
        public override ValueTask DisposeAsync() => owner.CloseAsync(this);
    }
}

internal sealed class DownloadPreparationException(string operation, Exception cause, string blockedPath, bool isDirectory = false)
    : DownloadDestinationException(operation, cause)
{
    internal string BlockedPath { get; } = Path.GetFullPath(blockedPath);
    internal bool IsDirectory { get; } = isDirectory;
}

internal class DownloadDestinationException(string operation, Exception cause)
    : IOException(cause is UnauthorizedAccessException
        ? $"{operation} Check that the account running Sockseek has write access to the destination."
        : $"{operation} {cause.Message}", cause)
{
    // .NET can translate EFBIG from write or truncate to ArgumentOutOfRangeException.
    internal static bool IsFileError(Exception error) => error is IOException or UnauthorizedAccessException or ArgumentOutOfRangeException;
}
