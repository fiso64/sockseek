using Sockseek.Core;
using System.Collections.Concurrent;
using Sockseek.Core.Services;
using Sockseek.Core.Models;
using Sockseek.Core.Sharing;
using Soulseek;
using Soulseek.Diagnostics;

namespace Tests.ClientTests
{
    public class MockSoulseekClient : UnsupportedSoulseekClient
    {
        public override IReadOnlyCollection<Transfer> Downloads => throw new NotImplementedException();

        // Soulseek.NET hard-codes the real client's major version; this test fake
        // mirrors v10's value only to satisfy ISoulseekClient.
        public override int MajorVersion => 170;

        public override int MinorVersion => SockseekSoulseekClientIdentity.MinorVersion;

        private SoulseekClientStates state = SoulseekClientStates.Connected | SoulseekClientStates.LoggedIn;
        public override SoulseekClientStates State => state;

        public override SoulseekClientOptions Options { get; } = new(enableListener: false);
        public override string Address => "server.test";
        public override System.Net.IPAddress IPAddress => System.Net.IPAddress.Loopback;
        public override System.Net.IPEndPoint IPEndPoint => new(IPAddress, 2271);
        public override int? Port => 2271;

        private List<Soulseek.SearchResponse> index;
        private readonly HashSet<string> failingUsers;
        private readonly HashSet<string> failingFiles;
        private readonly HashSet<string> disconnectingUsers = new(StringComparer.Ordinal);
        private int disconnectingSearches;
        private int failingSearches;

        public void RaiseDiagnostic(DiagnosticEventArgs args) => DiagnosticGenerated?.Invoke(this, args);

        public int ConnectCallCount;
        public int SearchCallCount;
        public int DownloadCallCount;
        public int UserSearchCallCount;
        /// <summary>Whether peers answer searches sent to them alone. Without an answer, folders are browsed.</summary>
        public bool AnswersUserSearches { get; set; }
        public int BrowseCallCount;
        public int DownloadCallCountAtFirstBrowse = -1;
        public Action? BrowseStarted;
        public Func<string, string, CancellationToken, Task>? BeforeDownloadStartsAsync;
        public Func<string, string, CancellationToken, Task>? BeforeDownloadCompletesAsync;
        public Func<string, string, TransferStates, CancellationToken, Task>? AfterDownloadStateChangedAsync;
        public Func<string, string, int>? QueuePosition;
        public override Task<int> GetDownloadPlaceInQueueAsync(string username, string filename, CancellationToken? cancellationToken = null)
            => Task.FromResult(QueuePosition?.Invoke(username, filename) ?? -1);

        public Action<long, long>? AfterDownloadProgress;
        public Action<Stream>? DownloadStreamOpened;
        public BrowseResponse? BrowseResponseOverride { get; set; }
        public long? BrowseProgressSize { get; set; }
        public bool IsDisposed { get; private set; }
        public Exception? ConnectException { get; set; }
        public Action? Connecting { get; set; }
        public Func<SearchQuery, Action<SearchResponse>, SearchOptions, CancellationToken, Task<Search>>? SearchHandler { get; set; }
        public Func<SearchQuery, CancellationToken, Task>? BeforeSearchAsync { get; set; }

        public void FailNextDownloadWithDisconnect(string username)
            => disconnectingUsers.Add(username);

        public void FailNextSearchWithDisconnect()
            => Interlocked.Increment(ref disconnectingSearches);

        public void FailNextSearch()
            => Interlocked.Increment(ref failingSearches);

        public void RaiseKickedFromServer(bool disconnect = true)
        {
            if (disconnect)
                state = SoulseekClientStates.None;
            KickedFromServer?.Invoke(this, EventArgs.Empty);
        }

        public override string Username => "mock-user";

        public override void Disconnect(string? message = null, Exception? exception = null)
            => RaiseStateChanged(SoulseekClientStates.Disconnected, exception);

        public void RaiseExcludedSearchPhrases(params string[] phrases)
            => ExcludedSearchPhrasesReceived?.Invoke(this, phrases);

        public void RaiseStateChanged(SoulseekClientStates state, Exception? exception = null)
        {
            SoulseekClientStates previous = State;
            this.state = state;
            StateChanged?.Invoke(
                this,
                new SoulseekClientStateChangedEventArgs(previous, state, exception?.Message ?? "test", exception));
        }

