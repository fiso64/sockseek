using System.Collections.Concurrent;
using System.Net;
using Soulseek;
using Sockseek.Core.Models;
using Sockseek.Core.PeerBrowsing;
using Microsoft.Extensions.Logging.Abstractions;
using Sockseek.Core.Diagnostics;
using Sockseek.Core.Sharing;


namespace Sockseek.Core.Services
{
    public class LocalFilesSoulseekClient : UnsupportedSoulseekClient, IPeerDirectorySource
    {
        public override IReadOnlyCollection<Transfer> Downloads => throw new NotImplementedException();

        // Soulseek.NET hard-codes the real client's major version; this local fake
        // mirrors v10's value only to satisfy ISoulseekClient.
        public override int MajorVersion => 170;

        public override int MinorVersion => SockseekSoulseekClientIdentity.MinorVersion;

        private SoulseekClientStates state = SoulseekClientStates.Connected | SoulseekClientStates.LoggedIn;
        public override SoulseekClientStates State => state;
        public override event EventHandler<SoulseekClientStateChangedEventArgs>? StateChanged;

        public override SoulseekClientOptions Options { get; } = new(enableListener: false);

        // Local-file execution has no Soulseek server or listener.
        public override string Address => null!;
        public override IPAddress IPAddress => null!;
        public override IPEndPoint IPEndPoint => null!;
        public override int? Port => null;

        private List<Soulseek.SearchResponse> index;
        private readonly bool slowMode;
        private readonly int searchDelayMs;
        private readonly HashSet<string> failingUsers;
        private readonly Dictionary<string, string> localFilePaths;
        private int remainingFailedDownloads;

        public int SearchesCancelledMidDelay { get; private set; }

        public LocalFilesSoulseekClient(
            List<Soulseek.SearchResponse> index,
            bool slowMode = false,
            int searchDelayMs = 0,
            IEnumerable<string>? failingUsers = null,
            Dictionary<string, string>? localFilePaths = null,
            int failDownloads = 0)
        {
            this.index          = index;
            this.slowMode       = slowMode;
            this.searchDelayMs  = searchDelayMs;
            this.failingUsers   = new HashSet<string>(failingUsers ?? Enumerable.Empty<string>(), StringComparer.Ordinal);
            this.localFilePaths = localFilePaths ?? new Dictionary<string, string>(StringComparer.Ordinal);
            this.remainingFailedDownloads = Math.Max(0, failDownloads);
        }

        public static LocalFilesSoulseekClient FromLocalPaths(bool useTags, bool slowMode, int failDownloads, params string[] localPaths)
            => FromLocalPaths(
                useTags,
                slowMode,
                failDownloads,
                NullLogger.Instance,
                localPaths);

        public static LocalFilesSoulseekClient FromLocalPaths(
            bool useTags,
            bool slowMode,
            int failDownloads,
            ILogger logger,
            params string[] localPaths)
        {
            SoulseekLogMessages.LocalIndexStarting(logger, useTags);
            var warningGate = new RepeatedWarningGate();

            var files = localPaths.SelectMany(EnumerateLocalFiles).ToList();
            var localFilePaths = new Dictionary<string, string>(StringComparer.Ordinal);

            var fileList = files
                .Select((entry, i) =>
                {
                    var path = entry.LocalPath;
                    var remoteFilename = ToSoulseekPath(entry.RemoteFilename);
                    localFilePaths[remoteFilename] = Path.GetFullPath(path);

                    var attributes = new List<Soulseek.FileAttribute>();

                    if (Utils.IsMusicFile(path))
                    {
                        if (useTags)
                        {
                            try
                            {
                                using var stream = System.IO.File.OpenRead(path);
                                attributes.AddRange(ShareAudioMetadata.Read(path, stream)
                                    .Select(attribute => new Soulseek.FileAttribute((FileAttributeType)attribute.Type, attribute.Value)));
                            }
                            catch (Exception ex)
                            {
                                if (warningGate.TryAcquire(out long suppressedCount))
                                    SoulseekLogMessages.LocalMetadataFailed(
                                        logger,
                                        ex.GetType().Name,
                                        suppressedCount);
                            }
                        }
                        else
                        {
                            // Generate deterministic length from filename
                            var filename = Path.GetFileName(path);
                            int hash = 0;
                            foreach (char c in filename) hash = (hash * 31) + c;
                            var length = Math.Abs(hash % 1000) + 1; // 1-1000 seconds
                            attributes.Add(new Soulseek.FileAttribute(FileAttributeType.Length, length));
                        }
                    }

                    return new Soulseek.File(
                        i + 1,
                        remoteFilename,
                        new FileInfo(path).Length,
                        Path.GetExtension(path),
                        attributeList: attributes
                    );
                })
                .ToList();

            var index = new List<SearchResponse>() {
                new SearchResponse(
                    username: "local",
                    token: 1,
                    hasFreeUploadSlot: true,
                    uploadSpeed: 100,
                    queueLength: 0,
                    fileList: fileList
                )
            };

            SoulseekLogMessages.LocalIndexCompleted(logger, fileList.Count);
            return new LocalFilesSoulseekClient(index, slowMode, localFilePaths: localFilePaths, failDownloads: failDownloads);
        }

