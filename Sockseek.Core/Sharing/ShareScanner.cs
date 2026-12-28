using System.Collections.Concurrent;
using System.Runtime.ExceptionServices;
using System.Threading.Channels;
using Sockseek.Core.Settings;
using Sockseek.Core.Services;

namespace Sockseek.Core.Sharing;

public sealed record ShareScanError(string Code, string RelativePath, string Message);

public sealed record ShareScanProgress(
    long DirectoriesDiscovered,
    long FilesDiscovered,
    long BytesDiscovered,
    int ErrorCount);

public sealed record ShareScanResult(
    ShareCatalogMetadata ProvisionalMetadata,
    long DirectoriesVisited,
    long FilesIndexed,
    long BytesIndexed,
    long FilesFiltered,
    long DirectoriesExcluded,
    long EntriesSkipped,
    long MetadataFailures,
    long IoFailures,
    TimeSpan Elapsed,
    IReadOnlyList<ShareScanError> Errors,
    TimeSpan DatabaseFinalizationElapsed = default,
    TimeSpan BrowseArtifactBuildElapsed = default,
    TimeSpan ValidationElapsed = default,
    TimeSpan PublicationElapsed = default,
    TimeSpan TotalElapsed = default);

/// <summary>
/// Builds protocol-neutral catalog rows through a bounded discovery/metadata
/// pipeline. Publication and browse-artifact construction remain separate.
/// </summary>
public sealed class ShareScanner
{
    public const string RootUnavailable = "root-unavailable";
    private const string EmptyRoot = "The configured root is empty.";
    private const int MaximumErrorSamples = 100;
    private static readonly int MetadataWorkerCount =
        Math.Clamp(Environment.ProcessorCount, 1, 16);

    public async ValueTask<ShareScanResult> ScanAsync(
        SharingSettings settings,
        IShareCatalogGenerationWriter writer,
        Guid generationId,
        string settingsHash,
        CancellationToken cancellationToken = default,
        Action<ShareScanProgress>? progress = null,
        IShareCatalogReader? previous = null)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(writer);
        ArgumentException.ThrowIfNullOrWhiteSpace(settingsHash);
        var started = System.Diagnostics.Stopwatch.StartNew();
        var scope = new ShareScope(settings);
        int capacity = Math.Clamp(MetadataWorkerCount * 8, 32, 256);
        var candidates = Channel.CreateBounded<FileCandidate>(
            new BoundedChannelOptions(capacity)
            {
                FullMode = BoundedChannelFullMode.Wait,
                SingleWriter = true,
                SingleReader = MetadataWorkerCount == 1,
            });
        var records = Channel.CreateBounded<CatalogRecord>(
            new BoundedChannelOptions(capacity)
            {
                FullMode = BoundedChannelFullMode.Wait,
                SingleReader = true,
            });
        var counters = new ScanCounters();
        var errors = new ConcurrentQueue<ShareScanError>();
        var progressReporter = new ScanProgressReporter(counters, errors, progress);
        using var pipelineStop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        CancellationToken pipelineToken = pipelineStop.Token;

        Task writerTask = WriteRecordsAsync(
            writer,
            records.Reader,
            counters,
            errors,
            progressReporter,
            pipelineToken);
        Task[] workers = Enumerable.Range(0, MetadataWorkerCount)
            .Select(_ => ReadMetadataAsync(
                candidates.Reader,
                records.Writer,
                counters,
                errors,
                progressReporter,
                pipelineToken))
            .ToArray();
        Task allWorkers = Task.WhenAll(workers);
        Task writerFailureMonitor = CancelPipelineOnFailureAsync(writerTask, pipelineStop);
        Task workerFailureMonitor = CancelPipelineOnFailureAsync(allWorkers, pipelineStop);