        public MockSoulseekClient(
            List<Soulseek.SearchResponse> index,
            IEnumerable<string>? failingUsers = null,
            SoulseekClientStates initialState = SoulseekClientStates.Connected | SoulseekClientStates.LoggedIn,
            IEnumerable<string>? failingFiles = null)
        {
            this.failingFiles  = new HashSet<string>(failingFiles ?? Enumerable.Empty<string>(), StringComparer.Ordinal);
            this.index         = index;
            this.failingUsers  = new HashSet<string>(failingUsers ?? Enumerable.Empty<string>(), StringComparer.Ordinal);
            state = initialState;
        }

        // Where the shared folder is on disk; empty when files are shared under their local paths.
        private string sharedParent = "";

        /// <summary>Shares a folder as peers do, under its own name rather than its local path.</summary>
        public static MockSoulseekClient FromSharedFolder(string folder)
            => FromLocalPaths(useTags: false, Path.GetDirectoryName(folder)!, [folder]);

        /// <summary>The path a local file or folder is shared as.</summary>
        public string SharedPath(string localPath) => ToSharedPath(sharedParent, localPath);

        private static string ToSharedPath(string sharedParent, string localPath)
            => (sharedParent.Length == 0 ? localPath : Path.GetRelativePath(sharedParent, localPath)).Replace('/', '\\');

        public static MockSoulseekClient FromLocalPaths(bool useTags, params string[] localPaths)
            => FromLocalPaths(useTags, sharedParent: "", localPaths);