        public static LocalFilesSoulseekClient FromLocalPaths(bool useTags, bool slowMode, params string[] localPaths)
            => FromLocalPaths(useTags, slowMode, 0, localPaths);


        public override Task ConnectAsync(string username, string password, CancellationToken? cancellationToken = null)
        {
            return ConnectAsync("", 0, username, password, cancellationToken);
        }

        public override Task ConnectAsync(string address, int port, string username, string password, CancellationToken? cancellationToken = null)
        {
            ChangeState(SoulseekClientStates.Connected | SoulseekClientStates.LoggedIn);
            return Task.CompletedTask;
        }

        public override void Disconnect(string? message = null, Exception? exception = null)
            => ChangeState(SoulseekClientStates.Disconnected, message, exception);

        private void ChangeState(SoulseekClientStates next, string? message = null, Exception? exception = null)
        {
            SoulseekClientStates previous = state;
            state = next;
            StateChanged?.Invoke(this, new SoulseekClientStateChangedEventArgs(previous, next, message, exception));
        }

        public override Task SetSharedCountsAsync(int directories, int files, CancellationToken? cancellationToken = null)
        {
            return Task.CompletedTask;
        }

        public override async Task<BrowseResponse> BrowseAsync(string username, BrowseOptions? options = null, CancellationToken? cancellationToken = null)
        {
            var user = index.FirstOrDefault(x => x.Username == username);

            if (user == null)
            {
                throw new UserNotFoundException($"User {username} not found");
            }

            var ct = cancellationToken.GetValueOrDefault(CancellationToken.None);
            if (slowMode)
                await Task.Delay(Random.Shared.Next(1000, 3001), ct);

            var directories = user.Files
                .GroupBy(x => Utils.GetDirectoryNameSlsk(x.Filename))
                .Select(g => new Soulseek.Directory(
                    g.Key.Replace('/', '\\'), // Soulseek ALWAYS returns paths with separator \, regardless of OS.
                    g.Select(f => new Soulseek.File(
                        f.Code,
                        f.Filename.Replace('/', '\\'),
                        f.Size,
                        f.Extension,
                        f.Attributes
                    )).ToList()
                ));

            return new BrowseResponse(directories);
        }

        public async Task<PeerDirectorySnapshot> RetrieveDirectoryAsync(
            PeerDirectoryIdentity directory,
            CancellationToken cancellationToken = default)
        {
            var response = await BrowseAsync(
                directory.Username,
                cancellationToken: cancellationToken).ConfigureAwait(false);
            return PeerDirectorySnapshotFactory.FromBrowseResponse(directory, response);
        }

        public override Task<(Search Search, IReadOnlyCollection<SearchResponse> Responses)> SearchAsync(SearchQuery query, SearchScope? scope = null, int? token = null, SearchOptions? options = null, CancellationToken? cancellationToken = null)
        {
            return SearchAsyncInternal(query, null, scope, token, options, cancellationToken);
        }