        var scannedRoots = new List<ShareRootSettings>();
        Exception? discoveryFailure = null;
        try
        {
            await DiscoverAsync(
                settings,
                scope,
                previous,
                scannedRoots,
                candidates.Writer,
                records.Writer,
                counters,
                errors,
                progressReporter,
                pipelineToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            discoveryFailure = ex;
        }
        finally
        {
            candidates.Writer.TryComplete(discoveryFailure);
        }

        Exception? workerFailure = null;
        try
        {
            await allWorkers.ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            workerFailure = ex;
        }
        finally
        {
            records.Writer.TryComplete(discoveryFailure ?? workerFailure);
        }
        Exception? writerFailure = null;
        try
        {
            await writerTask.ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            writerFailure = ex;
        }
        await Task.WhenAll(writerFailureMonitor, workerFailureMonitor).ConfigureAwait(false);

        Exception? failure = FirstPipelineFailure(writerFailure, workerFailure, discoveryFailure);
        if (failure is not null)
            ExceptionDispatchInfo.Capture(failure).Throw();
        cancellationToken.ThrowIfCancellationRequested();
        // A folder lost while it was being scanned left an unknown part of its
        // files out. The last catalog is better than that: fail and keep it.
        if (previous is not null && scannedRoots.Any(root => ProbeRoot(root.LocalPath) is not null))
            throw new IOException("A shared folder became unavailable during the scan.");
        progressReporter.Report(force: true);

        started.Stop();
        var metadata = new ShareCatalogMetadata(
            generationId,
            DateTimeOffset.UtcNow,
            settingsHash,
            counters.DirectoriesVisited,
            counters.FilesIndexed,
            counters.BytesIndexed,
            ShareBrowseStatus.UnavailableOversize,
            null,
            null,
            null);
        return new ShareScanResult(
            metadata,
            counters.DirectoriesVisited,
            counters.FilesIndexed,
            counters.BytesIndexed,
            counters.FilesFiltered,
            counters.DirectoriesExcluded,
            counters.EntriesSkipped,
            counters.MetadataFailures,
            counters.IoFailures,
            started.Elapsed,
            errors.ToArray());
    }

    private static async Task CancelPipelineOnFailureAsync(
        Task stage,
        CancellationTokenSource pipelineStop)
    {
        try
        {
            await stage.ConfigureAwait(false);
        }
        catch
        {
            pipelineStop.Cancel();
        }
    }

    private static Exception? FirstPipelineFailure(params Exception?[] failures)
        => failures.FirstOrDefault(failure => failure is not null and not OperationCanceledException)
           ?? failures.FirstOrDefault(failure => failure is not null);

