using System.Text.Json;
using System.Threading.Channels;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Data.Sqlite;
using Sockseek.Core.Settings;
using Sockseek.Persistence;
using Sockseek.Persistence.Chat;
using Sockseek.Persistence.Sqlite;
using Sockseek.Server;
using Sockseek.Server.Authentication;
using Tests.Server;

if (args.Length != 1 || !File.Exists(Path.Combine(args[0], "index.html")))
    throw new ArgumentException("Pass the absolute path to a built webui/dist directory.");

// Reuse only the empty migrated schema; each scenario owns a fresh application,
// database, peer, output tree and set of out-of-band controls.
try
{
    await using var input = ReadConsoleLines().GetAsyncEnumerator();
    while (await input.MoveNextAsync())
    {
        ScenarioOptions options = JsonSerializer.Deserialize<ScenarioOptions>(input.Current)
            ?? throw new ArgumentException("Pass scenario options before starting a test.");
        await RunScenarioAsync(args[0], options, input);
        Console.WriteLine("E2E_STOPPED " + JsonSerializer.Serialize(new
        {
            workingSetBytes = Environment.WorkingSet,
            managedBytes = GC.GetTotalMemory(forceFullCollection: false),
        }));
    }
}
finally
{
    SqliteConnection.ClearAllPools();
}

static async IAsyncEnumerable<string> ReadConsoleLines()
{
    // Console.In.ReadLineAsync is synchronous on SyncTextReader. It must not
    // park a pool worker (and its local continuations) between commands.
    var lines = Channel.CreateBounded<string>(new BoundedChannelOptions(1)
    {
        SingleReader = true, SingleWriter = true, AllowSynchronousContinuations = false,
    });
    new Thread(() =>
    {
        try
        {
            while (Console.ReadLine() is { } line)
                lines.Writer.WriteAsync(line).AsTask().GetAwaiter().GetResult();
            lines.Writer.TryComplete();
        }
        catch (Exception exception) { lines.Writer.TryComplete(exception); }
    }) { IsBackground = true, Name = "e2e-control-input" }.Start();
    await foreach (string line in lines.Reader.ReadAllAsync()) yield return line;
}