        public override async Task<Search> SearchAsync(SearchQuery query, Action<SearchResponse> responseHandler, SearchScope? scope = null, int? token = null, SearchOptions? options = null, CancellationToken? cancellationToken = null)
        {
            var result = await SearchAsyncInternal(
                query,
                responseHandler,
                scope,
                token,
                options,
                cancellationToken).ConfigureAwait(false);
            return result.Search;
        }

        private async Task<(Search Search, IReadOnlyCollection<SearchResponse> Responses)> SearchAsyncInternal(SearchQuery query, Action<SearchResponse>? responseHandler, SearchScope? scope = null, int? token = null, SearchOptions? options = null, CancellationToken? cancellationToken = null)
        {
            options ??= new SearchOptions();
            var searchToken = token ?? Random.Shared.Next();
            var responses = new List<SearchResponse>();
            var totalFileCount = 0;
            var totalLockedFileCount = 0;
            var ct = cancellationToken ?? CancellationToken.None;
            bool firstResponse = true;

            foreach (var user in index)
            {
                ct.ThrowIfCancellationRequested();

                var matchingFiles = new List<Soulseek.File>();

                foreach (var file in user.Files)
                {
                    bool matches = query.Terms.All(term => file.Filename.Contains(term.TrimStart('*'), StringComparison.OrdinalIgnoreCase))
                        && !query.Exclusions.Any(term => file.Filename.Contains(term, StringComparison.OrdinalIgnoreCase));

                    if (matches && (options.FileFilter?.Invoke(file) ?? true))
                    {
                        matchingFiles.Add(file);
                    }
                }

                if (matchingFiles.Count > 0)
                {
                    var response = new SearchResponse(
                        username: user.Username,
                        token: searchToken,
                        hasFreeUploadSlot: user.HasFreeUploadSlot,
                        uploadSpeed: user.UploadSpeed,
                        queueLength: user.QueueLength,
                        fileList: matchingFiles
                    );

                    if (!options.FilterResponses ||
                        (matchingFiles.Count >= options.MinimumResponseFileCount &&
                        response.QueueLength <= options.MaximumPeerQueueLength &&
                        response.UploadSpeed >= options.MinimumPeerUploadSpeed &&
                        (options.ResponseFilter?.Invoke(response) ?? true)))
                    {
                        responses.Add(response);
                        totalFileCount += response.FileCount;
                        totalLockedFileCount += response.LockedFileCount;
                        options.ResponseReceived?.Invoke((null, response));
                        responseHandler?.Invoke(response);

                        // After firing the first response, simulate the search still running.
                        // This lets fast-search tests race the provisional download against the delay.
                        if (firstResponse && searchDelayMs > 0)
                        {
                            firstResponse = false;
                            try { await Task.Delay(searchDelayMs, ct); }
                            catch (OperationCanceledException)
                            {
                                SearchesCancelledMidDelay++;
                                break;
                            }
                        }
                    }

                    if (responses.Count >= options.ResponseLimit)
                        break;
                }
            }

            var search = new Search(
                query: query,
                token: searchToken,
                state: SearchStates.Completed,
                responseCount: responses.Count,
                fileCount: totalFileCount,
                lockedFileCount: totalLockedFileCount,
                scope: new SearchScope(SearchScopeType.Network)
            );

            return (search, (IReadOnlyCollection<SearchResponse>)responses);
        }

        // One semaphore per username — each peer allows only one concurrent download,
        // but files from different peers can transfer in parallel (matching real Soulseek behaviour).
        private readonly ConcurrentDictionary<string, SemaphoreSlim> _userSemaphores = new();

        SemaphoreSlim GetUserSemaphore(string username) =>
            _userSemaphores.GetOrAdd(username, _ => new SemaphoreSlim(1, 1));

        public override async Task<Transfer> DownloadAsync(string username, string remoteFilename, string localFilename, long? size = null, long startOffset = 0, int? token = null, TransferOptions? options = null, CancellationToken? cancellationToken = null)
        {
            async Task<Stream> StreamFactory()
            {
                var directory = Path.GetDirectoryName(localFilename);
                if (!string.IsNullOrEmpty(directory))
                    System.IO.Directory.CreateDirectory(directory);
                return System.IO.File.Create(localFilename);
            }

            return await DownloadAsyncInternal(username, remoteFilename, StreamFactory, size, startOffset, token, options, cancellationToken, ownsOutputStream: true);
        }