        private static MockSoulseekClient FromLocalPaths(bool useTags, string sharedParent, string[] localPaths)
        {
            var files = localPaths.SelectMany(path =>
                System.IO.Directory.Exists(path)
                    ? System.IO.Directory.GetFiles(path, "*.*", SearchOption.AllDirectories)
                    : new[] { path });

            var fileList = files
                .Select((path, i) =>
                {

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
                            catch (Exception) { }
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
                        ToSharedPath(sharedParent, path),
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

            return new MockSoulseekClient(index) { sharedParent = sharedParent };
        }


        public override Task ConnectAsync(string username, string password, CancellationToken? cancellationToken = null)
        {
            return ConnectAsync("", 0, username, password, cancellationToken);
        }

        public override Task ConnectAsync(string address, int port, string username, string password, CancellationToken? cancellationToken = null)
        {
            Interlocked.Increment(ref ConnectCallCount);
            Connecting?.Invoke();
            cancellationToken?.ThrowIfCancellationRequested();

            if (ConnectException != null)
            {
                RaiseStateChanged(SoulseekClientStates.None);
                return Task.FromException(ConnectException);
            }

            RaiseStateChanged(SoulseekClientStates.Connected | SoulseekClientStates.LoggedIn);
            return Task.CompletedTask;
        }

        public override Task SetSharedCountsAsync(int directories, int files, CancellationToken? cancellationToken = null)
        {
            return Task.CompletedTask;
        }

        public override async Task<BrowseResponse> BrowseAsync(string username, BrowseOptions? options = null, CancellationToken? cancellationToken = null)
        {
            if (Interlocked.Increment(ref BrowseCallCount) == 1)
                DownloadCallCountAtFirstBrowse = Volatile.Read(ref DownloadCallCount);

            BrowseStarted?.Invoke();
            var ct = cancellationToken.GetValueOrDefault(CancellationToken.None);
            await Task.Yield();
            ct.ThrowIfCancellationRequested();

            if (BrowseProgressSize is long browseSize)
            {
                options?.ProgressUpdated?.Invoke((
                    username,
                    browseSize,
                    0,
                    100,
                    browseSize));
            }
            if (BrowseResponseOverride is { } responseOverride)
                return responseOverride;

            var user = index.FirstOrDefault(x => x.Username == username);

            if (user == null)
            {
                throw new UserNotFoundException($"User {username} not found");
            }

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

        public override Task<(Search Search, IReadOnlyCollection<SearchResponse> Responses)> SearchAsync(SearchQuery query, SearchScope? scope = null, int? token = null, SearchOptions? options = null, CancellationToken? cancellationToken = null)
        {
            return SearchAsyncInternal(query, null, scope, token, options, cancellationToken);
        }

        public override async Task<Search> SearchAsync(SearchQuery query, Action<SearchResponse> responseHandler, SearchScope? scope = null, int? token = null, SearchOptions? options = null, CancellationToken? cancellationToken = null)
        {
            if (SearchHandler != null && scope?.Type != SearchScopeType.User)
                return await SearchHandler(query, responseHandler, options ?? new SearchOptions(), cancellationToken ?? CancellationToken.None);

            return (await SearchAsyncInternal(query, responseHandler, scope, token, options, cancellationToken)).Search;
        }

        private async Task<(Search Search, IReadOnlyCollection<SearchResponse> Responses)> SearchAsyncInternal(SearchQuery query, Action<SearchResponse>? responseHandler, SearchScope? scope = null, int? token = null, SearchOptions? options = null, CancellationToken? cancellationToken = null)
        {
            bool toOneUser = scope?.Type == SearchScopeType.User;
            Interlocked.Increment(ref toOneUser ? ref UserSearchCallCount : ref SearchCallCount);
            if (BeforeSearchAsync != null)
                await BeforeSearchAsync(query, cancellationToken ?? CancellationToken.None);

            while (true)
            {
                var current = Volatile.Read(ref disconnectingSearches);
                if (current <= 0)
                    break;

                if (Interlocked.CompareExchange(ref disconnectingSearches, current - 1, current) == current)
                {
                    RaiseStateChanged(SoulseekClientStates.None);
                    throw new SoulseekClientException("Simulated disconnect during search");
                }
            }

            while (true)
            {
                var current = Volatile.Read(ref failingSearches);
                if (current <= 0)
                    break;

                if (Interlocked.CompareExchange(ref failingSearches, current - 1, current) == current)
                    throw new InvalidOperationException("Simulated search failure");
            }

            options ??= new SearchOptions();
            var searchToken = token ?? Random.Shared.Next();
            var responses = new List<SearchResponse>();
            var totalFileCount = 0;
            var totalLockedFileCount = 0;
            var ct = cancellationToken ?? CancellationToken.None;

            bool Matches(Soulseek.File file)
            {
                var path = file.Filename.ToLowerInvariant();
                return query.Terms.All(term => path.Contains(term.ToLowerInvariant()))
                    && (options.FileFilter?.Invoke(file) ?? true);
            }

            foreach (var user in index)
            {
                ct.ThrowIfCancellationRequested();
                if (toOneUser && (!AnswersUserSearches || !scope!.Subjects.Contains(user.Username)))
                    continue;

                var matchingFiles = new List<Soulseek.File>();

                foreach (var file in user.Files)
                {
                    if (Matches(file))
                    {
                        matchingFiles.Add(file);
                    }
                }
                var matchingLockedFiles = user.LockedFiles.Where(Matches).ToArray();

                if (matchingFiles.Count > 0 || matchingLockedFiles.Length > 0)
                {
                    var response = new SearchResponse(
                        username: user.Username,
                        token: searchToken,
                        hasFreeUploadSlot: user.HasFreeUploadSlot,
                        uploadSpeed: user.UploadSpeed,
                        queueLength: user.QueueLength,
                        fileList: matchingFiles,
                        lockedFileList: matchingLockedFiles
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

            return await DownloadAsyncInternal(username, remoteFilename, StreamFactory, size, startOffset, token, options, cancellationToken,
                ownsOutputStream: true);
        }

        public override Task<Transfer> DownloadAsync(string username, string remoteFilename, Func<Task<Stream>> outputStreamFactory, long? size = null, long startOffset = 0, int? token = null, TransferOptions? options = null, CancellationToken? cancellationToken = null)
        {
            return DownloadAsyncInternal(username, remoteFilename, outputStreamFactory, size, startOffset, token, options, cancellationToken,
                ownsOutputStream: options?.DisposeOutputStreamOnCompletion ?? false);
        }

        private async Task<Transfer> DownloadAsyncInternal(string username, string remoteFilename, Func<Task<Stream>> outputStreamFactory, long? size = null, long startOffset = 0, int? token = null, TransferOptions? options = null, CancellationToken? cancellationToken = null, bool ownsOutputStream = false)
        {
            Interlocked.Increment(ref DownloadCallCount);
            var ct = cancellationToken.GetValueOrDefault(CancellationToken.None);

            if (!State.HasFlag(SoulseekClientStates.Connected) || !State.HasFlag(SoulseekClientStates.LoggedIn))
                throw new SoulseekClientException($"Mock client is disconnected while downloading from user {username}");

            if (failingUsers.Contains(username) || failingFiles.Contains(remoteFilename))
                throw new SoulseekClientException($"Simulated download failure for user {username}");

            if (disconnectingUsers.Remove(username))
            {
                RaiseStateChanged(SoulseekClientStates.None);
                throw new SoulseekClientException($"Simulated disconnect during download for user {username}");
            }

            if (BeforeDownloadStartsAsync != null)
                await BeforeDownloadStartsAsync(username, remoteFilename, ct);

            var transferToken = token ?? Random.Shared.Next();
            long fileSize;
            string? sourceFilePath = null;

            if (username == "local")
            {
                // For local user, try to find the actual file in the filesystem
                sourceFilePath = Path.GetFullPath(Path.Combine(sharedParent, Utils.GetAsPathSlsk(remoteFilename)));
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
                    Transfer MakeTransfer(TransferStates state, long bytes, double speed = 0, DateTime? startTime = null, DateTime? endTime = null) =>
                        new Transfer(TransferDirection.Download, username, remoteFilename, transferToken,
                            state, fileSize, startOffset, bytes, speed, startTime, endTime);

                    async Task FireStateAsync(TransferStates state, long bytes = 0, double speed = 0, DateTime? t0 = null)
                    {
                        transfer = MakeTransfer(state, bytes, speed, t0);
                        options?.StateChanged?.Invoke((state, transfer));
                        if (AfterDownloadStateChangedAsync != null)
                            await AfterDownloadStateChangedAsync(username, remoteFilename, state, ct);
                    }

                    void FireProgress(long bytes, long prev, double speed, DateTime t0)
                    {
                        transfer = MakeTransfer(TransferStates.InProgress, bytes, speed, t0);
                        options?.ProgressUpdated?.Invoke((prev, transfer));
                        AfterDownloadProgress?.Invoke(bytes, prev);
                    }

                    // Always fire Queued (R) before acquiring the per-user slot —
                    // this mirrors real Soulseek where the peer queues your request
                    // while serving another file to you.
                    await FireStateAsync(TransferStates.Queued | TransferStates.Remotely);

                    var userSem = GetUserSemaphore(username);
                    await userSem.WaitAsync(ct);
                    try
                    {

                    // Initialising — peer has accepted the transfer
                    await FireStateAsync(TransferStates.Initializing);

                    var outputStream = await outputStreamFactory();
                    await using var ownedOutputStream = ownsOutputStream ? outputStream : null;
                    DownloadStreamOpened?.Invoke(outputStream);
                    var startTime = DateTime.UtcNow;
                    var bytesTransferred = startOffset;
                    const int chunkSize = 16384;

                    await FireStateAsync(TransferStates.InProgress, bytesTransferred, 0, startTime);

                    if (BeforeDownloadCompletesAsync != null)
                        await BeforeDownloadCompletesAsync(username, remoteFilename, ct);

                    if (sourceFilePath != null)
                    {
                        // Copy from local file immediately.
                        using var sourceStream = new FileStream(sourceFilePath, FileMode.Open, FileAccess.Read);
                        if (startOffset > 0) sourceStream.Seek(startOffset, SeekOrigin.Begin);
                        var buffer = new byte[chunkSize];
                        int bytesRead;
                        while ((bytesRead = await sourceStream.ReadAsync(buffer, 0, chunkSize, ct)) > 0)
                        {
                            ct.ThrowIfCancellationRequested();
                            await outputStream.WriteAsync(buffer, 0, bytesRead, ct);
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
                            await outputStream.WriteAsync(buffer, 0, currentChunk, ct);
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


        // Events this mock raises itself.
        public override event EventHandler<DiagnosticEventArgs>? DiagnosticGenerated;
        public override event EventHandler? KickedFromServer;
        public override event EventHandler<IReadOnlyCollection<string>>? ExcludedSearchPhrasesReceived;
        public override event EventHandler<SoulseekClientStateChangedEventArgs>? StateChanged;

        public Func<string, UserPresence>? Presence;

        public override Task<UserStatus> GetUserStatusAsync(string username, CancellationToken? cancellationToken = null)
            => Task.FromResult(new UserStatus(username, (Presence ?? throw new NotImplementedException())(username), isPrivileged: false));

        public SoulseekClientOptionsPatch? LastOptionsPatch { get; private set; }

        public override Task<bool> ReconfigureOptionsAsync(SoulseekClientOptionsPatch patch, CancellationToken? cancellationToken = null)
        {
            LastOptionsPatch = patch;
            return Task.FromResult(false);
        }

        public override void Dispose()
        {
            IsDisposed = true;
        }
    }
}