static async Task RunScenarioAsync(string distribution, ScenarioOptions scenario, IAsyncEnumerator<string> input)
{
    string temporary = Directory.CreateTempSubdirectory("sockseek-webui-e2e-").FullName;
    try
    {
        string dataDirectory = Path.Combine(temporary, "data");
        Directory.CreateDirectory(dataDirectory);
        string databasePath = SockseekDataPaths.ResolveDatabasePath(dataDirectory);
        global::Tests.TestDatabase.Create(databasePath);
        string webRoot = Path.Combine(temporary, "wwwroot");
        foreach (string source in Directory.EnumerateFiles(distribution, "*", SearchOption.AllDirectories))
        {
            string destination = Path.Combine(webRoot, Path.GetRelativePath(distribution, source));
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            File.Copy(source, destination);
        }
        bool uploadShares = scenario.Uploads;
        string sharedDirectory = Path.Combine(temporary, "shared");
        if (uploadShares)
        {
            Directory.CreateDirectory(sharedDirectory);
            // Exercise native nested paths through the actual scanner and
            // upload stream factory, not just files at the share root.
            string albumDirectory = Path.Combine(sharedDirectory, "Album");
            Directory.CreateDirectory(albumDirectory);
            await File.WriteAllBytesAsync(Path.Combine(albumDirectory, "Uploaded.txt"), new byte[128]);
            await File.WriteAllBytesAsync(Path.Combine(albumDirectory, "Queued.txt"), new byte[128]);
        }
        var peer = SoulseekClientProxy.Create();
        peer.Connect = () =>
        {
            peer.RaiseState(Soulseek.SoulseekClientStates.Connected | Soulseek.SoulseekClientStates.LoggedIn);
            return Task.CompletedTask;
        };
        peer.JoinedRoom = new Soulseek.RoomData("room", [
            new Soulseek.UserData("neonrain", Soulseek.UserPresence.Online, 1_200_000, 0, 4_210, 180, ""),
            new Soulseek.UserData("quietfox", Soulseek.UserPresence.Away, 0, 0, 12, 2, ""),
        ]);
        bool showcase = false; // Documentation screenshots; see Showcase.cs.
        byte[] profilePicture = Convert.FromBase64String(
            "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII=");
        peer.ProfileInfoForPeer = username => showcase && Showcase.Info(username) is { } showcaseInfo ? showcaseInfo : username switch
        {
            "fixture-peer" => new Soulseek.UserInfo("A small shared library.\n\nMore at https://example.org/fixture", 3, 1, true, profilePicture),
            "unreachable-peer" => throw new Soulseek.ConnectionException("Unreachable."),
            "info-unavailable-peer" => throw new IOException("Peer info unavailable."),
            "offline-peer" or "offline-info-peer" => throw new Soulseek.UserOfflineException("Peer is offline."),
            _ => new Soulseek.UserInfo("", 0, 0, false),
        };
        peer.ProfileStatisticsForPeer = username => showcase && Showcase.Statistics(username) is { } showcaseStatistics ? showcaseStatistics : username switch
        {
            "fixture-peer" => new Soulseek.UserStatistics(username, 8_450_000, 48_231, 5, 3),
            "mixed-peer" => new Soulseek.UserStatistics(username, 0, 0, 2, 3),
            "statistics-unavailable-peer" => throw new IOException("Peer statistics unavailable."),
            _ => new Soulseek.UserStatistics(username, 0, 0, 0, 0),
        };
        peer.Watch = (username, _) => username switch
        {
            "offline-info-peer" or "status-unavailable-peer" => throw new TimeoutException(),
            _ => Task.FromResult(new Soulseek.UserData(username,
                username == "offline-peer" ? Soulseek.UserPresence.Offline : Soulseek.UserPresence.Online,
                0, 0, 0, 0, "")),
        };
        bool albumGroupSearch = false;
        bool mixedAlbumGroupSearch = false;
        bool pagedAlbumGroupSearch = false;
        int peerBrowseCount = 0;
        bool failNextPeerBrowse = false;
        TaskCompletionSource? directoryBrowseGate = null;
        peer.BrowseForPeer = username => showcase && Showcase.Browse(username) is { } showcaseShares ? showcaseShares
            : albumGroupSearch && username == "second-peer"
            ? new Soulseek.BrowseResponse([new Soulseek.Directory(@"Second\Fixture Album", [
            new Soulseek.File(1, "01 - Intro.flac", 128, ".flac", []),
            new Soulseek.File(1, "02 - Finale.flac", 128, ".flac", []),
            new Soulseek.File(1, "03 - Bonus.flac", 128, ".flac", []),
        ])])
            : username == "filtered-paged-peer"
            ? new Soulseek.BrowseResponse([
                new Soulseek.Directory("Library", Enumerable.Range(1, 101)
                .Select(index => new Soulseek.File(1, $"Item {index:D3}.txt", 128, ".txt", []))
                .ToArray()),
            ])
            : username == "unicode-peer"
            ? new Soulseek.BrowseResponse([new Soulseek.Directory("Library", [
                new Soulseek.File(1, "Აbc.txt", 128, ".txt", []),
                new Soulseek.File(1, "აbc.txt", 128, ".txt", []),
                new Soulseek.File(1, "ſound.txt", 128, ".txt", []),
                new Soulseek.File(1, "sound.txt", 128, ".txt", []),
            ]),
                new Soulseek.Directory(@"Library\Empty", []),
                new Soulseek.Directory(@"Library\ſound.txt", []),
            ])
            : username == "mixed-peer"
            ? new Soulseek.BrowseResponse(
                [new Soulseek.Directory(@"Mixture\Public", [new Soulseek.File(1, "visible.bin", 12, ".bin", [])])],
                [new Soulseek.Directory(@"Mixture\Locked", [new Soulseek.File(1, "hidden.bin", 34, ".bin", [])])])
            : username == "second-peer"
            ? new Soulseek.BrowseResponse([new Soulseek.Directory("Second", [new Soulseek.File(1, "Later song.txt", 128, ".txt", [])])])
            : peer.SharedFiles;
        peer.BrowseAsyncForPeer = async (username, cancellationToken) =>
        {
            Interlocked.Increment(ref peerBrowseCount);
            if (directoryBrowseGate is { } gate)
                await gate.Task.WaitAsync(cancellationToken);
            if (failNextPeerBrowse)
            {
                failNextPeerBrowse = false;
                throw new IOException("Fixture peer browse failed.");
            }
            return peer.BrowseForPeer?.Invoke(username) ?? peer.SharedFiles;
        };
        peer.SharedFiles = new Soulseek.BrowseResponse([
            new Soulseek.Directory("Fixture", [
            new Soulseek.File(1, "Selected.txt", 128, ".txt", []),
            new Soulseek.File(1, "Unselected.txt", 128, ".txt", []),
        ]),
        new Soulseek.Directory(@"Fixture\Nested", [
            new Soulseek.File(1, "Nested.txt", 128, ".txt", []),
        ]),
        new Soulseek.Directory(@"Fixture\Nested\Deep", [
            new Soulseek.File(1, "DeepOne.txt", 128, ".txt", []),
            new Soulseek.File(1, "DeepTwo.txt", 128, ".txt", []),
        ]),
    ]);
        TaskCompletionSource? downloadGate = null;
        int rejectNextDownload = 0;
        var downloadStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource? artDownloadGate = null;
        // TODO [TESTS]: The fixture peer cannot act like a real one for downloads: it has
        // no upload queue to report a position from and cannot break a transfer
        // partway. Queue positions and resumed attempts are untested end to end.
        var uploadGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        bool failNextUpload = false;
        peer.UploadHandler = async arguments =>
        {
            if (failNextUpload)
            {
                failNextUpload = false;
                throw new IOException("The fixture peer disconnected during upload.");
            }
            string username = (string)arguments[0]!;
            string filename = (string)arguments[1]!;
            var streamFactory = arguments.OfType<Func<long, Task<Stream>>>().Single();
            var options = arguments.OfType<Soulseek.TransferOptions>().Single();
            var cancellationToken = arguments.OfType<CancellationToken>().LastOrDefault();
            await using Stream input = await streamFactory(0);
            DateTime started = DateTime.UtcNow;
            Soulseek.Transfer Snapshot(Soulseek.TransferStates state, long bytes) => new(
                Soulseek.TransferDirection.Upload, username, filename, 1, state,
                128, 0, bytes, 128, started, state.HasFlag(Soulseek.TransferStates.Completed) ? DateTime.UtcNow : null,
                null, null, null);
            options.StateChanged?.Invoke(new(Soulseek.TransferStates.Queued, Snapshot(Soulseek.TransferStates.InProgress, 0)));
            var buffer = new byte[64];
            await input.ReadExactlyAsync(buffer, cancellationToken);
            options.ProgressUpdated?.Invoke(new(0, Snapshot(Soulseek.TransferStates.InProgress, 64)));
            await uploadGate.Task.WaitAsync(cancellationToken);
            await input.ReadExactlyAsync(buffer, cancellationToken);
            var completed = Snapshot(Soulseek.TransferStates.Succeeded, 128);
            options.ProgressUpdated?.Invoke(new(0, completed));
            return completed;
        };
        TaskCompletionSource? nextSearchBatch = null;
        TaskCompletionSource? finishSearch = null;
        bool emptySearch = false;
        var searchStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        bool musicSearch = false;
        bool conditionedMusicSearch = false;
        bool directorySelectionSearch = false;
        bool groupSearch = false;
        bool richGroupSearch = false;
        bool albumArtSearch = false;
        bool bareFilenameSearch = false;
        peer.SearchHandler = async (query, receive, cancellationToken) =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            searchStarted.TrySetResult();
            if (emptySearch)
            {
                await finishSearch!.Task.WaitAsync(cancellationToken);
                return;
            }
            if (showcase)
            {
                foreach (var response in Showcase.SearchResponses(query))
                    receive(response);
                return;
            }
            if (bareFilenameSearch)
            {
                foreach (string username in new[] { "bare-peer-a", "bare-peer-b" })
                {
                    var files = new List<Soulseek.File>
                    {
                        new(1, "Artist - Bare.flac", 128, ".flac", [new(Soulseek.FileAttributeType.Length, 180)]),
                    };
                    files.Add(new(1, @"Shares\Bare Album\Artist - Named.flac", 128, ".flac",
                            [new(Soulseek.FileAttributeType.Length, 180)]));
                    receive(new Soulseek.SearchResponse(username, 1, true, 1_000_000, 0, files,
                        lockedFileList: [new Soulseek.File(1, "Artist - Bare Locked.flac", 128, ".flac",
                            [new(Soulseek.FileAttributeType.Length, 180)])]));
                }
                return;
            }
            if (conditionedMusicSearch)
            {
                static Soulseek.File[] Tracks(string number, int bitrate) => [.. new[] { "flac", "mp3" }
                .Select(format => new Soulseek.File(1, $@"Music\Artist\Album\{number} - Track.{format}",
                    128, "." + format, [new(Soulseek.FileAttributeType.BitRate, bitrate),
                        new(Soulseek.FileAttributeType.Length, 180),
                        new(Soulseek.FileAttributeType.SampleRate, 44_100)]))];
                receive(new Soulseek.SearchResponse("fixture-peer", 1, true, 1_000_000, 0, Tracks("01", 320)));
                if (nextSearchBatch is { } next) await next.Task.WaitAsync(cancellationToken);
                receive(new Soulseek.SearchResponse("second-peer", 2, true, 1_000_000, 0,
                    fileList: Tracks("02", 128), lockedFileList: Tracks("03 - Locked", 128)));
                if (finishSearch is { } finish) await finish.Task.WaitAsync(cancellationToken);
                return;
            }
            if (albumArtSearch)
            {
                receive(new Soulseek.SearchResponse("fixture-peer", 1, true, 1_000_000, 0,
                    [new Soulseek.File(1, @"First\Fixture Album\01 - Intro.flac", 128, ".flac", []),
                 new Soulseek.File(1, @"First\Fixture Album\02 - Finale.flac", 128, ".flac", [])]));
                receive(new Soulseek.SearchResponse("second-peer", 2, false, 100_000, 10,
                    [new Soulseek.File(1, @"Second\Fixture Album\01 - Intro.flac", 128, ".flac", []),
                 new Soulseek.File(1, @"Second\Fixture Album\02 - Finale.flac", 128, ".flac", []),
                 new Soulseek.File(1, @"Second\Fixture Album\Cover.jpg", 128, ".jpg", [])]));
                return;
            }
            if (pagedAlbumGroupSearch)
            {
                receive(new Soulseek.SearchResponse("fixture-peer", 1, true, 3_000_000, 0,
                    Enumerable.Range(1, 25)
                        .Select(index => new Soulseek.File(1, $@"First\Fixture Album\{index:D2} - Track.flac", 128, ".flac", []))
                        .ToArray()));
                // Exercise a real 100-source production page, then the final
                // source. Rank the familiar second peer after these 99 peers.
                for (int peerIndex = 1; peerIndex <= 99; peerIndex++)
                    receive(new Soulseek.SearchResponse($"extra-peer-{peerIndex:D3}", peerIndex + 2, true, 2_000_000, 0,
                        Enumerable.Range(1, 25)
                            .Select(index => new Soulseek.File(1, $@"Extra\Fixture Album\{index:D2} - Track.flac", 128, ".flac", []))
                            .ToArray()));
                receive(new Soulseek.SearchResponse("second-peer", 2, true, 1_000_000, 0,
                    Enumerable.Range(1, 25)
                        .Select(index => new Soulseek.File(1, $@"Second\Fixture Album\{index:D2} - Track.flac", 128, ".flac", []))
                        .ToArray()));
                return;
            }
            if (albumGroupSearch)
            {
                receive(new Soulseek.SearchResponse("fixture-peer", 1, true, 1_000_000, 0,
                    [new Soulseek.File(1, @"First\Fixture Album\01 - Intro.flac", 128, ".flac", []),
                 new Soulseek.File(1, @"First\Fixture Album\02 - Finale.flac", 128, ".flac", [])],
                    lockedFileList: mixedAlbumGroupSearch
                        ? [new Soulseek.File(1, @"First\Fixture Album\03 - Locked.flac", 256, ".flac", [])] : []));
                receive(new Soulseek.SearchResponse("second-peer", 2, true, 1_000_000, 7,
                    [new Soulseek.File(1, @"Second\Fixture Album\01 - Intro.flac", 128, ".flac", []),
                 new Soulseek.File(1, @"Second\Fixture Album\02 - Finale.flac", 128, ".flac", [])],
                    lockedFileList: mixedAlbumGroupSearch
                        ? [new Soulseek.File(1, @"Second\Fixture Album\03 - Locked.flac", 256, ".flac", [])] : []));
                return;
            }
            if (groupSearch)
            {
                receive(new Soulseek.SearchResponse("fixture-peer", 1, true, 1_000_000, 0,
                    [new Soulseek.File(1, @"First\Fixture song.flac", 128, ".flac", [])]));
                receive(new Soulseek.SearchResponse("second-peer", 2, true, 1_000_000, 0,
                    [new Soulseek.File(1, @"Second\Fixture song.flac", 128, ".flac", [])]));
                return;
            }
            if (richGroupSearch)
            {
                Soulseek.FileAttribute[] audio =
                [
                    new(Soulseek.FileAttributeType.BitRate, 320),
                new(Soulseek.FileAttributeType.Length, 210),
                ];
                receive(new Soulseek.SearchResponse("fixture-peer", 1, true,
                    1_000_000, 0,
                    [new Soulseek.File(1, @"Fixture\Fixture Alpha.mp3", 8_000_000, ".mp3", audio),
                 new Soulseek.File(1, @"Fixture\Fixture Beta.mp3", 8_000_000, ".mp3", audio),
                 new Soulseek.File(1, @"Fixture\Fixture Gamma.mp3", 8_000_000, ".mp3", audio)]));
                receive(new Soulseek.SearchResponse("second-peer", 2, true, 1_000_000, 0,
                    [new Soulseek.File(1, @"Fixture\Fixture Alpha.mp3", 8_000_000, ".mp3", audio),
                 new Soulseek.File(1, @"Fixture\Fixture Beta.mp3", 8_000_000, ".mp3", audio),
                 new Soulseek.File(1, @"Fixture\Fixture Gamma.mp3", 8_000_000, ".mp3", audio)]));
                if (nextSearchBatch is { } groupBatch)
                {
                    await groupBatch.Task.WaitAsync(cancellationToken);
                    receive(new Soulseek.SearchResponse("late-peer", 3, true, 20_000_000, 0,
                        [new Soulseek.File(1, @"Fixture\Fixture Alpha.mp3", 8_000_000, ".mp3", audio),
                     new Soulseek.File(1, @"Fixture\Fixture Gamma.mp3", 8_000_000, ".mp3", audio),
                     new Soulseek.File(1, @"Fixture\Fixture Delta.mp3", 8_000_000, ".mp3", audio)]));
                    receive(new Soulseek.SearchResponse("partner-peer", 4, true, 2_000_000, 0,
                        [new Soulseek.File(1, @"Fixture\Fixture Delta.mp3", 8_000_000, ".mp3", audio)]));
                    if (finishSearch is { } groupFinish)
                        await groupFinish.Task.WaitAsync(cancellationToken);
                }
                return;
            }
            if (directorySelectionSearch)
            {
                receive(new Soulseek.SearchResponse("fixture-peer", 1, true, 1_000_000, 0,
                    [new Soulseek.File(1, @"Fixture\Selected.txt", 128, ".txt", []),
                 new Soulseek.File(1, @"Fixture\Unselected.txt", 128, ".txt", [])]));
                if (nextSearchBatch is { } directoryBatch)
                {
                    await directoryBatch.Task.WaitAsync(cancellationToken);
                    receive(new Soulseek.SearchResponse("fixture-peer", 1, true, 1_000_000, 0,
                        [new Soulseek.File(1, @"Fixture\Nested\LateNested.txt", 128, ".txt", []),
                         new Soulseek.File(1, @"Fixture\LateRoot.txt", 128, ".txt", [])]));
                    if (finishSearch is { } directoryFinish)
                        await directoryFinish.Task.WaitAsync(cancellationToken);
                }
                return;
            }
            receive(new Soulseek.SearchResponse("fixture-peer", 1, true, 1_000_000, 0,
                [new Soulseek.File(1, musicSearch ? @"Fixture\Fixture song.flac" : @"Fixture\Fixture song.txt",
                128, musicSearch ? ".flac" : ".txt", [])]));
            if (nextSearchBatch is { } batch)
            {
                await batch.Task.WaitAsync(cancellationToken);
                receive(new Soulseek.SearchResponse("second-peer", 2, true, 1_000_000, 0,
                    [new Soulseek.File(1, @"Second\Later song.txt", 128, ".txt",
                        [new(Soulseek.FileAttributeType.Length, int.MinValue)])]));
                if (finishSearch is { } finish) await finish.Task.WaitAsync(cancellationToken);
            }
        };
        // Like a real peer, the fixture sends a file at the size it shares it at.
        var listedSizes = new System.Collections.Concurrent.ConcurrentDictionary<(string Username, string Filename), long>();
        void RememberSizes(string username, IEnumerable<Soulseek.File> files)
        {
            foreach (var file in files) listedSizes[(username, file.Filename)] = file.Size;
        }
        Soulseek.BrowseResponse RememberShares(string username, Soulseek.BrowseResponse shares)
        {
            foreach (var directory in shares.Directories.Concat(shares.LockedDirectories))
                RememberSizes(username, directory.Files.Select(file => new Soulseek.File(
                    file.Code, $@"{directory.Name}\{file.Filename}", file.Size, file.Extension, file.Attributes)));
            return shares;
        }
        var search = peer.SearchHandler;
        peer.SearchHandler = (query, receive, cancellationToken) => search(query, response =>
        {
            RememberSizes(response.Username, response.Files.Concat(response.LockedFiles));
            receive(response);
        }, cancellationToken);
        var browse = peer.BrowseForPeer;
        peer.BrowseForPeer = username => RememberShares(username, browse(username));
        var browseAsync = peer.BrowseAsyncForPeer;
        peer.BrowseAsyncForPeer = async (username, cancellationToken) =>
            RememberShares(username, await browseAsync(username, cancellationToken));
        ReadOnlyMemory<byte> downloadChunk = new byte[64 * 1024];
        peer.DownloadHandler = async arguments =>
        {
            downloadStarted.TrySetResult();
            string username = (string)arguments[0]!;
            string filename = (string)arguments[1]!;
            if (Interlocked.Exchange(ref rejectNextDownload, 0) != 0)
                throw new Soulseek.TransferRejectedException("Fixture rejects the first attempt only.");
            var streamFactory = (Func<Task<Stream>>)arguments[2]!;
            long size = (long?)arguments[3] ?? (listedSizes.TryGetValue((username, filename), out long listed) ? listed : 128);
            var options = arguments.OfType<Soulseek.TransferOptions>().Single();
            var cancellationToken = arguments.OfType<CancellationToken>().LastOrDefault();
            Stream output = await streamFactory();
            DateTime started = DateTime.UtcNow;
            async Task WriteBytesAsync(long count)
            {
                while (count > 0)
                {
                    int length = (int)Math.Min(count, downloadChunk.Length);
                    await output.WriteAsync(downloadChunk[..length], cancellationToken);
                    count -= length;
                }
            }
            Soulseek.Transfer Snapshot(Soulseek.TransferStates state, long bytes) => new(
                Soulseek.TransferDirection.Download, username, filename, 1, state,
                size, 0, bytes, size, started, state.HasFlag(Soulseek.TransferStates.Completed) ? DateTime.UtcNow : null,
                null, null, null);
            var active = Snapshot(Soulseek.TransferStates.InProgress, 0);
            options.StateChanged?.Invoke(new(Soulseek.TransferStates.Queued, active));
            if (showcase && Showcase.Download(username, filename) is { State: not Showcase.Progress.Complete } showcaseDownload)
            {
                // Stays as it is for as long as the screenshots need.
                if (showcaseDownload.State == Showcase.Progress.Queued)
                    options.StateChanged?.Invoke(new(Soulseek.TransferStates.Queued, new Soulseek.Transfer(
                        Soulseek.TransferDirection.Download, username, filename, 1,
                        Soulseek.TransferStates.Queued | Soulseek.TransferStates.Remotely, size, 0, 0, 0, null, null, null, null, null)));
                else
                {
                    long partial = (long)(size * showcaseDownload.Fraction);
                    await WriteBytesAsync(partial);
                    options.ProgressUpdated?.Invoke(new(0, new Soulseek.Transfer(Soulseek.TransferDirection.Download,
                        username, filename, 1, Soulseek.TransferStates.InProgress, size, 0, partial, Showcase.TransferSpeed,
                        DateTime.UtcNow - TimeSpan.FromSeconds(partial / (double)Showcase.TransferSpeed), null, null, null, null)));
                }
                await Task.Delay(Timeout.Infinite, cancellationToken);
            }
            long midpoint = size / 2;
            await WriteBytesAsync(midpoint);
            options.ProgressUpdated?.Invoke(new(0, Snapshot(Soulseek.TransferStates.InProgress, midpoint)));
            if (downloadGate is { } gate) await gate.Task.WaitAsync(cancellationToken);
            if (filename == @"Fixture\Fails.txt")
                throw new IOException("Fixture peer failed this independent file transfer.");
            if (filename.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase) && artDownloadGate is { } artGate)
                await artGate.Task.WaitAsync(cancellationToken);
            await WriteBytesAsync(size - midpoint);
            var completed = Snapshot(Soulseek.TransferStates.Completed, size);
            options.ProgressUpdated?.Invoke(new(0, completed));
            options.StateChanged?.Invoke(new(Soulseek.TransferStates.InProgress, completed));
            return completed;
        };
        var downloadOptions = new SettingsPatch([
            new("Skip.SkipExisting", false),
            new("Search.MaxStaleTime", 4321),
            new("Extraction.MaxTracks", 20),
            new("Extraction.Offset", 2),
        ]);
        await using var app = ServerHost.Build(
            ["--webroot", webRoot],
            new ServerOptions
            {
                Authentication = new() { PasswordHash = "AQAAAAIAAYagAAAAEXNvY2tzZWVrLWZpeHR1cmUhLYKb2YbUDRN/4hvcRClorEeUEsqeimyd/peWr4DCr5Q=" },
                // Journeys that use suggestions turn them on; the others never see the index prompt.
                WebUi = new() { SearchCompletions = false },
                Engine = new EngineSettings
                {
                    Username = "e2e-local",
                    Password = "e2e-only",
                    Listen = uploadShares,
                    Sharing = new SharingSettings
                    {
                        Roots = uploadShares
                        ? [new ShareRootSettings { LocalPath = sharedDirectory, Alias = "Public" }]
                        : []
                    },
                    Uploads = new UploadSettings { Slots = uploadShares ? 1 : 10 },
                    LogLevel = LogLevel.None,
                    LogFilePath = scenario.LogFile,
                },
                Profiles = new ProfileCatalog { NamedProfiles = [new SettingsProfile
                {
                    Name = "download-options", Download = downloadOptions,
                }, new SettingsProfile
                {
                    Name = "download-preset",
                    Download = new SettingsPatch([.. downloadOptions.Operations,
                        new("Extraction.Input", "Do not use this saved input"),
                        new("Extraction.InputType", Sockseek.Core.InputType.List),
                    ]),
                }, new SettingsProfile
                {
                    Name = "track-quality",
                    Download = new SettingsPatch([
                        new("Search.NecessaryCond.MinBitrate", 256),
                        new("Search.NecessaryCond.MaxBitrate", 768),
                        new("Search.SearchTimeout", 2500),
                        new("Search.ResponseLimit", 600),
                    ]),
                }] },
                OperatorDownloadSettings = new Sockseek.Api.DownloadSettingsPatchDto(
                    Output: new Sockseek.Api.OutputSettingsPatchDto(ParentDir: Path.Combine(temporary, "downloads"))),
                Persistence = new() { Enabled = true, DataDirectory = dataDirectory },
                ClientFactory = _ => peer.Client,
            }, "http://127.0.0.1:0");
        await app.StartAsync();
        string address = app.Services.GetRequiredService<IServer>()
            .Features.Get<IServerAddressesFeature>()!.Addresses.Single();
        var probeKey = await app.Services.GetRequiredService<OperatorAuthentication>()
            .CreateKeyAsync("Fixture diagnostics", CancellationToken.None);
        Console.WriteLine("E2E_READY " + JsonSerializer.Serialize(new { url = address, apiKey = probeKey.Secret }));
        // Out-of-band fixture controls never become production HTTP endpoints.
        int incomingChatId = 500;
        while (await input.MoveNextAsync() && input.Current is { Length: > 0 } command)
        {
            if (command == "stop") break;
            switch (command)
            {
                case string configuration when configuration.StartsWith("configuration:", StringComparison.Ordinal):
                {
                    string[] parts = configuration.Split(':');
                    app.Services.GetRequiredService<EngineStateStore>().UpdateConfigurationStatus(
                        new(bool.Parse(parts[1]), bool.Parse(parts[2]), bool.Parse(parts[3]),
                            bool.Parse(parts[3]) ? "Fixture validation detail" : null,
                            bool.Parse(parts[3]) ? 17 : null));
                    break;
                }
                case "search-completions-unchosen":
                {
                    var webUi = app.Services.GetRequiredService<Microsoft.Extensions.Options.IOptions<ServerOptions>>().Value;
                    webUi.WebUi = webUi.WebUi with { SearchCompletions = true };
                    app.Services.GetRequiredService<Sockseek.Server.SearchCompletions.SearchCompletionIndex>().Wake();
                    break;
                }
                case "search-completions" or "search-completions:covers":
                {
                    var webUi = app.Services.GetRequiredService<Microsoft.Extensions.Options.IOptions<ServerOptions>>().Value;
                    webUi.WebUi = webUi.WebUi with { SearchCompletions = true, SearchCompletionCovers = command.EndsWith(":covers", StringComparison.Ordinal) };
                    // The browser stubs the suggestions; an index file only has to be there for them to be offered.
                    Directory.CreateDirectory(Path.Combine(dataDirectory, "search-completions"));
                    File.WriteAllBytes(Path.Combine(dataDirectory, "search-completions", "index.db"), []);
                    app.Services.GetRequiredService<Sockseek.Server.SearchCompletions.SearchCompletionIndex>().Wake();
                    // As in the auto-profiles guide: album searches from the search bar keep their own maximum.
                    app.Services.GetRequiredService<EngineSupervisor>().Submissions.ReloadProfiles(new ProfileCatalog
                    {
                        DefaultProfile = new SettingsProfile { Name = "defaults" },
                        AutoProfiles =
                        [
                            new SettingsProfile
                            {
                                Name = "album-search",
                                Condition = "input-type == \"manual-search\" && download-mode == \"album\"",
                                Download = new SettingsPatch([new("Extraction.SetAlbumMaxTrackCount", false)]),
                            },
                        ],
                    });
                    break;
                }
                case string preferences when preferences.StartsWith("webui-settings:", StringComparison.Ordinal):
                {
                    string[] parts = preferences.Split(':');
                    app.Services.GetRequiredService<Microsoft.Extensions.Options.IOptions<ServerOptions>>().Value.WebUi = new()
                    {
                        SearchCompletions = false,
                        Theme = parts[1], ColorScheme = parts[2], DefaultSearchMode = parts[3],
                        DefaultSort = parts[4],
                        FileTypeLabels = parts.Length < 6 || bool.Parse(parts[5]),
                        SidebarIcons = parts.Length > 6 && bool.Parse(parts[6]),
                    };
                    break;
                }
                case "local-group-library":
                {
                    string library = Path.Combine(temporary, "library");
                    string album = Path.Combine(library, "Fixture", "Fixture Album");
                    Directory.CreateDirectory(album);
                    File.WriteAllBytes(Path.Combine(album, "Fixture Alpha.mp3"), [1]);
                    app.Services.GetRequiredService<EngineSupervisor>().Submissions.ReloadProfiles(new ProfileCatalog
                    {
                        DefaultProfile = new SettingsProfile
                        {
                            Name = "defaults",
                            Download = new SettingsPatch([new("Skip.SkipMusicDirs", new[] { library })]),
                        },
                    });
                    break;
                }
                case "manual-search-profiles":
                    app.Services.GetRequiredService<EngineSupervisor>().Submissions.ReloadProfiles(new ProfileCatalog
                    {
                        DefaultProfile = new SettingsProfile
                        {
                            Name = "defaults",
                            Download = new SettingsPatch([
                                new("Search.NecessaryCond.MaxBitrate", 768),
                                new("Search.SearchTimeout", 3200),
                            ]),
                        },
                        AutoProfiles =
                        [
                            new SettingsProfile
                            {
                                Name = "manual",
                                Condition = "input-type == \"manual-search\"",
                                Download = new SettingsPatch([
                                    new("Search.NecessaryCond.MinBitrate", 192),
                                    new("Search.SearchTimeout", 1500),
                                ]),
                            },
                            new SettingsProfile
                            {
                                Name = "manual-albums",
                                Condition = "input-type == \"manual-search\" && album",
                                Download = new SettingsPatch([new("Search.NecessaryCond.MaxBitrate", 320)]),
                            },
                        ],
                    });
                    break;
                case "presence-away": peer.RaiseUserStatus("Presence Peer", Soulseek.UserPresence.Away); break;
                case "profile-peer-online": peer.RaiseUserStatus("offline-info-peer", Soulseek.UserPresence.Online); break;
                case "terminal-transfer-committed":
                    app.Services.GetRequiredService<EngineStateStore>().NotifyTerminalTransferCommitted();
                    break;
                case "expire-job-previews":
                case "forget-job-previews":
                {
                    // Exercise actual expiry or loss of temporary planning state
                    // through the real commit API, without a clock wait.
                    string previewDatabase = Directory.GetFiles(
                        Path.Combine(temporary, "data", "planning", "job-preview-spools"),
                        "preview.db", SearchOption.AllDirectories).Single();
                    await using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
                    {
                        DataSource = previewDatabase,
                        ForeignKeys = true,
                    }.ToString());
                    await connection.OpenAsync();
                    await using var expire = connection.CreateCommand();
                    expire.CommandText = command == "expire-job-previews"
                        ? "UPDATE job_previews SET expires_at_utc = 0 WHERE state IN ('Ready', 'PartiallyReady');"
                        : "DELETE FROM job_previews WHERE state IN ('Ready', 'PartiallyReady');";
                    await expire.ExecuteNonQueryAsync();
                    break;
                }
                case string prune when prune.StartsWith("prune-search-results:", StringComparison.Ordinal):
                {
                    Guid jobId = Guid.Parse(prune["prune-search-results:".Length..]);
                    var persistence = app.Services.GetRequiredService<Sockseek.Server.Persistence.PersistenceCoordinator>();
                    await persistence.WaitForJobHandoffAsync(jobId, CancellationToken.None)
                        .WaitAsync(TimeSpan.FromSeconds(5));
                    if (app.Services.GetRequiredService<EngineSupervisor>().StateStore.GetJobSummary(jobId) != null
                        || persistence.GetRetiringSearchSource(jobId) != null)
                        throw new InvalidOperationException("Prune only a retired search in this fixture.");
                    await using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
                    {
                        DataSource = SockseekDataPaths.ResolveDatabasePath(Path.Combine(temporary, "data")),
                    }.ToString());
                    await connection.OpenAsync();
                    await using var age = connection.CreateCommand();
                    // Results expire at 30 days; job/submission history remains retained.
                    age.CommandText = "UPDATE jobs SET completed_at_utc = $aged WHERE id = $job;";
                    age.Parameters.AddWithValue("$aged", DateTimeOffset.UtcNow.AddDays(-31).ToUnixTimeMilliseconds());
                    age.Parameters.AddWithValue("$job", jobId);
                    if (await age.ExecuteNonQueryAsync() != 1) throw new InvalidOperationException("Search history was not retained.");
                    var result = await persistence.RunRetentionAsync(CancellationToken.None);
                    if (result.SearchesMarkedPruned != 1 || result.PrunedSearchResults < 1 || result.PrunedJobs != 0)
                        throw new InvalidOperationException("Expected only the target search's raw results to expire.");
                    break;
                }
                case "expire-search-views":
                {
                    // Simulate loss of temporary read state on restart. Accepted
                    // receipts and raw observations remain in durable storage.
                    app.Services.GetRequiredService<Sockseek.Server.Planning.SearchViewCoordinator>()
                        .Cache.Clear();
                    break;
                }
                case "retained-imports":
                {
                    // Seed a page of retained imports, each with its source Extract and generated Song.
                    const int retainedCount = Sockseek.Api.ServerProtocol.DefaultJobPageSize;
                    var persistence = app.Services.GetRequiredService<Sockseek.Server.Persistence.PersistenceCoordinator>();
                    int firstDisplayId = Sockseek.Core.Jobs.JobDisplayIds.Next();
                    Sockseek.Core.Jobs.JobDisplayIds.ContinueAfter(firstDisplayId + retainedCount * 2);
                    await using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
                    {
                        DataSource = SockseekDataPaths.ResolveDatabasePath(Path.Combine(temporary, "data")),
                        ForeignKeys = true,
                    }.ToString());
                    await connection.OpenAsync();
                    await using var insert = connection.CreateCommand();
                    insert.CommandText = """
                        BEGIN;
                        WITH RECURSIVE n(x) AS (SELECT 1 UNION ALL SELECT x + 1 FROM n WHERE x < $count)
                        INSERT INTO submissions(id, submitted_at_utc, specification_schema_version, revision)
                        SELECT upper(printf('51000000-0000-0000-0000-%012x', x)), $created + x, $schema, 1 FROM n;
                        INSERT INTO submission_specifications(submission_id, specification_json)
                        SELECT id, $spec FROM submissions;
                        WITH RECURSIVE n(x) AS (SELECT 1 UNION ALL SELECT x + 1 FROM n WHERE x < $count),
                        entries AS (SELECT x, 0 AS result FROM n UNION ALL SELECT x, 1 FROM n)
                        INSERT INTO jobs (
                            id, workflow_id, submission_id, semantic_role, source_job_id, result_job_id,
                            last_runtime_id, last_sequence, display_id, kind, lifecycle_state, activity_phase,
                            terminal_outcome, skip_reason, cancellation_source, failure_reason,
                            item_name, query_text, source_detail, created_at_utc, updated_at_utc, completed_at_utc,
                            revision, payload_schema_version, payload_json)
                        SELECT upper(printf('%s000000-0000-0000-0000-%012x', CASE result WHEN 0 THEN '52' ELSE '53' END, x)),
                            upper(printf('52000000-0000-0000-0000-%012x', x)),
                            upper(printf('51000000-0000-0000-0000-%012x', x)),
                            CASE result WHEN 0 THEN 'UserRoot' ELSE 'SemanticResult' END,
                            CASE result WHEN 1 THEN upper(printf('52000000-0000-0000-0000-%012x', x)) END,
                            CASE result WHEN 0 THEN upper(printf('53000000-0000-0000-0000-%012x', x)) END,
                            $runtime, x * 2 + result, $first + (x - 1) * 2 + result,
                            CASE result WHEN 0 THEN 'Extract' ELSE 'Song' END,
                            'Terminal', 'None', 'Succeeded', 'None', 'None', 'None',
                            printf('Paging parent %d', x), printf('Paging parent %d', x),
                            CASE result WHEN 0 THEN 'Text import' END,
                            $created + x, $created + x, $created + x,
                            2, 1, CASE result WHEN 0 THEN json_object('Input', 'Fixture song', 'InputType', 'String')
                                ELSE json_object('Query', json_object('Title', printf('Paging parent %d', x)), 'CandidateCount', 1) END
                        FROM entries;
                        COMMIT;
                        """;
                    var specification = Sockseek.Core.Planning.SubmissionSpecification.Create(
                        new Sockseek.Core.Jobs.ExtractJob("Fixture song"), new DownloadSettings());
                    insert.Parameters.AddWithValue("$spec", Sockseek.Core.Planning.SubmissionSpecificationCodec.Serialize(specification));
                    insert.Parameters.AddWithValue("$schema", specification.SchemaVersion);
                    insert.Parameters.AddWithValue("$runtime", persistence.Runtime!.RuntimeId.ToString().ToUpperInvariant());
                    insert.Parameters.AddWithValue("$created", DateTimeOffset.UtcNow.AddMinutes(-5).ToUnixTimeMilliseconds());
                    insert.Parameters.AddWithValue("$first", firstDisplayId);
                    insert.Parameters.AddWithValue("$count", retainedCount);
                    await insert.ExecuteNonQueryAsync();
                    break;
                }
                case "request-upload":
                case "request-queued-upload":
                    var sharing = app.Services.GetRequiredService<DaemonRuntime>().Sharing
                        ?? throw new InvalidOperationException("Sharing is not ready.");
                    var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    void OnSharingReady(Sockseek.Api.SharingStateDto state, Sockseek.Api.UploadRuntimeStateDto _)
                    {
                        if (state.State == Sockseek.Api.DaemonFeatureState.Ready) ready.TrySetResult();
                    }
                    sharing.StateChanged += OnSharingReady;
                    try
                    {
                        OnSharingReady(sharing.GetSharingState(), sharing.GetUploadRuntimeState());
                        await ready.Task.WaitAsync(TimeSpan.FromSeconds(5));
                    }
                    finally { sharing.StateChanged -= OnSharingReady; }
                    await sharing.Adapter.EnqueueUploadAsync("upload-peer", new System.Net.IPEndPoint(System.Net.IPAddress.Loopback, 12345),
                        command == "request-upload" ? @"Public\Album\Uploaded.txt" : @"Public\Album\Queued.txt");
                    break;
                case "fail-next-upload": failNextUpload = true; break;
                case "release-upload": uploadGate.TrySetResult(); break;
                case "music-search": musicSearch = true; break;
                case "showcase":
                {
                    showcase = true;
                    var runtime = app.Services.GetRequiredService<Sockseek.Server.Persistence.PersistenceCoordinator>().Runtime!;
                    await using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
                    {
                        DataSource = SockseekDataPaths.ResolveDatabasePath(Path.Combine(temporary, "data")),
                        ForeignKeys = true,
                    }.ToString());
                    await connection.OpenAsync();
                    await Showcase.SeedHistoryAsync(connection, runtime.RuntimeId.ToString().ToUpperInvariant());
                    break;
                }
                case "staged-conditioned-music-search":
                    conditionedMusicSearch = true;
                    nextSearchBatch = new(TaskCreationOptions.RunContinuationsAsynchronously);
                    finishSearch = new(TaskCreationOptions.RunContinuationsAsynchronously);
                    break;
                case "group-search": groupSearch = true; break;
                case "rich-group-search": richGroupSearch = true; break;
                case "staged-rich-group-search":
                    richGroupSearch = true;
                    nextSearchBatch = new(TaskCreationOptions.RunContinuationsAsynchronously);
                    finishSearch = new(TaskCreationOptions.RunContinuationsAsynchronously);
                    break;
                case "album-group-search": albumGroupSearch = true; break;
                case "mixed-album-group-search": albumGroupSearch = true; mixedAlbumGroupSearch = true; break;
                case "paged-album-group-search": pagedAlbumGroupSearch = true; break;
                case "album-art-search": albumArtSearch = true; break;
                case "bare-filename-search": bareFilenameSearch = true; break;
                case "hold-art-download": artDownloadGate = new(TaskCreationOptions.RunContinuationsAsynchronously); break;
                case "release-art-download": artDownloadGate?.TrySetResult(); break;
                case string wait when wait.StartsWith("wait-job-complete:", StringComparison.Ordinal):
                {
                    Guid jobId = Guid.Parse(wait["wait-job-complete:".Length..]);
                    var jobs = app.Services.GetRequiredService<Sockseek.Server.Persistence.JobReadService>();
                    var events = app.Services.GetRequiredService<ServerEventBroadcaster>();
                    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(120));
                    // Observe the same live/retained state as the UI. Fast skipped
                    // jobs can retire before this command reaches the fixture.
                    await foreach (var update in jobs.ObserveJobsAsync(jobId, [], events, timeout.Token))
                    {
                        if (update.State.Jobs.Any(change => change.JobId == jobId
                            && (change.Lifecycle ?? change.Added?.Lifecycle)?.LifecycleState
                                == Sockseek.Api.JobLifecycleState.Terminal))
                            break;
                    }
                    break;
                }
                case "directory-selection-search": directorySelectionSearch = true; break;
                case "hold-directory-browse": directoryBrowseGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously); break;
                case "fail-next-peer-browse": failNextPeerBrowse = true; break;
                case "release-directory-browse": directoryBrowseGate?.TrySetResult(); directoryBrowseGate = null; break;
                case "staged-search":
                    nextSearchBatch = new(TaskCreationOptions.RunContinuationsAsynchronously);
                    finishSearch = new(TaskCreationOptions.RunContinuationsAsynchronously);
                    break;
                case "empty-search":
                    emptySearch = true;
                    finishSearch = new(TaskCreationOptions.RunContinuationsAsynchronously);
                    break;
                case "next-search-batch": nextSearchBatch?.TrySetResult(); break;
                case "finish-search": finishSearch?.TrySetResult(); break;
                case "wait-search-started":
                    await searchStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
                    Console.WriteLine($"E2E_METRIC search-timeout-ms={peer.LastSearchOptions?.SearchTimeout} response-limit={peer.LastSearchOptions?.ResponseLimit}");
                    break;
                case "hold-download":
                    downloadGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
                    downloadStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
                    break;
                case "wait-download-started": await downloadStarted.Task.WaitAsync(TimeSpan.FromSeconds(30)); break;
                case "report-peer-browses":
                    Console.WriteLine($"E2E_METRIC peer-browses count={Volatile.Read(ref peerBrowseCount)}");
                    break;
                case "release-download": downloadGate?.TrySetResult(); break;
                case "reject-next-download": Interlocked.Exchange(ref rejectNextDownload, 1); break;
                case "incoming-chat":
                    incomingChatId++;
                    peer.RaisePrivateMessage(new Soulseek.PrivateMessageReceivedEventArgs(
                        incomingChatId, DateTime.UtcNow, "Scroll Peer", $"Incoming while reading {incomingChatId}", replayed: false));
                    break;
                case "seed-chat-history":
                case "seed-chat-outage":
                {
                    // Retained-history setup uses the existing domain batch,
                    // rather than hundreds of independently committed HTTP sends.
                    var store = app.Services.GetRequiredService<Sockseek.Server.Persistence.PersistenceCoordinator>().Chat
                        ?? throw new InvalidOperationException("Chat persistence is unavailable.");
                    bool outage = input.Current == "seed-chat-outage";
                    DateTimeOffset started = DateTimeOffset.UtcNow.AddMinutes(-10);
                    await store.AcceptIncomingMessagesAsync(Enumerable.Range(0, 503)
                        .Select(index => (ChatInboundMessage)new PrivateChatInboundMessage(
                            "e2e-local", outage ? "Reconnect Peer" : "History Peer",
                            $"{(outage ? "Offline" : "History")} {index:D3}", 20_000 + index, started.AddSeconds(index)))
                        .ToArray());
                    break;
                }
                case "room-member-away":
                    peer.RaiseUserStatus("neonrain", Soulseek.UserPresence.Away);
                    break;
                case "incoming-room-chat":
                    peer.RaiseRoomMessage(new Soulseek.RoomMessageReceivedEventArgs(
                        "room", "neonrain", "anyone heard the new Broadcast archival release?"));
                    break;
                default: throw new ArgumentException($"Unknown fixture command: {command}");
            }
            Console.WriteLine("E2E_ACK " + command);
        }
        downloadGate?.TrySetCanceled();
        artDownloadGate?.TrySetCanceled();
        uploadGate.TrySetResult();
        nextSearchBatch?.TrySetCanceled();
        finishSearch?.TrySetCanceled();
        await app.StopAsync();
    }
    finally
    {
        SqliteConnection.ClearAllPools();
        // Opt-in offline database inspection, after workload metrics are taken.
        if (Environment.GetEnvironmentVariable("SOCKSEEK_KEEP_FIXTURE") == "1")
            Console.WriteLine("E2E_RETAINED_FIXTURE " + temporary);
        else
            Directory.Delete(temporary, recursive: true);
    }
}

/// <param name="LogFile">The daemon's Debug log, kept outside the scenario's temporary directory so a failed test can attach it.</param>
sealed record ScenarioOptions(bool Uploads, string? LogFile = null);