        public override Task<Transfer> DownloadAsync(string username, string remoteFilename, Func<Task<Stream>> outputStreamFactory, long? size = null, long startOffset = 0, int? token = null, TransferOptions? options = null, CancellationToken? cancellationToken = null)
        {
            return DownloadAsyncInternal(username, remoteFilename, outputStreamFactory, size, startOffset, token, options, cancellationToken,
                ownsOutputStream: options?.DisposeOutputStreamOnCompletion ?? true);
        }

        private async Task<Transfer> DownloadAsyncInternal(string username, string remoteFilename, Func<Task<Stream>> outputStreamFactory, long? size, long startOffset, int? token, TransferOptions? options, CancellationToken? cancellationToken, bool ownsOutputStream)
        {
            if (remainingFailedDownloads > 0 && Interlocked.Decrement(ref remainingFailedDownloads) >= 0)
                throw new SoulseekClientException($"Simulated mock download failure for {username}\\{remoteFilename}");

            if (failingUsers.Contains(username))
                throw new SoulseekClientException($"Simulated download failure for user {username}");

            var transferToken = token ?? Random.Shared.Next();
            long fileSize;
            string? sourceFilePath = null;

            if (username == "local")
            {
                // Mock-file search identities are Soulseek-style relative paths; keep the
                // local filesystem path private so the public protocol does not learn it.
                sourceFilePath = localFilePaths.TryGetValue(remoteFilename, out var localPath)
                    ? localPath
                    : Path.GetFullPath(Utils.GetAsPathSlsk(remoteFilename));
                if (!System.IO.File.Exists(sourceFilePath))
                {
                    throw new FileNotFoundException($"Local file {sourceFilePath} not found");
                }
                fileSize = (long)(size == null || size == -1 ? new FileInfo(sourceFilePath).Length : size);
            }
            else
            {
                var user = index.FirstOrDefault(x => x.Username == username);
                if (user == null)
                {
                    throw new UserNotFoundException($"User {username} not found");
                }

                // Find the file in the directories
                Soulseek.File? foundFile = user.Files.FirstOrDefault(x => x.Filename.Equals(remoteFilename, StringComparison.Ordinal));
                if (foundFile == null)
                {
                    throw new FileNotFoundException($"File {remoteFilename} not found for user {username}");
                }
                fileSize = size ?? foundFile.Size;
            }

            var transfer = new Transfer(
                direction: TransferDirection.Download,
                username: username,
                filename: remoteFilename,
                token: transferToken,
                state: TransferStates.Queued,
                size: fileSize,
                startOffset: startOffset
            );

            // Simulate the download process asynchronously
            await Task.Run(async () =>
            {
                try
                {
                    var ct = cancellationToken.GetValueOrDefault(CancellationToken.None);

                    Transfer MakeTransfer(TransferStates state, long bytes, double speed = 0, DateTime? startTime = null, DateTime? endTime = null) =>
                        new Transfer(TransferDirection.Download, username, remoteFilename, transferToken,
                            state, fileSize, startOffset, bytes, speed, startTime, endTime);

                    void FireState(TransferStates state, long bytes = 0, double speed = 0, DateTime? t0 = null)
                    {
                        transfer = MakeTransfer(state, bytes, speed, t0);
                        options?.StateChanged?.Invoke((state, transfer));
                    }

                    void FireProgress(long bytes, long prev, double speed, DateTime t0)
                    {
                        transfer = MakeTransfer(TransferStates.InProgress, bytes, speed, t0);
                        options?.ProgressUpdated?.Invoke((prev, transfer));
                    }

                    // Always fire Queued (R) before acquiring the per-user slot —
                    // this mirrors real Soulseek where the peer queues your request
                    // while serving another file to you.
                    FireState(TransferStates.Queued | TransferStates.Remotely);

                    var userSem = GetUserSemaphore(username);
                    await userSem.WaitAsync(ct);
                    try
                    {

                    // Initialising — peer has accepted the transfer
                    if (slowMode)
                    {
                        await Task.Delay(Random.Shared.Next(50, 150), ct);
                    }
                    FireState(TransferStates.Initializing);

                    var outputStream = await outputStreamFactory();
                    await using var ownedOutputStream = ownsOutputStream ? outputStream : null;
                    var startTime = DateTime.UtcNow;
                    var bytesTransferred = startOffset;
                    const int chunkSize = 16384;

                    FireState(TransferStates.InProgress, bytesTransferred, 0, startTime);

                    if (slowMode)
                    {
                        // Spread file transfer over 0.5–1.5 s regardless of actual file size.
                        int totalMs = Random.Shared.Next(500, 1500);
                        int steps   = 20;
                        int stepMs  = totalMs / steps;

                        if (startOffset > 0 && sourceFilePath != null)
                        {
                            // Seek real file but don't stream it byte-by-byte in slow mode.
                        }

                        for (int step = 1; step <= steps; step++)
                        {
                            ct.ThrowIfCancellationRequested();
                            await Task.Delay(stepMs, ct);

                            bytesTransferred = startOffset + (long)(fileSize - startOffset) * step / steps;
                            var stepElapsed = DateTime.UtcNow - startTime;
                            var speed       = stepElapsed.TotalSeconds > 0 ? bytesTransferred / stepElapsed.TotalSeconds : 0;
                            long prev       = startOffset + (long)(fileSize - startOffset) * (step - 1) / steps;
                            FireProgress(bytesTransferred, prev, speed, startTime);
                        }

                        // Write placeholder bytes so the file actually exists on disk.
                        if (sourceFilePath != null)
                        {
                            using var src = new FileStream(sourceFilePath, FileMode.Open, FileAccess.Read);
                            await src.CopyToAsync(outputStream, ct);
                        }
                        else
                        {
                            var dummy = new byte[Math.Max(1, fileSize)];
                            await outputStream.WriteAsync(dummy.AsMemory(0, dummy.Length), ct);
                        }
                        bytesTransferred = fileSize;
                    }
                    else if (sourceFilePath != null)
                    {
                        // Copy from local file immediately.
                        using var sourceStream = new FileStream(sourceFilePath, FileMode.Open, FileAccess.Read);
                        if (startOffset > 0) sourceStream.Seek(startOffset, SeekOrigin.Begin);
                        var buffer = new byte[chunkSize];
                        int bytesRead;
                        while ((bytesRead = await sourceStream.ReadAsync(buffer.AsMemory(0, chunkSize), ct)) > 0)
                        {
                            ct.ThrowIfCancellationRequested();
                            await outputStream.WriteAsync(buffer.AsMemory(0, bytesRead), ct);
                            await outputStream.FlushAsync(ct);
                            long prev = bytesTransferred;
                            bytesTransferred += bytesRead;
                            var chunkElapsed = DateTime.UtcNow - startTime;
                            FireProgress(bytesTransferred, prev, bytesTransferred / Math.Max(chunkElapsed.TotalSeconds, 0.001), startTime);
                        }
                    }
                    else
                    {
                        // Generate fake data immediately.
                        if (startOffset > 0) outputStream.Seek(startOffset, SeekOrigin.Begin);
                        var buffer = new byte[chunkSize];
                        for (int i = 0; i < buffer.Length; i++) buffer[i] = (byte)(i % 256);
                        while (bytesTransferred < fileSize)
                        {
                            ct.ThrowIfCancellationRequested();
                            var currentChunk = (int)Math.Min(chunkSize, fileSize - bytesTransferred);
                            await outputStream.WriteAsync(buffer.AsMemory(0, currentChunk), ct);
                            await outputStream.FlushAsync(ct);
                            long prev = bytesTransferred;
                            bytesTransferred += currentChunk;
                            var fakeElapsed = DateTime.UtcNow - startTime;
                            FireProgress(bytesTransferred, prev, bytesTransferred / Math.Max(fakeElapsed.TotalSeconds, 0.001), startTime);
                        }
                    }

                    var elapsed = (DateTime.UtcNow - startTime).TotalSeconds;
                    transfer = new Transfer(TransferDirection.Download, username, remoteFilename, transferToken,
                        TransferStates.Completed, fileSize, startOffset,
                        bytesTransferred, elapsed > 0 ? bytesTransferred / elapsed : 0, startTime, DateTime.UtcNow);
                    options?.StateChanged?.Invoke((TransferStates.Completed, transfer));

                    } // end userSem try
                    finally { userSem.Release(); }
                }
                catch (OperationCanceledException)
                {
                    transfer = new Transfer(TransferDirection.Download, username, remoteFilename, transferToken,
                        TransferStates.Cancelled, fileSize, startOffset);
                    options?.StateChanged?.Invoke((TransferStates.Cancelled, transfer));
                    throw;
                }
                catch (Exception ex)
                {
                    transfer = new Transfer(TransferDirection.Download, username, remoteFilename, transferToken,
                        TransferStates.Errored, fileSize, startOffset, exception: ex);
                    options?.StateChanged?.Invoke((TransferStates.Errored, transfer));
                    throw;
                }
            });

            return transfer;
        }