    private static async Task DiscoverAsync(
        SharingSettings settings,
        ShareScope scope,
        IShareCatalogReader? previous,
        List<ShareRootSettings> scannedRoots,
        ChannelWriter<FileCandidate> candidates,
        ChannelWriter<CatalogRecord> records,
        ScanCounters counters,
        ConcurrentQueue<ShareScanError> errors,
        ScanProgressReporter progress,
        CancellationToken cancellationToken)
    {
        long rootId = 0;
        long directoryId = 0;
        foreach (var configured in settings.Roots)
        {
            cancellationToken.ThrowIfCancellationRequested();
            string? rootError = ProbeRoot(configured.LocalPath);
            if (rootError != null && previous is not null)
            {
                long carriedRootId = rootId + 1;
                (bool carried, directoryId) = await CarryOverRootAsync(
                    previous, scope, configured, carriedRootId, directoryId,
                    records, counters, progress, cancellationToken).ConfigureAwait(false);
                if (carried)
                {
                    rootId = carriedRootId;
                    Interlocked.Increment(ref counters.IoFailures);
                    Record(errors, RootUnavailable, configured.EffectiveAlias,
                        $"{rootError} Its files from the last scan are kept.");
                    continue;
                }
            }
            if (rootError != null && rootError != EmptyRoot)
            {
                Interlocked.Increment(ref counters.IoFailures);
                Interlocked.Increment(ref counters.EntriesSkipped);
                Record(errors, RootUnavailable, configured.EffectiveAlias, rootError);
                progress.Report();
                continue;
            }

            if (rootError is null)
                scannedRoots.Add(configured);
            var root = new ShareCatalogRoot(
                ++rootId,
                configured.EffectiveAlias,
                configured.LocalPath,
                RemotePathKey.CreateAlias(configured.EffectiveAlias));
            await records.WriteAsync(
                new RootRecord(root),
                cancellationToken).ConfigureAwait(false);

            var stack = new Stack<DirectoryFrame>();
            try
            {
                var rootDirectory = new ShareCatalogDirectory(
                    ++directoryId,
                    root.RootId,
                    "",
                    configured.EffectiveAlias,
                    RemotePathKey.Create(configured.EffectiveAlias));
                await records.WriteAsync(
                    new DirectoryRecord(rootDirectory),
                    cancellationToken).ConfigureAwait(false);
                Interlocked.Increment(ref counters.DirectoriesVisited);
                progress.Report();
                stack.Push(OpenDirectory(
                    configured.LocalPath,
                    "",
                    rootDirectory,
                    await PreviousFilesAsync(previous, rootDirectory, cancellationToken).ConfigureAwait(false)));

                while (stack.TryPeek(out DirectoryFrame? frame))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    bool hasEntry;
                    try
                    {
                        hasEntry = frame.Entries.MoveNext();
                    }
                    catch (Exception ex) when (IsExpectedIo(ex))
                    {
                        stack.Pop();
                        frame.Dispose();
                        if (frame.RelativePath.Length == 0)
                        {
                            Interlocked.Increment(ref counters.IoFailures);
                            Interlocked.Increment(ref counters.EntriesSkipped);
                            Record(
                                errors,
                                RootUnavailable,
                                configured.EffectiveAlias,
                                $"Configured root could not be enumerated ({ex.GetType().Name}).");
                        }
                        else
                        {
                            RecordIo(counters, errors, frame.RelativePath, ex);
                        }
                        continue;
                    }
                    if (!hasEntry)
                    {
                        stack.Pop();
                        frame.Dispose();
                        continue;
                    }

                    string entry = frame.Entries.Current;
                    string entryRelative =
                        Path.GetRelativePath(configured.LocalPath, entry);
                    FileAttributes attributes;
                    try
                    {
                        attributes = File.GetAttributes(entry);
                    }
                    catch (Exception ex) when (IsExpectedIo(ex))
                    {
                        RecordIo(counters, errors, entryRelative, ex);
                        continue;
                    }

                    bool isDirectory = (attributes & FileAttributes.Directory) != 0;
                    if (ShouldSkip(entry, attributes, isDirectory))
                    {
                        Interlocked.Increment(ref counters.EntriesSkipped);
                        continue;
                    }

                    string entryRemote = ShareScope.CombineRemote(
                        configured.EffectiveAlias,
                        entryRelative);
                    if (isDirectory)
                    {
                        if (scope.IsExcludedDirectory(entry))
                        {
                            Interlocked.Increment(ref counters.DirectoriesExcluded);
                            continue;
                        }
                        if (scope.IsFiltered(entryRemote))
                        {
                            Interlocked.Increment(ref counters.DirectoriesExcluded);
                            continue;
                        }
                        if (!TryCreateRemotePathKey(
                                entryRemote,
                                entryRelative,
                                counters,
                                errors,
                                out RemotePathKey entryRemoteKey))
                        {
                            continue;
                        }

                        var child = new ShareCatalogDirectory(
                            ++directoryId,
                            root.RootId,
                            entryRelative,
                            entryRemote,
                            entryRemoteKey);
                        DirectoryFrame childFrame;
                        try
                        {
                            childFrame = OpenDirectory(entry, entryRelative, child,
                                await PreviousFilesAsync(previous, child, cancellationToken).ConfigureAwait(false));
                        }
                        catch (Exception ex) when (IsExpectedIo(ex))
                        {
                            RecordIo(counters, errors, entryRelative, ex);
                            continue;
                        }
                        await records.WriteAsync(
                            new DirectoryRecord(child),
                            cancellationToken).ConfigureAwait(false);
                        Interlocked.Increment(ref counters.DirectoriesVisited);
                        progress.Report();
                        stack.Push(childFrame);
                        continue;
                    }

                    if (scope.IsFiltered(entryRemote))
                    {
                        Interlocked.Increment(ref counters.FilesFiltered);
                        continue;
                    }
                    if (!TryCreateRemotePathKey(
                            entryRemote,
                            entryRelative,
                            counters,
                            errors,
                            out RemotePathKey fileRemoteKey))
                    {
                        continue;
                    }
                    await candidates.WriteAsync(
                        new FileCandidate(
                            root,
                            frame.Directory,
                            entryRelative,
                            entryRemote,
                            fileRemoteKey,
                            frame.Previous?.GetValueOrDefault(entryRelative)),
                        cancellationToken).ConfigureAwait(false);
                }
            }
            finally
            {
                while (stack.TryPop(out DirectoryFrame? frame))
                    frame.Dispose();
            }
        }
    }

    /// <summary>Why a shared folder cannot be scanned, or null. An empty one may be an unmounted drive.</summary>
    internal static string? ProbeRoot(string path)
    {
        try
        {
            if ((File.GetAttributes(path) & FileAttributes.Directory) == 0)
                return "The configured root is not a directory.";
            return Directory.EnumerateFileSystemEntries(path).Any() ? null : EmptyRoot;
        }
        catch (Exception ex) when (IsExpectedIo(ex))
        {
            return $"Configured root could not be read ({ex.GetType().Name}).";
        }
    }

    /// <summary>
    /// Copies an unavailable folder's entries from the last catalog, less what
    /// the settings no longer share. Writes nothing when it had no files.
    /// </summary>
    private static async Task<(bool Carried, long DirectoryId)> CarryOverRootAsync(
        IShareCatalogReader previous,
        ShareScope scope,
        ShareRootSettings configured,
        long rootId,
        long directoryId,
        ChannelWriter<CatalogRecord> records,
        ScanCounters counters,
        ScanProgressReporter progress,
        CancellationToken cancellationToken)
    {
        string alias = configured.EffectiveAlias;
        // Directories wait for the first file, which proves there is something
        // to keep and that the alias still names the same local folder.
        var waiting = new List<CatalogRecord>
        {
            new RootRecord(new ShareCatalogRoot(rootId, alias, configured.LocalPath, RemotePathKey.CreateAlias(alias))),
        };
        bool carried = false;
        bool covered = false;
        await foreach (ShareCatalogBrowseRow row in previous.EnumerateBrowseRowsAsync(cancellationToken).ConfigureAwait(false))
        {
            if (row is ShareCatalogBrowseDirectoryRow { Directory: var directory })
            {
                covered = (directory.RemotePath == alias
                        || directory.RemotePath.StartsWith(alias + "\\", StringComparison.Ordinal))
                    && scope.CoversDirectory(configured.LocalPath, alias, directory.RelativePath);
                if (!covered)
                    continue;
                var record = new DirectoryRecord(directory with { DirectoryId = ++directoryId, RootId = rootId });
                if (carried)
                    await WriteDirectoryAsync(record).ConfigureAwait(false);
                else
                    waiting.Add(record);
            }
            else if (covered && row is ShareCatalogBrowseFileRow { File: var file } && !scope.IsFiltered(file.RemotePath))
            {
                if (!carried)
                {
                    var resolved = await previous.ResolveFileAsync(file.ComparisonPath, cancellationToken).ConfigureAwait(false);
                    if (resolved is null || !ShareScope.LocalPathComparer.Equals(resolved.Root.LocalPath, configured.LocalPath))
                        return (false, directoryId);
                    carried = true;
                    foreach (CatalogRecord record in waiting)
                        await WriteDirectoryAsync(record).ConfigureAwait(false);
                    waiting.Clear();
                }
                await records.WriteAsync(
                    new FileRecord(file with
                    {
                        FileId = Interlocked.Increment(ref counters.NextFileId),
                        RootId = rootId,
                        DirectoryId = directoryId,
                    }),
                    cancellationToken).ConfigureAwait(false);
                Interlocked.Increment(ref counters.FilesIndexed);
                Interlocked.Add(ref counters.BytesIndexed, file.SizeBytes);
                progress.Report();
            }
        }
        return (carried, directoryId);

        async ValueTask WriteDirectoryAsync(CatalogRecord record)
        {
            await records.WriteAsync(record, cancellationToken).ConfigureAwait(false);
            if (record is DirectoryRecord)
                Interlocked.Increment(ref counters.DirectoriesVisited);
        }
    }

    private static DirectoryFrame OpenDirectory(
        string path,
        string relativePath,
        ShareCatalogDirectory directory,
        Dictionary<string, ShareCatalogFile>? previous)
        => new(
            relativePath,
            directory,
            Directory.EnumerateFileSystemEntries(path).GetEnumerator(),
            previous);

    // The last scan's files of one directory, in one query, so that an
    // unchanged file keeps its audio attributes without being read again.
    private static async ValueTask<Dictionary<string, ShareCatalogFile>?> PreviousFilesAsync(
        IShareCatalogReader? previous,
        ShareCatalogDirectory directory,
        CancellationToken cancellationToken)
    {
        if (previous is null)
            return null;
        try
        {
            if (await previous.GetDirectoryAsync(directory.ComparisonPath, cancellationToken).ConfigureAwait(false)
                is not { Files.Count: > 0 } known)
                return null;
            var files = new Dictionary<string, ShareCatalogFile>(known.Files.Count, StringComparer.Ordinal);
            foreach (ShareCatalogFile file in known.Files)
                files[file.RelativePath] = file;
            return files;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // An unreadable earlier catalog only costs reading these files again.
            return null;
        }
    }

    private static async Task ReadMetadataAsync(
        ChannelReader<FileCandidate> candidates,
        ChannelWriter<CatalogRecord> records,
        ScanCounters counters,
        ConcurrentQueue<ShareScanError> errors,
        ScanProgressReporter progress,
        CancellationToken cancellationToken)
    {
        await foreach (var candidate in candidates.ReadAllAsync(cancellationToken))
        {
            try
            {
                long fileId = Interlocked.Increment(ref counters.NextFileId);
                ShareCatalogFile file = IsUnchanged(candidate)
                    ? candidate.Previous! with
                    {
                        FileId = fileId,
                        RootId = candidate.Root.RootId,
                        DirectoryId = candidate.Directory.DirectoryId,
                    }
                    : await ReadFileAsync(candidate, fileId, counters, errors).ConfigureAwait(false);
                await records.WriteAsync(
                    new FileRecord(file),
                    cancellationToken).ConfigureAwait(false);
                Interlocked.Increment(ref counters.FilesIndexed);
                Interlocked.Add(ref counters.BytesIndexed, file.SizeBytes);
                progress.Report();
            }
            catch (Exception ex) when (IsExpectedIo(ex))
            {
                RecordIo(counters, errors, candidate.RelativePath, ex);
            }
        }
    }

    // Compares without opening the file, which costs a round trip on a network
    // share. Music without attributes is read again: that may have failed.
    private static bool IsUnchanged(FileCandidate candidate)
    {
        if (candidate.Previous is not { } known
            || known.Attributes.Count == 0 && Utils.IsMusicFile(candidate.RelativePath))
            return false;
        var info = new FileInfo(Path.Combine(candidate.Root.LocalPath, candidate.RelativePath));
        return info.Exists
            && info.Length == known.SizeBytes
            && info.LastWriteTimeUtc == known.ModifiedAtUtc.UtcDateTime;
    }

    private static async ValueTask<ShareCatalogFile> ReadFileAsync(
        FileCandidate candidate,
        long fileId,
        ScanCounters counters,
        ConcurrentQueue<ShareScanError> errors)
    {
        await using var opened = SafeSharedFileOpener.Open(
            candidate.Root.LocalPath,
            candidate.RelativePath);
        IReadOnlyList<ShareFileAttribute> attributes = [];
        if (Utils.IsMusicFile(candidate.RelativePath))
        {
            try
            {
                attributes = ShareAudioMetadata.Read(
                    candidate.RelativePath,
                    opened.Stream);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Interlocked.Increment(ref counters.MetadataFailures);
                Record(
                    errors,
                    "metadata",
                    candidate.RelativePath,
                    $"Metadata could not be read ({ex.GetType().Name}).");
            }
        }

        return new ShareCatalogFile(
            fileId,
            candidate.Root.RootId,
            candidate.Directory.DirectoryId,
            candidate.RelativePath,
            candidate.RemotePath,
            candidate.RemotePathKey,
            opened.Fingerprint.SizeBytes,
            opened.Fingerprint.LastWriteTimeUtc,
            1,
            Path.GetExtension(candidate.RelativePath).TrimStart('.').ToLowerInvariant(),
            attributes);
    }

    private static async Task WriteRecordsAsync(
        IShareCatalogGenerationWriter writer,
        ChannelReader<CatalogRecord> records,
        ScanCounters counters,
        ConcurrentQueue<ShareScanError> errors,
        ScanProgressReporter progress,
        CancellationToken cancellationToken)
    {
        await foreach (var record in records.ReadAllAsync(cancellationToken))
        {
            try
            {
                switch (record)
                {
                    case RootRecord root:
                        await writer.AddRootAsync(root.Value, cancellationToken).ConfigureAwait(false);
                        break;
                    case DirectoryRecord directory:
                        await writer.AddDirectoryAsync(
                            directory.Value,
                            cancellationToken).ConfigureAwait(false);
                        break;
                    case FileRecord file:
                        await writer.AddFileAsync(file.Value, cancellationToken).ConfigureAwait(false);
                        break;
                }
            }
            catch (ShareCatalogEntryCollisionException ex)
            {
                Interlocked.Increment(ref counters.EntriesSkipped);
                switch (record)
                {
                    case DirectoryRecord:
                        Interlocked.Decrement(ref counters.DirectoriesVisited);
                        break;
                    case FileRecord file:
                        Interlocked.Decrement(ref counters.FilesIndexed);
                        Interlocked.Add(ref counters.BytesIndexed, -file.Value.SizeBytes);
                        break;
                }
                string path = record switch
                {
                    RootRecord root => root.Value.Alias,
                    DirectoryRecord directory => directory.Value.RelativePath,
                    FileRecord file => file.Value.RelativePath,
                    _ => "",
                };
                Record(
                    errors,
                    "remote-path-collision",
                    path,
                    $"Entry was skipped because its remote identity collides ({ex.GetType().Name}).");
                progress.Report();
            }
        }
    }

    /// <summary>Thumbnails, deleted files and snapshots that a NAS keeps inside its shared folders.</summary>
    private static readonly string[] NasSystemDirectories = ["@eaDir", "#recycle", "#snapshot"];

    private static bool ShouldSkip(
        string path,
        FileAttributes attributes,
        bool isDirectory)
    {
        if ((attributes & (FileAttributes.Hidden
                           | FileAttributes.System
                           | FileAttributes.ReparsePoint)) != 0)
            return true;
        string name = Path.GetFileName(path);
        if (name.StartsWith('.'))
            return true;
        return isDirectory
            ? name.Equals(OutputStaging.DirectoryName, StringComparison.OrdinalIgnoreCase)
                || NasSystemDirectories.Contains(name, StringComparer.OrdinalIgnoreCase)
            : name.EndsWith(OutputStaging.IncompleteExtension, StringComparison.OrdinalIgnoreCase);
    }

    private static bool TryCreateRemotePathKey(
        string remotePath,
        string relativePath,
        ScanCounters counters,
        ConcurrentQueue<ShareScanError> errors,
        out RemotePathKey key)
    {
        try
        {
            key = RemotePathKey.Create(remotePath);
            return true;
        }
        catch (ArgumentException)
        {
            Interlocked.Increment(ref counters.EntriesSkipped);
            Record(
                errors,
                "unsupported-path",
                relativePath,
                "Entry remote path is invalid or exceeds the protocol request bound.");
            key = null!;
            return false;
        }
    }

    private static bool IsExpectedIo(Exception ex)
        => ex is IOException
            or UnauthorizedAccessException
            or SharedFileOpenException
            or NotSupportedException;

    private static void RecordIo(
        ScanCounters counters,
        ConcurrentQueue<ShareScanError> errors,
        string relative,
        Exception ex)
    {
        Interlocked.Increment(ref counters.IoFailures);
        Record(
            errors,
            "io",
            relative,
            $"Entry could not be read ({ex.GetType().Name}).");
    }

    private static void Record(
        ConcurrentQueue<ShareScanError> errors,
        string code,
        string relative,
        string message)
    {
        // Unavailable folders are few, and the sharing status depends on them.
        if (errors.Count >= MaximumErrorSamples && code != RootUnavailable)
            return;
        const int maximumRelativeCharacters = 512;
        string display = ShareScope.ToRemoteSeparators(relative);
        if (display.Length > maximumRelativeCharacters)
            display = $"{display[..(maximumRelativeCharacters - 1)]}…";
        errors.Enqueue(new ShareScanError(code, display, message));
    }

    private sealed record FileCandidate(
        ShareCatalogRoot Root,
        ShareCatalogDirectory Directory,
        string RelativePath,
        string RemotePath,
        RemotePathKey RemotePathKey,
        ShareCatalogFile? Previous);

    private sealed class DirectoryFrame(
        string relativePath,
        ShareCatalogDirectory directory,
        IEnumerator<string> entries,
        Dictionary<string, ShareCatalogFile>? previous) : IDisposable
    {
        public Dictionary<string, ShareCatalogFile>? Previous { get; } = previous;
        public string RelativePath { get; } = relativePath;
        public ShareCatalogDirectory Directory { get; } = directory;
        public IEnumerator<string> Entries { get; } = entries;
        public void Dispose() => Entries.Dispose();
    }

    private abstract record CatalogRecord;
    private sealed record RootRecord(ShareCatalogRoot Value) : CatalogRecord;
    private sealed record DirectoryRecord(ShareCatalogDirectory Value) : CatalogRecord;
    private sealed record FileRecord(ShareCatalogFile Value) : CatalogRecord;

    private sealed class ScanCounters
    {
        public long NextFileId;
        public long DirectoriesVisited;
        public long FilesIndexed;
        public long BytesIndexed;
        public long FilesFiltered;
        public long DirectoriesExcluded;
        public long EntriesSkipped;
        public long MetadataFailures;
        public long IoFailures;
    }

    private sealed class ScanProgressReporter(
        ScanCounters counters,
        ConcurrentQueue<ShareScanError> errors,
        Action<ShareScanProgress>? callback)
    {
        private static readonly long MinimumIntervalTicks =
            (long)(System.Diagnostics.Stopwatch.Frequency * 0.25);
        private long lastReportedTicks;

        public void Report(bool force = false)
        {
            if (callback is null)
                return;
            long now = System.Diagnostics.Stopwatch.GetTimestamp();
            long previous = Volatile.Read(ref lastReportedTicks);
            if (!force && now - previous < MinimumIntervalTicks)
                return;
            if (!force
                && Interlocked.CompareExchange(ref lastReportedTicks, now, previous) != previous)
            {
                return;
            }
            if (force)
                Volatile.Write(ref lastReportedTicks, now);

            callback(new ShareScanProgress(
                Interlocked.Read(ref counters.DirectoriesVisited),
                Interlocked.Read(ref counters.FilesIndexed),
                Interlocked.Read(ref counters.BytesIndexed),
                errors.Count));
        }
    }

}