        private static IEnumerable<(string LocalPath, string RemoteFilename)> EnumerateLocalFiles(string inputPath)
        {
            string fullPath = Path.GetFullPath(inputPath);
            bool isDirectory = System.IO.Directory.Exists(fullPath);
            string root = isDirectory ? fullPath : Path.GetDirectoryName(fullPath)!;
            string rootName = Path.GetFileName(Path.TrimEndingDirectorySeparator(root));
            if (rootName.Length == 0) rootName = "Shared";

            // Top-level directories are already share names. Give loose files a
            // share of their own without merging them into a same-named directory.
            string looseFileShare = rootName;
            for (int suffix = 2; System.IO.Directory.Exists(Path.Combine(root, looseFileShare)); suffix++)
                looseFileShare = $"{rootName} ({suffix})";

            IEnumerable<string> files = isDirectory
                ? System.IO.Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)
                : [fullPath];
            foreach (string file in files)
            {
                string relative = Path.GetRelativePath(root, file);
                string remote = relative.Contains(Path.DirectorySeparatorChar)
                    ? relative : Path.Combine(looseFileShare, relative);
                yield return (file, remote);
            }
        }

        private static string ToSoulseekPath(string path)
            => path.Replace('/', '\\');


        public override string Username => "local";

        public override Task<UserInfo> GetUserInfoAsync(string username, CancellationToken? cancellationToken = null)
        {
            if (!index.Any(user => string.Equals(user.Username, username, StringComparison.Ordinal)))
                throw new UserNotFoundException($"User {username} not found");
            return Task.FromResult(new UserInfo("Local mock user", 1, 0, true));
        }

        public override Task<UserStatistics> GetUserStatisticsAsync(string username, CancellationToken? cancellationToken = null)
        {
            SearchResponse? user = index.FirstOrDefault(
                candidate => string.Equals(candidate.Username, username, StringComparison.Ordinal));
            if (user is null)
                throw new UserNotFoundException($"User {username} not found");
            int directories = user.Files
                .Select(file => Utils.GetDirectoryNameSlsk(file.Filename))
                .Distinct(StringComparer.Ordinal)
                .Count();
            return Task.FromResult(new UserStatistics(
                username,
                averageSpeed: user.UploadSpeed,
                uploadCount: 0,
                fileCount: user.Files.Count,
                directoryCount: directories));
        }

        public override Task<UserStatus> GetUserStatusAsync(string username, CancellationToken? cancellationToken = null)
        {
            bool exists = index.Any(
                candidate => string.Equals(candidate.Username, username, StringComparison.Ordinal));
            return Task.FromResult(new UserStatus(
                username,
                exists ? UserPresence.Online : UserPresence.Offline,
                isPrivileged: false));
        }

        public override Task<bool> ReconfigureOptionsAsync(SoulseekClientOptionsPatch patch, CancellationToken? cancellationToken = null)
        {
            // The local-files client has no network transfers to throttle.
            return Task.FromResult(false);
        }
    }
}
