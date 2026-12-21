using Sockseek.Core.Snapshots;
using Sockseek.Api;
using System.Text;
using Sockseek.Core.Services;

namespace Tests.EndToEnd
{
    [TestClass]
    public class ProgramTests
    {
        // Regression: --mock-files-dir should expose Soulseek-style remote paths while
        // still copying from local source files. {foldername} must stay the remote
        // album leaf, not a mirrored local filesystem subtree.
        [TestMethod]
        public async Task AlbumDownload_MockFilesDir_FoldernameIsLeafOnly()
        {
            Console.ResetColor();
            Console.OutputEncoding = Encoding.UTF8;

            var musicRoot = Path.Combine(Path.GetTempPath(), "slsk-mock-music-" + Guid.NewGuid());
            var albumDir  = Path.Combine(musicRoot, "Main", "TestArtist", "TestAlbum");
            var outputDir = Path.Combine(Path.GetTempPath(), "slsk-mock-out-" + Guid.NewGuid());
            System.IO.Directory.CreateDirectory(albumDir);
            System.IO.Directory.CreateDirectory(outputDir);

            // Write placeholder mp3 bytes so the downloader can copy actual content
            System.IO.File.WriteAllBytes(Path.Combine(albumDir, "01. TestArtist - Track1.mp3"), TestHelpers.EmptyMp3Bytes);
            System.IO.File.WriteAllBytes(Path.Combine(albumDir, "02. TestArtist - Track2.mp3"), TestHelpers.EmptyMp3Bytes);

            var testClient = LocalFilesSoulseekClient.FromLocalPaths(useTags: false, slowMode: false, albumDir);

            try
            {
                var engineSettings = new EngineSettings { Username = "test_user", Password = "test_pass" };
                var rootSettings = new DownloadSettings();
                rootSettings.Extraction.Input = "TestArtist TestAlbum";
                rootSettings.Extraction.RequestedMode = ExtractionMode.Album;
                rootSettings.Output.ParentDir = outputDir;
                rootSettings.Output.NameFormat = "{foldername}/{filename}";

                var clientManager = TestHelpers.CreateMockClientManager(testClient, engineSettings);
                var app = new DownloadEngine(engineSettings, clientManager);
                app.Enqueue(new ExtractJob(rootSettings.Extraction.Input!, rootSettings.Extraction.InputType), rootSettings);
                app.CompleteEnqueue();
                await app.RunAsync(CancellationToken.None);

                // Files must land directly in outputDir/TestAlbum/, NOT buried inside a
                // full mirrored subtree like outputDir/TestAlbum/Main/TestArtist/TestAlbum/
                var expectedDir = Path.Combine(outputDir, "TestAlbum");
                Assert.IsTrue(System.IO.Directory.Exists(expectedDir),
                    $"Expected output folder '{expectedDir}' does not exist. " +
                    $"Actual tree: {string.Join(", ", System.IO.Directory.GetFiles(outputDir, "*", SearchOption.AllDirectories))}");

                var topLevelFiles = System.IO.Directory.GetFiles(expectedDir, "*", SearchOption.TopDirectoryOnly);
                Assert.IsTrue(topLevelFiles.Any(f => Path.GetFileName(f) == "01. TestArtist - Track1.mp3"),
                    "Track1 must be directly inside TestAlbum/, not in a subdirectory");
                Assert.IsTrue(topLevelFiles.Any(f => Path.GetFileName(f) == "02. TestArtist - Track2.mp3"),
                    "Track2 must be directly inside TestAlbum/, not in a subdirectory");
            }
            finally
            {
                if (System.IO.Directory.Exists(musicRoot)) System.IO.Directory.Delete(musicRoot, true);
                if (System.IO.Directory.Exists(outputDir)) System.IO.Directory.Delete(outputDir, true);
            }
        }

        [TestMethod]
        public async Task SingleSong_WritePlaylist_GeneratesCorrectM3uFile()
        {
            Console.ResetColor();
            Console.OutputEncoding = System.Text.Encoding.UTF8;

            var musicRoot = Path.Combine(Path.GetTempPath(), "slsk-playlist-test-music-" + Guid.NewGuid());
            var outputDir = Path.Combine(Path.GetTempPath(), "slsk-playlist-test-out-" + Guid.NewGuid());
            System.IO.Directory.CreateDirectory(musicRoot);
            System.IO.Directory.CreateDirectory(outputDir);

            System.IO.File.WriteAllBytes(Path.Combine(musicRoot, "02. Electric Light Orchestra - Twilight.flac"), TestHelpers.EmptyMp3Bytes);

            var testClient = LocalFilesSoulseekClient.FromLocalPaths(useTags: false, slowMode: false, musicRoot);

            try
            {
                var engineSettings = new EngineSettings { Username = "test_user", Password = "test_pass" };
                var rootSettings = new DownloadSettings();
                rootSettings.Extraction.Input = "electric light orchestra twilight";
                rootSettings.Extraction.RequestedMode = ExtractionMode.Song;
                rootSettings.Output.ParentDir = outputDir;
                rootSettings.Output.WritePlaylist = true;

                var clientManager = TestHelpers.CreateMockClientManager(testClient, engineSettings);
                var app = new DownloadEngine(engineSettings, clientManager);
                
                // This mimics the CLI: enqueue an ExtractJob which will yield a bare SongJob
                app.Enqueue(new ExtractJob(rootSettings.Extraction.Input!, rootSettings.Extraction.InputType), rootSettings);
                app.CompleteEnqueue();
                
                await app.RunAsync(CancellationToken.None);

                // Find the playlist file
                string expectedPlaylistName = "_electric light orchestra twilight.m3u8";
                string playlistPath = Path.Combine(outputDir, expectedPlaylistName);
                
                Assert.IsTrue(System.IO.File.Exists(playlistPath), $"Playlist file was not created at {playlistPath}");
                
                var lines = System.IO.File.ReadAllLines(playlistPath);
                Assert.AreEqual(1, lines.Length, "Playlist should contain exactly one track line.");
                Assert.AreEqual("02. Electric Light Orchestra - Twilight.flac", lines[0].Replace('\\', '/'), "Playlist should contain the correct relative file path.");
            }
            finally
            {
                if (System.IO.Directory.Exists(musicRoot)) System.IO.Directory.Delete(musicRoot, true);
                if (System.IO.Directory.Exists(outputDir)) System.IO.Directory.Delete(outputDir, true);
            }
        }

        [TestMethod]
        public async Task SingleSong_WriteIndex_GeneratesCorrectIndexFile()
        {
            Console.ResetColor();
            Console.OutputEncoding = System.Text.Encoding.UTF8;

            var musicRoot = Path.Combine(Path.GetTempPath(), "slsk-index-test-music-" + Guid.NewGuid());
            var outputDir = Path.Combine(Path.GetTempPath(), "slsk-index-test-out-" + Guid.NewGuid());
            System.IO.Directory.CreateDirectory(musicRoot);
            System.IO.Directory.CreateDirectory(outputDir);

            System.IO.File.WriteAllBytes(Path.Combine(musicRoot, "01. Test Artist - Test Title.mp3"), TestHelpers.EmptyMp3Bytes);

            var testClient = LocalFilesSoulseekClient.FromLocalPaths(useTags: false, slowMode: false, musicRoot);

            try
            {
                var engineSettings = new EngineSettings { Username = "test_user", Password = "test_pass" };
                var rootSettings = new DownloadSettings();
                rootSettings.Extraction.Input = "Test Artist - Test Title";
                rootSettings.Extraction.RequestedMode = ExtractionMode.Song;
                rootSettings.Output.ParentDir = outputDir;
                rootSettings.Output.WriteIndex = true;
                rootSettings.Output.IndexFilePath = Path.Combine(outputDir, "_index.csv"); // Force fixed path to simplify asserting

                var clientManager = TestHelpers.CreateMockClientManager(testClient, engineSettings);
                var app = new DownloadEngine(engineSettings, clientManager);
                
                // This mimics the CLI: enqueue an ExtractJob which will yield a bare SongJob
                app.Enqueue(new ExtractJob(rootSettings.Extraction.Input!, rootSettings.Extraction.InputType), rootSettings);
                app.CompleteEnqueue();
                
                await app.RunAsync(CancellationToken.None);

                string indexPath = Path.Combine(outputDir, "_index.csv");
                
                Assert.IsTrue(System.IO.File.Exists(indexPath), $"Index file was not created at {indexPath}");
                
                var lines = System.IO.File.ReadAllLines(indexPath);
                Assert.IsTrue(lines.Length >= 2, "Index should contain at least a header and one track line.");
                Assert.AreEqual("filepath,artist,album,title,length,tracktype,state,failurereason", lines[0]);
                
                // We expect a line like: ./01. Test Artist - Test Title.mp3,Test Artist,,Test Title,-1,0,1,0
                // Tracktype=0 (Song), State=1 (Done), FailureReason=0 (None)
                Assert.IsTrue(lines[1].StartsWith("./01. Test Artist - Test Title.mp3,Test Artist,,Test Title,"), $"Unexpected index line format: {lines[1]}");
                Assert.IsTrue(lines[1].EndsWith(",0,1,0"), $"Unexpected state/failure reason in index line: {lines[1]}");
            }
            finally
            {
                if (System.IO.Directory.Exists(musicRoot)) System.IO.Directory.Delete(musicRoot, true);
                if (System.IO.Directory.Exists(outputDir)) System.IO.Directory.Delete(outputDir, true);
            }
        }

        // A CSV's songs go in a folder named after it; a name format decides the layout by itself.
        [TestMethod]
        [DataRow(null, "tracks_to_download/Test Artist - First Track.mp3", "Test Artist - First Track.mp3")]
        [DataRow("Custom/{sartist} - {stitle}", "Custom/Test Artist - First Track.mp3", "tracks_to_download/Custom/Test Artist - First Track.mp3")]
        public async Task CsvSongList_UsesCsvNamedFolderUnlessNameFormatted(string? nameFormat, string expected, string unexpected)
        {
            var tempRoot = Path.Combine(Path.GetTempPath(), "slsk-csv-folder-" + Guid.NewGuid());
            var musicRoot = Path.Combine(tempRoot, "music");
            var outputDir = Path.Combine(tempRoot, "out");
            var sourceDir = Path.Combine(tempRoot, "source");
            Directory.CreateDirectory(musicRoot);
            Directory.CreateDirectory(outputDir);
            Directory.CreateDirectory(sourceDir);

            var csvPath = Path.Combine(sourceDir, "tracks_to_download.csv");
            File.WriteAllText(csvPath, "artist,title\nTest Artist,First Track\n");
            File.WriteAllBytes(Path.Combine(musicRoot, "Test Artist - First Track.mp3"), TestHelpers.EmptyMp3Bytes);

            try
            {
                var engineSettings = new EngineSettings { Username = "test_user", Password = "test_pass" };
                var settings = new DownloadSettings();
                settings.Extraction.Input = csvPath;
                settings.Output.ParentDir = outputDir;
                if (nameFormat != null) settings.Output.NameFormat = nameFormat;

                var client = LocalFilesSoulseekClient.FromLocalPaths(useTags: false, slowMode: false, musicRoot);
                var app = new DownloadEngine(engineSettings, TestHelpers.CreateMockClientManager(client, engineSettings));
                app.Enqueue(new ExtractJob(csvPath, InputType.None), settings);
                app.CompleteEnqueue();

                await app.RunAsync(CancellationToken.None);

                var tree = string.Join("\n", Directory.GetFiles(outputDir, "*", SearchOption.AllDirectories)
                    .Select(path => Path.GetRelativePath(outputDir, path)));
                Assert.IsTrue(File.Exists(Path.Combine(outputDir, expected)), $"Expected the song at '{expected}'. Actual tree:\n{tree}");
                Assert.IsFalse(File.Exists(Path.Combine(outputDir, unexpected)), $"The song should not be at '{unexpected}'.");
            }
            finally
            {
                if (Directory.Exists(tempRoot))
                    Directory.Delete(tempRoot, true);
            }
        }

        [TestMethod]
        public async Task Song_WhoseEveryResultIsRejected_ReportsWhichConditionsRejectedThem()
        {
            var outputDir = Path.Combine(Path.GetTempPath(), "slsk-rejections-" + Guid.NewGuid());
            Directory.CreateDirectory(outputDir);
            var settings = new DownloadSettings();
            settings.Output.ParentDir = outputDir;
            settings.Output.WriteIndex = false;
            settings.Search.NecessaryCond.Formats = ["flac"];
            settings.Search.NecessaryCond.MinBitrate = 900;
            var response = new Soulseek.SearchResponse("user", 1, true, 100, 0, [
                TestHelpers.CreateSlFile(@"Music\Test Artist - First Track.mp3", size: 10_000),
                TestHelpers.CreateSlFile(@"Music\Test Artist - First Track (live).mp3", size: 10_000),
                TestHelpers.CreateSlFile(@"Music\Test Artist - First Track.flac", bitrate: 500, size: 10_000),
            ]);

            try
            {
                var engineSettings = new EngineSettings { Username = "test_user", Password = "test_pass" };
                var app = new DownloadEngine(engineSettings,
                    TestHelpers.CreateMockClientManager(new ClientTests.MockSoulseekClient([response]), engineSettings));
                var song = new SongJob(new SongQuery { Artist = "Test Artist", Title = "First Track" });
                app.Enqueue(song, settings);
                app.CompleteEnqueue();

                await app.RunAsync(CancellationToken.None);

                // Results existed, so this is not "no search results".
                Assert.AreEqual(JobFailureReason.NoMatchingResults, song.FailureReason);
                var payload = (SongJobSnapshotPayload)CoreSnapshotFactory.CreateJob(song, 0).Payload!;
                CollectionAssert.AreEqual(
                    new[] { new ResultRejectionCount(ResultRejection.Format, 2), new ResultRejectionCount(ResultRejection.Bitrate, 1) },
                    payload.Rejections!.ToArray());
            }
            finally
            {
                if (Directory.Exists(outputDir)) Directory.Delete(outputDir, true);
            }
        }

        [TestMethod]
        [DataRow("aiff")]
        [DataRow("pdf")]
        [DataRow("xyz")]
        public async Task CsvSongList_NameFormat_FinalizesAndIndexesArbitraryRequestedFormat(string extension)
        {
            var tempRoot = Path.Combine(Path.GetTempPath(), "slsk-csv-generic-format-" + Guid.NewGuid());
            var outputDir = Path.Combine(tempRoot, "out");
            var sourceDir = Path.Combine(tempRoot, "source");
            Directory.CreateDirectory(outputDir);
            Directory.CreateDirectory(sourceDir);

            var csvPath = Path.Combine(sourceDir, "tracks.csv");
            var indexPath = Path.Combine(outputDir, "_index.csv");
            File.WriteAllText(csvPath, "artist,title\nTest Artist,First Track\n");

            DownloadSettings CreateSettings()
            {
                var settings = new DownloadSettings();
                settings.Extraction.Input = csvPath;
                settings.Extraction.InputType = InputType.CSV;
                settings.Output.ParentDir = outputDir;
                settings.Output.NameFormat = "Completed/{artist|filename}";
                settings.Output.WriteIndex = true;
                settings.Output.IndexFilePath = indexPath;
                settings.Search.NecessaryCond.Formats = [extension];
                return settings;
            }

            var remoteFile = TestHelpers.CreateSlFile($@"Music\Test Artist - First Track.{extension}", size: 10_000);
            var response = new Soulseek.SearchResponse("user", 1, true, 100, 0, [remoteFile]);

            try
            {
                var engineSettings = new EngineSettings { Username = "test_user", Password = "test_pass" };
                var firstClient = new ClientTests.MockSoulseekClient([response]);
                var firstApp = new DownloadEngine(
                    engineSettings,
                    TestHelpers.CreateMockClientManager(firstClient, engineSettings));
                firstApp.Enqueue(new ExtractJob(csvPath, InputType.CSV), CreateSettings());
                firstApp.CompleteEnqueue();

                await firstApp.RunAsync(CancellationToken.None);

                var firstSong = firstApp.Queue.AllSongs().Single();
                var expectedPath = Path.Combine(outputDir, "Completed", $"Test Artist - First Track.{extension}");
                Assert.AreEqual(JobTerminalOutcome.Succeeded, firstSong.TerminalOutcome);
                Assert.IsTrue(File.Exists(expectedPath), $"Expected finalized output at '{expectedPath}'.");
                Assert.AreEqual(Path.GetFullPath(expectedPath), Path.GetFullPath(firstSong.DownloadPath!));
                Assert.IsFalse(
                    Directory.Exists(Path.Combine(outputDir, ".sockseek-staging")),
                    "A completely empty staging root should be removed at the end of the run.");
                Assert.AreEqual(1, firstClient.DownloadCallCount);

                var secondClient = new ClientTests.MockSoulseekClient([response]);
                var secondApp = new DownloadEngine(
                    engineSettings,
                    TestHelpers.CreateMockClientManager(secondClient, engineSettings));
                secondApp.Enqueue(new ExtractJob(csvPath, InputType.CSV), CreateSettings());
                secondApp.CompleteEnqueue();

                await secondApp.RunAsync(CancellationToken.None);

                var secondSong = secondApp.Queue.AllSongs().Single();
                Assert.AreEqual(0, secondClient.DownloadCallCount, "The persisted index should prevent a second download.");
                Assert.IsTrue(secondSong.IsSkippedAlreadyExists);
                Assert.AreEqual(Path.GetFullPath(expectedPath), Path.GetFullPath(secondSong.DownloadPath!));
            }
            finally
            {
                if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, true);
            }
        }

        [TestMethod]
        public async Task CsvAlbumList_DefaultOutputDir_DownloadsAlbumInsideCsvNamedFolder()
        {
            var tempRoot = Path.Combine(Path.GetTempPath(), "slsk-csv-album-list-folder-" + Guid.NewGuid());
            var musicRoot = Path.Combine(tempRoot, "music");
            var albumRoot = Path.Combine(musicRoot, "Test Artist", "Test Album");
            var outputDir = Path.Combine(tempRoot, "out");
            var sourceDir = Path.Combine(tempRoot, "source");
            Directory.CreateDirectory(albumRoot);
            Directory.CreateDirectory(outputDir);
            Directory.CreateDirectory(sourceDir);

            var csvPath = Path.Combine(sourceDir, "albums_to_download.csv");
            File.WriteAllText(csvPath, "artist,title,album\nTest Artist,,Test Album\n");
            File.WriteAllBytes(Path.Combine(albumRoot, "01. Test Artist - First Track.mp3"), TestHelpers.EmptyMp3Bytes);
            File.WriteAllBytes(Path.Combine(albumRoot, "02. Test Artist - Second Track.mp3"), TestHelpers.EmptyMp3Bytes);

            try
            {
                var engineSettings = new EngineSettings { Username = "test_user", Password = "test_pass" };
                var settings = new DownloadSettings();
                settings.Extraction.Input = csvPath;
                settings.Output.ParentDir = outputDir;

                var client = LocalFilesSoulseekClient.FromLocalPaths(useTags: false, slowMode: false, musicRoot);
                var app = new DownloadEngine(engineSettings, TestHelpers.CreateMockClientManager(client, engineSettings));
                app.Enqueue(new ExtractJob(csvPath, InputType.None), settings);
                app.CompleteEnqueue();

                await app.RunAsync(CancellationToken.None);

                var expectedPath = Path.Combine(outputDir, "albums_to_download", "Test Album", "01. Test Artist - First Track.mp3");
                var oldPath = Path.Combine(outputDir, "Test Album", "01. Test Artist - First Track.mp3");
                var tree = string.Join("\n", Directory.GetFiles(outputDir, "*", SearchOption.AllDirectories)
                    .Select(path => Path.GetRelativePath(outputDir, path)));

                Assert.IsTrue(File.Exists(expectedPath), $"Expected CSV album track at '{expectedPath}'. Actual tree:\n{tree}");
                Assert.IsFalse(File.Exists(oldPath), "CSV album downloads should not skip the CSV default folder.");
            }
            finally
            {
                if (Directory.Exists(tempRoot))
                    Directory.Delete(tempRoot, true);
            }
        }

        [TestMethod]
        public async Task NestedMixedLists_ShareOutputHierarchyAndSkipCompletedWorkOnRerun()
        {
            var tempRoot = Path.Combine(Path.GetTempPath(), "slsk-nested-list-folder-" + Guid.NewGuid());
            var sourceDir = Path.Combine(tempRoot, "source");
            var musicRoot = Path.Combine(tempRoot, "music");
            var outputDir = Path.Combine(tempRoot, "out");
            Directory.CreateDirectory(sourceDir);
            Directory.CreateDirectory(musicRoot);
            Directory.CreateDirectory(outputDir);
            try
            {
                var csvPath = Path.Combine(sourceDir, "songs.csv");
                var listPath = Path.Combine(sourceDir, "wishlist.txt");
                var remoteFolder = Path.Combine(musicRoot, "Selected");
                var nestedFolder = Path.Combine(remoteFolder, "Nested");
                Directory.CreateDirectory(nestedFolder);
                var remoteFile = Path.Combine(musicRoot, "readme.txt");
                await File.WriteAllBytesAsync(remoteFile, [1, 2, 3]);
                await File.WriteAllBytesAsync(Path.Combine(nestedFolder, "file.bin"), [4, 5, 6]);
                await File.WriteAllBytesAsync(Path.Combine(musicRoot, "Test Artist - First Song.mp3"), TestHelpers.EmptyMp3Bytes);
                await File.WriteAllTextAsync(csvPath, "artist,title\nTest Artist,First Song\n");
                await File.WriteAllTextAsync(listPath, $"\"{csvPath}\"\n\"slsk://local/{remoteFile}\"\n\"slsk://local/{remoteFolder}/\"\n");

                var engineSettings = new EngineSettings { Username = "test_user", Password = "test_pass" };
                var settings = new DownloadSettings { Output = { ParentDir = outputDir } };
                for (int run = 0; run < 2; run++)
                {
                    var client = Tests.ClientTests.MockSoulseekClient.FromLocalPaths(useTags: false, musicRoot);
                    await using var app = new DownloadEngine(engineSettings, TestHelpers.CreateMockClientManager(client, engineSettings));
                    app.Enqueue(new JobList("batch", [new ExtractJob(listPath, InputType.List)]), settings);
                    app.CompleteEnqueue();
                    await app.RunAsync(CancellationToken.None);
                    Assert.AreEqual(run == 0 ? 3 : 0, client.DownloadCallCount);
                    Assert.AreEqual(1, client.BrowseCallCount);
                }

                string[] expected = [Path.Combine("batch", "wishlist", "songs", "Test Artist - First Song.mp3"),
                    Path.Combine("batch", "wishlist", "readme.txt"),
                    Path.Combine("batch", "wishlist", "Selected", "Nested", "file.bin")];
                var outputs = Directory.GetFiles(outputDir, "*", SearchOption.AllDirectories)
                    .Where(path => Path.GetFileName(path) != "_index.csv")
                    .Select(path => Path.GetRelativePath(outputDir, path)).ToArray();
                CollectionAssert.AreEquivalent(expected, outputs);
                CollectionAssert.AreEqual(new byte[] { 1, 2, 3 }, File.ReadAllBytes(Path.Combine(outputDir, expected[1])));
                CollectionAssert.AreEqual(new byte[] { 4, 5, 6 }, File.ReadAllBytes(Path.Combine(outputDir, expected[2])));
            }
            finally { Directory.Delete(tempRoot, recursive: true); }
        }

        [TestMethod]
        public async Task NestedListCsv_AutoIndex_SkipsExistingItemsOnRerun()
        {
            Console.ResetColor();
            Console.OutputEncoding = Encoding.UTF8;

            var tempRoot  = Path.Combine(Path.GetTempPath(), "slsk-nested-index-" + Guid.NewGuid());
            var sourceDir = Path.Combine(tempRoot, "src");
            var musicRoot = Path.Combine(tempRoot, "music");
            var outputDir = Path.Combine(tempRoot, "out");
            Directory.CreateDirectory(sourceDir);
            Directory.CreateDirectory(musicRoot);
            Directory.CreateDirectory(outputDir);

            var csvPath = Path.Combine(sourceDir, "songs.csv");
            var listPath = Path.Combine(sourceDir, "list.txt");

            File.WriteAllText(csvPath, "artist,title\nTest Artist,First Song\nTest Artist,Second Song\n");
            File.WriteAllText(listPath, $"\"{csvPath}\"\n");
            File.WriteAllBytes(Path.Combine(musicRoot, "Test Artist - First Song.mp3"), TestHelpers.EmptyMp3Bytes);
            File.WriteAllBytes(Path.Combine(musicRoot, "Test Artist - Second Song.mp3"), TestHelpers.EmptyMp3Bytes);

            var engineSettings = new EngineSettings { Username = "test_user", Password = "test_pass" };
            var settings = new DownloadSettings();
            settings.Extraction.Input = listPath;
            settings.Extraction.InputType = InputType.List;
            settings.Output.ParentDir = outputDir;
            settings.Output.NameFormat = "{filename}";

            async Task RunAsync(LocalFilesSoulseekClient client)
            {
                var app = new DownloadEngine(engineSettings, TestHelpers.CreateMockClientManager(client, engineSettings));
                app.Enqueue(new ExtractJob(listPath, InputType.List), settings);
                app.CompleteEnqueue();
                await app.RunAsync(CancellationToken.None);
            }

            try
            {
                await RunAsync(LocalFilesSoulseekClient.FromLocalPaths(useTags: false, slowMode: false, musicRoot));

                var listIndexPath = Path.Combine(outputDir, "list", "_index.csv");
                var csvIndexPath = Path.Combine(outputDir, "list", "songs", "_index.csv");
                Assert.IsTrue(File.Exists(listIndexPath), "The outer list should auto-create an index file.");
                Assert.IsTrue(File.Exists(csvIndexPath), "The nested CSV should auto-create an index file.");

                var firstRunCsvIndex = File.ReadAllLines(csvIndexPath).Where(line => line.Length > 0).ToArray();
                Assert.AreEqual("filepath,artist,album,title,length,tracktype,state,failurereason", firstRunCsvIndex[0]);
                Assert.AreEqual(3, firstRunCsvIndex.Length, string.Join("\n", firstRunCsvIndex));
                Assert.IsTrue(firstRunCsvIndex.Any(line => line.Contains(",Test Artist,,First Song,") && line.EndsWith(",0,1,0")),
                    string.Join("\n", firstRunCsvIndex));
                Assert.IsTrue(firstRunCsvIndex.Any(line => line.Contains(",Test Artist,,Second Song,") && line.EndsWith(",0,1,0")),
                    string.Join("\n", firstRunCsvIndex));

                var downloadedBeforeRerun = Directory.GetFiles(outputDir, "*.mp3", SearchOption.AllDirectories);
                Assert.AreEqual(2, downloadedBeforeRerun.Length, string.Join("\n", downloadedBeforeRerun));

                await RunAsync(LocalFilesSoulseekClient.FromLocalPaths(useTags: false, slowMode: false, failDownloads: 10, musicRoot));

                var secondRunCsvIndex = File.ReadAllLines(csvIndexPath).Where(line => line.Length > 0).ToArray();
                Assert.AreEqual(3, secondRunCsvIndex.Length, string.Join("\n", secondRunCsvIndex));
                Assert.IsTrue(secondRunCsvIndex.Any(line => line.Contains(",Test Artist,,First Song,") && line.EndsWith(",0,3,0")),
                    string.Join("\n", secondRunCsvIndex));
                Assert.IsTrue(secondRunCsvIndex.Any(line => line.Contains(",Test Artist,,Second Song,") && line.EndsWith(",0,3,0")),
                    string.Join("\n", secondRunCsvIndex));

                var downloadedAfterRerun = Directory.GetFiles(outputDir, "*.mp3", SearchOption.AllDirectories);
                Assert.AreEqual(2, downloadedAfterRerun.Length, "The rerun should skip existing indexed tracks instead of downloading again.");
            }
            finally
            {
                if (Directory.Exists(tempRoot))
                    Directory.Delete(tempRoot, true);
            }
        }

        [TestMethod]
        public async Task SingleSong_WriteIndex_UsesNameFormattedPath()
        {
            var musicRoot = Path.Combine(Path.GetTempPath(), "slsk-index-song-format-music-" + Guid.NewGuid());
            var outputDir = Path.Combine(Path.GetTempPath(), "slsk-index-song-format-out-" + Guid.NewGuid());
            Directory.CreateDirectory(musicRoot);
            Directory.CreateDirectory(outputDir);

            File.WriteAllBytes(Path.Combine(musicRoot, "01. Test Artist - Test Title.mp3"), TestHelpers.EmptyMp3Bytes);
            var testClient = LocalFilesSoulseekClient.FromLocalPaths(useTags: false, slowMode: false, musicRoot);

            try
            {
                var engineSettings = new EngineSettings { Username = "test_user", Password = "test_pass" };
                var settings = new DownloadSettings();
                settings.Extraction.Input = "Test Artist - Test Title";
                settings.Extraction.RequestedMode = ExtractionMode.Song;
                settings.Output.ParentDir = outputDir;
                settings.Output.NameFormat = "Renamed/{sartist} - {stitle}";
                settings.Output.WriteIndex = true;
                settings.Output.IndexFilePath = Path.Combine(outputDir, "_index.csv");

                var app = new DownloadEngine(engineSettings, TestHelpers.CreateMockClientManager(testClient, engineSettings));
                app.Enqueue(new ExtractJob(settings.Extraction.Input!, settings.Extraction.InputType), settings);
                app.CompleteEnqueue();

                await app.RunAsync(CancellationToken.None);

                var lines = File.ReadAllLines(settings.Output.IndexFilePath);
                Assert.AreEqual("filepath,artist,album,title,length,tracktype,state,failurereason", lines[0]);
                var normalizedLines = lines.Select(line => line.Replace('\\', '/')).ToList();
                Assert.IsTrue(normalizedLines.Any(line => line.StartsWith("./Renamed/Test Artist - Test Title.mp3,Test Artist,,Test Title,")
                    && line.EndsWith(",0,1,0")), string.Join("\n", lines));
            }
            finally
            {
                if (Directory.Exists(musicRoot)) Directory.Delete(musicRoot, true);
                if (Directory.Exists(outputDir)) Directory.Delete(outputDir, true);
            }
        }

        [TestMethod]
        public async Task AutoProfile_AlbumRequiredFormat_IsAppliedDuringRuntimeSearch()
        {
            var outputDir = Path.Combine(Path.GetTempPath(), "slsk-auto-profile-format-out-" + Guid.NewGuid());
            var autoOutDir = Path.Combine(outputDir, "auto-out");
            Directory.CreateDirectory(outputDir);

            var mp3 = TestHelpers.CreateSlFile(@"Music\Artist\Album\01. Artist - Song.mp3", length: 180);
            var response = new Soulseek.SearchResponse("user1", 1, true, 100, 0, [mp3]);
            var testClient = new ClientTests.MockSoulseekClient([response]);

            try
            {
                var eng = new EngineSettings { Username = "u", Password = "p" };
                var rootSettings = new DownloadSettings();
                rootSettings.Output.ParentDir = outputDir;
                rootSettings.Search.NoBrowseFolder = true;

                var autoProfile = new SettingsProfile
                {
                    Name = "album-ogg",
                    Condition = "album",
                    Download = new SettingsPatch([
                        new("Output.ParentDir", autoOutDir),
                        new("Search.NecessaryCond.Formats", new[] { "ogg" }),
                    ]),
                };

                var resolver = new ProfileJobSettingsResolver(
                    rootSettings,
                    defaultProfile: null,
                    autoProfiles: [autoProfile],
                    namedProfiles: [],
                    cliProfile: null);

                var album = new AlbumJob(new AlbumQuery { Artist = "Artist", Album = "Album" });
                var app = new DownloadEngine(eng, TestHelpers.CreateMockClientManager(testClient, eng), resolver);
                app.Enqueue(album, rootSettings);
                app.CompleteEnqueue();

                await app.RunAsync(CancellationToken.None);

                CollectionAssert.Contains(album.Config.AppliedAutoProfiles.ToList(), "album-ogg");
                CollectionAssert.AreEqual(new[] { "ogg" }, album.Config.Search.NecessaryCond.Formats);
                Assert.AreEqual(autoOutDir, album.Config.Output.ParentDir);
                Assert.IsTrue(album.IsUnsuccessfulTerminal, "The MP3-only folder must not download when an auto profile requires OGG.");
                Assert.AreEqual(JobFailureReason.NoMatchingResults, album.FailureReason);
                var rejections = ((AlbumJobSnapshotPayload)CoreSnapshotFactory.CreateJob(album, 0).Payload!).Rejections;
                CollectionAssert.AreEqual(new[] { new ResultRejectionCount(ResultRejection.FolderQuality, 1) }, rejections!.ToArray());
                Assert.AreEqual(0, Directory.GetFiles(outputDir, "*", SearchOption.AllDirectories).Count(Utils.IsMusicFile));
            }
            finally
            {
                if (Directory.Exists(outputDir)) Directory.Delete(outputDir, true);
            }
        }

        [TestMethod]
        public async Task AutoProfile_AutoDetectedInputTypeAndConcreteMode_MatchExtractedChild()
        {
            string csvPath = Path.Combine(Path.GetTempPath(), "slsk-auto-profile-input-type-" + Guid.NewGuid() + ".csv");
            await File.WriteAllTextAsync(csvPath, "artist,title\nTest Artist,Test Track\n");

            try
            {
                var eng = new EngineSettings { Username = "u", Password = "p" };
                var rootSettings = new DownloadSettings();
                rootSettings.Extraction.Input = csvPath;

                var autoProfile = new SettingsProfile
                {
                    Name = "csv-song",
                    Condition = "input-type == \"csv\" && download-mode == \"song\"",
                    Download = new SettingsPatch([new("Search.MaxStaleTime", 4242)]),
                };

                var resolver = new ProfileJobSettingsResolver(
                    rootSettings,
                    defaultProfile: null,
                    autoProfiles: [autoProfile],
                    namedProfiles: [],
                    cliProfile: null);

                var extract = new ExtractJob(csvPath, InputType.None);
                var app = new DownloadEngine(
                    eng,
                    TestHelpers.CreateMockClientManager(new ClientTests.MockSoulseekClient([]), eng),
                    resolver);
                app.Enqueue(extract, rootSettings);
                app.CompleteEnqueue();

                await app.RunAsync(CancellationToken.None);

                Assert.AreEqual(InputType.CSV, extract.InputType);
                Assert.AreEqual(InputType.CSV, extract.Config.Extraction.InputType);
                Assert.IsNotNull(extract.Result);
                var song = extract.Result is JobList list
                    ? list.Jobs.OfType<SongJob>().Single()
                    : (SongJob)extract.Result;
                CollectionAssert.Contains(song.Config.AppliedAutoProfiles.ToList(), "csv-song");
                Assert.AreEqual(4242, song.Config.Search.MaxStaleTime);
            }
            finally
            {
                if (File.Exists(csvPath))
                    File.Delete(csvPath);
            }
        }

        [TestMethod]
        public async Task AutoProfile_ListAlbumLines_LogsNewProfilesOnceAndDebugSummary()
        {
            var listPath = Path.Combine(Path.GetTempPath(), "slsk-auto-profile-list-" + Guid.NewGuid() + ".txt");
            await File.WriteAllLinesAsync(listPath,
            [
                "a:\"Artist One - Album One\"",
                "a:\"Artist Two - Album Two\"",
            ]);

            try
            {
                var eng = new EngineSettings { Username = "u", Password = "p" };
                var rootSettings = new DownloadSettings();
                rootSettings.Extraction.RequestedMode = ExtractionMode.Album;
                rootSettings.Search.NoBrowseFolder = true;

                var autoProfile = new SettingsProfile
                {
                    Name = "album-profile",
                    Condition = "album",
                    Download = SettingsPatch.Empty,
                };

                var resolver = new ProfileJobSettingsResolver(
                    rootSettings,
                    defaultProfile: null,
                    autoProfiles: [autoProfile],
                    namedProfiles: [],
                    cliProfile: null);

                var messages = new List<(string Scope, LogLevel Level, string Message)>();
                var app = new DownloadEngine(eng, TestHelpers.CreateMockClientManager(new ClientTests.MockSoulseekClient([]), eng), resolver);
                app.Events.JobMessage += change => messages.Add(("job", change.Level, change.Message));
                app.Events.WorkflowMessage += change => messages.Add(("workflow", change.Level, change.Message));
                app.Enqueue(new ExtractJob(listPath, InputType.List), rootSettings);
                app.CompleteEnqueue();

                await app.RunAsync(CancellationToken.None);

                var activeMessages = messages
                    .Where(x => x.Scope == "workflow" && x.Level == LogLevel.Information && x.Message.Contains("Auto profiles active"))
                    .Select(x => x.Message)
                    .ToList();
                var allMessages = string.Join("\n", messages.Select(x => $"{x.Scope} {x.Level}: {x.Message}"));
                Assert.AreEqual(1, activeMessages.Count, allMessages);
                Assert.AreEqual("Auto profiles active: album-profile", activeMessages[0]);

                var debugTriggerMessages = messages
                    .Where(x => x.Scope == "job" && x.Level == LogLevel.Debug && x.Message.Contains("Auto profiles active"))
                    .Select(x => x.Message)
                    .ToList();
                Assert.AreEqual(1, debugTriggerMessages.Count, allMessages);
                Assert.AreEqual("Auto profiles active: album-profile", debugTriggerMessages[0]);

                var summaryMessages = messages
                    .Where(x => x.Scope == "workflow" && x.Level == LogLevel.Debug && x.Message.Contains("Auto profiles applied"))
                    .Select(x => x.Message)
                    .ToList();
                Assert.AreEqual(1, summaryMessages.Count, allMessages);
                Assert.AreEqual("Auto profiles applied: album-profile (2 albums)", summaryMessages[0]);
            }
            finally
            {
                if (File.Exists(listPath)) File.Delete(listPath);
            }
        }

        [TestMethod]
        public async Task AlbumDownload_WriteIndex_UsesNameFormattedAlbumPath()
        {
            var outputDir = Path.Combine(Path.GetTempPath(), "slsk-index-album-format-out-" + Guid.NewGuid());
            Directory.CreateDirectory(outputDir);

            var response = new Soulseek.SearchResponse(
                username: "user",
                token: 1,
                hasFreeUploadSlot: true,
                uploadSpeed: 100_000,
                queueLength: 0,
                fileList:
                [
                    TestHelpers.CreateSlFile(@"Music\Test Artist\Test Album\01. Test Artist - First.mp3", length: 180),
                    TestHelpers.CreateSlFile(@"Music\Test Artist\Test Album\02. Test Artist - Second.mp3", length: 181),
                ]);
            var testClient = new ClientTests.MockSoulseekClient([response]);

            try
            {
                var engineSettings = new EngineSettings { Username = "test_user", Password = "test_pass" };
                var settings = new DownloadSettings();
                settings.Extraction.Input = "artist=Test Artist, album=Test Album";
                settings.Extraction.RequestedMode = ExtractionMode.Album;
                settings.Search.NoBrowseFolder = true;
                settings.Output.ParentDir = outputDir;
                settings.Output.NameFormat = "Renamed/{foldername}/{filename}";
                settings.Output.WriteIndex = true;
                settings.Output.IndexFilePath = Path.Combine(outputDir, "_index.csv");

                var app = new DownloadEngine(engineSettings, TestHelpers.CreateMockClientManager(testClient, engineSettings));
                app.Enqueue(new ExtractJob(settings.Extraction.Input!, settings.Extraction.InputType), settings);
                app.CompleteEnqueue();

                await app.RunAsync(CancellationToken.None);

                var lines = File.ReadAllLines(settings.Output.IndexFilePath);
                Assert.AreEqual("filepath,artist,album,title,length,tracktype,state,failurereason", lines[0]);
                var normalizedLines = lines.Select(line => line.Replace('\\', '/')).ToList();
                Assert.IsTrue(normalizedLines.Any(line => line == "./Renamed/Test Album,Test Artist,Test Album,,-1,2,1,0"),
                    string.Join("\n", lines));
                var index = new DownloadOutputFile(settings.Output.IndexFilePath, new JobList(), OutputFileKind.Index, true, readOnly: true);
                var album = new AlbumJob(new AlbumQuery { Artist = "Test Artist", Album = "Test Album" }) { Config = new DownloadSettings() };
                Assert.IsNull(index.PreviousRunResult(album));
                album.Config.Search.NoBrowseFolder = true;
                Assert.AreEqual(IndexEntryKind.SearchResultsAlbum, index.PreviousRunResult(album)?.Kind);
                Assert.IsFalse(lines.Any(line => line.Contains("First.mp3") || line.Contains("Second.mp3")),
                    "Album child songs should not be written as index entries.");
            }
            finally
            {
                if (Directory.Exists(outputDir)) Directory.Delete(outputDir, true);
            }
        }

        [TestMethod]
        public async Task SingleSong_WriteIndex_FailedDownloadStoresFailureWithoutPath()
        {
            var outputDir = Path.Combine(Path.GetTempPath(), "slsk-index-song-fail-out-" + Guid.NewGuid());
            Directory.CreateDirectory(outputDir);

            var response = new Soulseek.SearchResponse(
                "failuser", 1, true, 100_000, 0,
                [TestHelpers.CreateSlFile(@"Music\Test Artist - Test Title.mp3", length: 180)]);
            var testClient = new ClientTests.MockSoulseekClient([response], failingUsers: ["failuser"]);

            try
            {
                var engineSettings = new EngineSettings { Username = "test_user", Password = "test_pass" };
                var settings = new DownloadSettings();
                settings.Extraction.Input = "Test Artist - Test Title";
                settings.Extraction.RequestedMode = ExtractionMode.Song;
                settings.Output.ParentDir = outputDir;
                settings.Output.WriteIndex = true;
                settings.Output.IndexFilePath = Path.Combine(outputDir, "_index.csv");
                settings.Transfer.MaxDownloadRetries = 1;

                var app = new DownloadEngine(engineSettings, TestHelpers.CreateMockClientManager(testClient, engineSettings));
                app.Enqueue(new ExtractJob(settings.Extraction.Input!, settings.Extraction.InputType), settings);
                app.CompleteEnqueue();

                await app.RunAsync(CancellationToken.None);

                var lines = File.ReadAllLines(settings.Output.IndexFilePath);
                Assert.IsTrue(lines.Any(line => line == ",Test Artist,,Test Title,-1,0,2,4"),
                    string.Join("\n", lines));
            }
            finally
            {
                if (Directory.Exists(outputDir)) Directory.Delete(outputDir, true);
            }
        }

        [TestMethod]
        public async Task AlbumDownload_WriteIndex_FailedDownloadStoresFailureWithoutPath()
        {
            var outputDir = Path.Combine(Path.GetTempPath(), "slsk-index-album-fail-out-" + Guid.NewGuid());
            var failedDir = Path.Combine(Path.GetTempPath(), "slsk-index-album-fail-failed-" + Guid.NewGuid());
            Directory.CreateDirectory(outputDir);
            Directory.CreateDirectory(failedDir);

            var completedAlbumDir = Path.Combine(outputDir, "Test Album");
            Directory.CreateDirectory(completedAlbumDir);
            var completedPath = Path.Combine(completedAlbumDir, "01. Test Artist - First.mp3");
            File.WriteAllBytes(completedPath, TestHelpers.EmptyMp3Bytes);

            var completedRemoteFile = TestHelpers.CreateSlFile(@"Music\Test Artist\Test Album\01. Test Artist - First.mp3", length: 180);
            var failingRemoteFile = TestHelpers.CreateSlFile(@"Music\Test Artist\Test Album\02. Test Artist - Second.mp3", length: 181);
            var response = new Soulseek.SearchResponse(
                "failuser", 1, true, 100_000, 0,
                [completedRemoteFile, failingRemoteFile]);
            var testClient = new ClientTests.MockSoulseekClient([response], failingUsers: ["failuser"]);

            var folder = new AlbumFolder(
                response.Username,
                Utils.GetDirectoryNameSlsk(failingRemoteFile.Filename),
                [
                    TestHelpers.CreateAlbumFile(response, completedRemoteFile),
                    TestHelpers.CreateAlbumFile(response, failingRemoteFile),
                ])
                {
                    IsFullyRetrieved = true,
                };
            var album = new AlbumJob(new AlbumQuery { Artist = "Test Artist", Album = "Test Album" })
            {
                Results = [folder],
            };
            album.EnsureFolderJobs(folder)
                .Single(child => AlbumJob.TargetOf(child).Filename == completedRemoteFile.Filename)
                .SetDone(completedPath);

            try
            {
                var engineSettings = new EngineSettings { Username = "test_user", Password = "test_pass" };
                var settings = new DownloadSettings();
                settings.Extraction.Input = "artist=Test Artist, album=Test Album";
                settings.Extraction.RequestedMode = ExtractionMode.Album;
                settings.Search.NoBrowseFolder = true;
                settings.Output.ParentDir = outputDir;
                settings.Output.IncompleteAlbumAction.Kind = IncompleteAlbumActionKind.Move;
                settings.Output.IncompleteAlbumAction.Path = failedDir;
                settings.Output.WriteIndex = true;
                settings.Output.IndexFilePath = Path.Combine(outputDir, "_index.csv");
                settings.Transfer.MaxDownloadRetries = 1;

                var app = new DownloadEngine(engineSettings, TestHelpers.CreateMockClientManager(testClient, engineSettings));
                app.Enqueue(album, settings);
                app.CompleteEnqueue();

                await app.RunAsync(CancellationToken.None);

                Assert.IsTrue(Directory.GetFiles(failedDir, "*", SearchOption.AllDirectories)
                        .Any(path => Path.GetFileName(path) == "01. Test Artist - First.mp3"),
                    "The already-downloaded album file should have been moved by the incomplete album action.");

                var lines = File.ReadAllLines(settings.Output.IndexFilePath);
                Assert.IsTrue(lines.Any(line => line == $",Test Artist,Test Album,,-1,1,2,{(int)JobFailureReason.ChildJobsFailed}"),
                    string.Join("\n", lines));
                Assert.IsFalse(lines.Any(line => line.Contains(failedDir) || line.Contains("First.mp3")),
                    "Failed album index entry should record only album failure, not incomplete-album-action path or child files.");
            }
            finally
            {
                if (Directory.Exists(outputDir)) Directory.Delete(outputDir, true);
                if (Directory.Exists(failedDir)) Directory.Delete(failedDir, true);
            }
        }

        [TestMethod]
        public async Task AlbumDownload_IncompleteAlbumActionDelete_DeletesCompletedAlbumFiles()
        {
            await RunIncompleteAlbumActionScenario(IncompleteAlbumActionKind.Delete, actionPath: null,
                async (completedPath, _, _) =>
                {
                    await Task.CompletedTask;
                    Assert.IsFalse(File.Exists(completedPath),
                        "Delete action should remove completed files from a failed album folder.");
                });
        }

        [TestMethod]
        public async Task AlbumDownload_IncompleteAlbumActionMovePath_MovesCompletedAlbumFilesToConfiguredPath()
        {
            var failedDir = Path.Combine(Path.GetTempPath(), "slsk-incomplete-album-action-configured-" + Guid.NewGuid());

            await RunIncompleteAlbumActionScenario(IncompleteAlbumActionKind.Move, failedDir,
                async (completedPath, actionDir, _) =>
                {
                    await Task.CompletedTask;
                    Assert.IsFalse(File.Exists(completedPath),
                        "Move action should remove completed files from their original failed album location.");
                    Assert.IsTrue(Directory.GetFiles(actionDir, "*", SearchOption.AllDirectories)
                            .Any(path => Path.GetFileName(path) == "01. Test Artist - First.mp3"),
                        "Move action should move completed files to the configured incomplete album action path.");
                });
        }

        [TestMethod]
        public async Task AlbumDownload_IncompleteAlbumActionMoveWithoutPath_MovesCompletedAlbumFilesToDefaultFailedPath()
        {
            await RunIncompleteAlbumActionScenario(IncompleteAlbumActionKind.Move, actionPath: null,
                async (completedPath, _, settings) =>
                {
                    await Task.CompletedTask;
                    var defaultFailedDir = Path.Combine(settings.Output.ParentDir!, "failed");

                    Assert.IsFalse(File.Exists(completedPath),
                        "Move action should remove completed files from their original failed album location.");
                    Assert.IsTrue(Directory.GetFiles(defaultFailedDir, "*", SearchOption.AllDirectories)
                            .Any(path => Path.GetFileName(path) == "01. Test Artist - First.mp3"),
                        "Bare move action should move completed files to the default failed directory.");
                });
        }

        [TestMethod]
        public async Task AlbumDownload_CancelledAfterCompletedFile_RunsIncompleteAlbumAction()
        {
            var outputDir = Path.Combine(Path.GetTempPath(), "slsk-incomplete-album-cancel-out-" + Guid.NewGuid());
            Directory.CreateDirectory(outputDir);

            var completedAlbumDir = Path.Combine(outputDir, "Test Album");
            Directory.CreateDirectory(completedAlbumDir);
            var completedPath = Path.Combine(completedAlbumDir, "01. Test Artist - First.mp3");
            File.WriteAllBytes(completedPath, TestHelpers.EmptyMp3Bytes);

            var completedRemoteFile = TestHelpers.CreateSlFile(@"Music\Test Artist\Test Album\01. Test Artist - First.mp3", length: 180);
            var cancellableRemoteFile = TestHelpers.CreateSlFile(@"Music\Test Artist\Test Album\02. Test Artist - Second.mp3", length: 181);
            var response = new Soulseek.SearchResponse(
                "canceluser", 1, true, 100_000, 0,
                [completedRemoteFile, cancellableRemoteFile]);

            var folder = new AlbumFolder(
                response.Username,
                Utils.GetDirectoryNameSlsk(cancellableRemoteFile.Filename),
                [
                    TestHelpers.CreateAlbumFile(response, completedRemoteFile),
                    TestHelpers.CreateAlbumFile(response, cancellableRemoteFile),
                ])
                {
                    IsFullyRetrieved = true,
                };
            var album = new AlbumJob(new AlbumQuery { Artist = "Test Artist", Album = "Test Album" })
            {
                Results = [folder],
            };
            album.EnsureFolderJobs(folder)
                .Single(child => AlbumJob.TargetOf(child).Filename == completedRemoteFile.Filename)
                .SetDone(completedPath);

            var testClient = new ClientTests.MockSoulseekClient([response])
            {
                BeforeDownloadCompletesAsync = (_, remoteFilename, ct) =>
                {
                    if (remoteFilename.Equals(cancellableRemoteFile.Filename, StringComparison.OrdinalIgnoreCase))
                        album.Cancel(JobCancellationSource.UserRequestedJob);

                    ct.ThrowIfCancellationRequested();
                    return Task.CompletedTask;
                },
            };

            try
            {
                var engineSettings = new EngineSettings { Username = "test_user", Password = "test_pass" };
                var settings = new DownloadSettings();
                settings.Extraction.Input = "artist=Test Artist, album=Test Album";
                settings.Extraction.RequestedMode = ExtractionMode.Album;
                settings.Search.NoBrowseFolder = true;
                settings.Output.ParentDir = outputDir;
                settings.Output.IncompleteAlbumAction.Kind = IncompleteAlbumActionKind.Move;
                settings.Transfer.MaxDownloadRetries = 1;

                var app = new DownloadEngine(engineSettings, TestHelpers.CreateMockClientManager(testClient, engineSettings));
                app.Enqueue(album, settings);
                app.CompleteEnqueue();

                await app.RunAsync(CancellationToken.None);

                var defaultFailedDir = Path.Combine(outputDir, "failed");
                Assert.AreEqual(JobTerminalOutcome.Cancelled, album.TerminalOutcome);
                Assert.IsFalse(File.Exists(completedPath),
                    "Cancelling an incomplete album should move already-completed files out of the normal output location.");
                Assert.IsTrue(Directory.GetFiles(defaultFailedDir, "*", SearchOption.AllDirectories)
                        .Any(path => Path.GetFileName(path) == "01. Test Artist - First.mp3"),
                    "Cancelling an incomplete album should run the configured incomplete album action.");
            }
            finally
            {
                if (Directory.Exists(outputDir)) Directory.Delete(outputDir, true);
            }
        }

        [TestMethod]
        public async Task AlbumDownload_IncompleteAlbumActionKeep_LeavesCompletedAlbumFilesInPlace()
        {
            await RunIncompleteAlbumActionScenario(IncompleteAlbumActionKind.Keep, actionPath: null,
                async (completedPath, _, _) =>
                {
                    await Task.CompletedTask;
                    Assert.IsTrue(File.Exists(completedPath),
                        "Keep action should leave completed files from a failed album folder in place.");
                });
        }

        private static async Task RunIncompleteAlbumActionScenario(
            IncompleteAlbumActionKind kind,
            string? actionPath,
            Func<string, string, DownloadSettings, Task> assert)
        {
            var outputDir = Path.Combine(Path.GetTempPath(), "slsk-incomplete-album-action-out-" + Guid.NewGuid());
            var actionDir = actionPath ?? Path.Combine(Path.GetTempPath(), "slsk-incomplete-album-action-target-" + Guid.NewGuid());
            Directory.CreateDirectory(outputDir);

            var completedAlbumDir = Path.Combine(outputDir, "Test Album");
            Directory.CreateDirectory(completedAlbumDir);
            var completedPath = Path.Combine(completedAlbumDir, "01. Test Artist - First.mp3");
            File.WriteAllBytes(completedPath, TestHelpers.EmptyMp3Bytes);

            var completedRemoteFile = TestHelpers.CreateSlFile(@"Music\Test Artist\Test Album\01. Test Artist - First.mp3", length: 180);
            var failingRemoteFile = TestHelpers.CreateSlFile(@"Music\Test Artist\Test Album\02. Test Artist - Second.mp3", length: 181);
            var response = new Soulseek.SearchResponse(
                "failuser", 1, true, 100_000, 0,
                [completedRemoteFile, failingRemoteFile]);
            var testClient = new ClientTests.MockSoulseekClient([response], failingUsers: ["failuser"]);

            var folder = new AlbumFolder(
                response.Username,
                Utils.GetDirectoryNameSlsk(failingRemoteFile.Filename),
                [
                    TestHelpers.CreateAlbumFile(response, completedRemoteFile),
                    TestHelpers.CreateAlbumFile(response, failingRemoteFile),
                ])
                {
                    IsFullyRetrieved = true,
                };
            var album = new AlbumJob(new AlbumQuery { Artist = "Test Artist", Album = "Test Album" })
            {
                Results = [folder],
            };
            album.EnsureFolderJobs(folder)
                .Single(child => AlbumJob.TargetOf(child).Filename == completedRemoteFile.Filename)
                .SetDone(completedPath);

            try
            {
                var engineSettings = new EngineSettings { Username = "test_user", Password = "test_pass" };
                var settings = new DownloadSettings();
                settings.Extraction.Input = "artist=Test Artist, album=Test Album";
                settings.Extraction.RequestedMode = ExtractionMode.Album;
                settings.Search.NoBrowseFolder = true;
                settings.Output.ParentDir = outputDir;
                settings.Output.IncompleteAlbumAction.Kind = kind;
                settings.Output.IncompleteAlbumAction.Path = actionPath;
                settings.Transfer.MaxDownloadRetries = 1;

                var app = new DownloadEngine(engineSettings, TestHelpers.CreateMockClientManager(testClient, engineSettings));
                app.Enqueue(album, settings);
                app.CompleteEnqueue();

                await app.RunAsync(CancellationToken.None);
                Assert.AreEqual(JobTerminalOutcome.Failed, album.TerminalOutcome);
                Assert.AreEqual(JobFailureReason.ChildJobsFailed, album.FailureReason);
                await assert(completedPath, actionDir, settings);
            }
            finally
            {
                if (Directory.Exists(outputDir)) Directory.Delete(outputDir, true);
                if (Directory.Exists(actionDir)) Directory.Delete(actionDir, true);
            }
        }

        [TestMethod]
        public async Task AlbumDownload_E2E()
        {
            Console.ResetColor();
            Console.OutputEncoding = Encoding.UTF8;

            var testClient = new ClientTests.MockSoulseekClient(TestHelpers.CreateTestIndex());
            var outputDir = Path.Combine(Path.GetTempPath(), "Sockseek-e2e", Guid.NewGuid().ToString());
            System.IO.Directory.CreateDirectory(outputDir);

            var engineSettings = new EngineSettings { Username = "test_user", Password = "test_pass" };
            var rootSettings = new DownloadSettings();
            rootSettings.Extraction.Input = "testartist - testalbum";
            rootSettings.Extraction.RequestedMode = ExtractionMode.Album;
            rootSettings.Output.ParentDir = outputDir;
            rootSettings.Output.NameFormat = "{foldername}/{filename}";

            var clientManager = TestHelpers.CreateMockClientManager(testClient, engineSettings);
            var app = new DownloadEngine(engineSettings, clientManager);
            app.Enqueue(new ExtractJob(rootSettings.Extraction.Input!, rootSettings.Extraction.InputType), rootSettings);
            app.CompleteEnqueue();

            try
            {
                await app.RunAsync(CancellationToken.None);

                // Assertions
                Console.WriteLine($"[Trace] outputDir contents: {string.Join(", ", System.IO.Directory.GetFiles(outputDir, "*", SearchOption.AllDirectories).Select(f => f.Replace(outputDir, "")))}");
                Console.WriteLine($"[Trace] Queue jobs: {app.Queue.Jobs.Count}, states: {string.Join(", ", app.Queue.Jobs.Select(j => $"{j.GetType().Name}:{j.LifecycleState}/{j.ActivityPhase}/{j.TerminalOutcome}/{j.SkipReason}"))}");
                var albumJob2 = app.Queue.Jobs.OfType<AlbumJob>().FirstOrDefault();
                if (albumJob2 != null)
                {
                    Console.WriteLine($"[Trace] AlbumJob state={albumJob2.LifecycleState}/{albumJob2.ActivityPhase}/{albumJob2.TerminalOutcome}/{albumJob2.SkipReason} failureReason={albumJob2.FailureReason} resolvedTarget={albumJob2.ResolvedTarget?.FolderPath} results={albumJob2.Results.Count}");
                    foreach (var f in albumJob2.FolderJobs)
                        Console.WriteLine($"[Trace]   file: {f.ItemName} state={f.LifecycleState}/{f.ActivityPhase}/{f.TerminalOutcome}/{f.SkipReason} dp={f.DownloadPath} rt={AlbumJob.TargetOf(f).Filename}");
                }
                var downloadedFiles = System.IO.Directory.GetFiles(Path.Combine(outputDir, "(2011) testalbum [MP3]"), "*", SearchOption.AllDirectories);
                Assert.AreEqual(4, downloadedFiles.Length, "Should download 4 files for the album.");
                Assert.IsTrue(downloadedFiles.Any(f => f.EndsWith("0101. testartist - testsong.mp3")));
                Assert.IsTrue(downloadedFiles.Any(f => f.EndsWith("0102. testartist - testsong2.mp3")));
                Assert.IsTrue(downloadedFiles.Any(f => f.EndsWith("0103. testartist - testsong3.mp3")));
                Assert.IsTrue(downloadedFiles.Any(f => f.EndsWith("cover.jpg")));
            }
            finally
            {
                if (System.IO.Directory.Exists(outputDir))
                {
                    System.IO.Directory.Delete(outputDir, true);
                }
            }
        }

        [TestMethod]
        public async Task ListAlbumDownload_LineFormatConditionRejectsMp3Album()
        {
            Console.ResetColor();
            Console.OutputEncoding = Encoding.UTF8;

            var musicRoot = Path.Combine(Path.GetTempPath(), "slsk-list-format-music-" + Guid.NewGuid());
            var albumDir  = Path.Combine(musicRoot, "Artist", "Album2");
            var outputDir = Path.Combine(Path.GetTempPath(), "slsk-list-format-out-" + Guid.NewGuid());
            var listPath  = Path.GetTempFileName();
            Directory.CreateDirectory(albumDir);
            Directory.CreateDirectory(outputDir);

            File.WriteAllBytes(Path.Combine(albumDir, "01. Artist - Album2 Track.mp3"), TestHelpers.EmptyMp3Bytes);
            File.WriteAllText(listPath, "a:\"Album2\"\t\t\t\t\tstrict-album=true;format=flac\n");

            var testClient = LocalFilesSoulseekClient.FromLocalPaths(useTags: false, slowMode: false, musicRoot);

            try
            {
                var engineSettings = new EngineSettings { Username = "test_user", Password = "test_pass" };
                var rootSettings = new DownloadSettings();
                rootSettings.Extraction.Input = listPath;
                rootSettings.Extraction.InputType = InputType.List;
                rootSettings.Output.ParentDir = outputDir;
                rootSettings.Output.WriteIndex = false;
                rootSettings.Search.NecessaryCond.Formats = ["flac", "mp3"];
                rootSettings.Search.NecessaryCond.MinBitrate = 200;

                var clientManager = TestHelpers.CreateMockClientManager(testClient, engineSettings);
                var resolver = new ProfileJobSettingsResolver(
                    rootSettings,
                    defaultProfile: null,
                    autoProfiles: [],
                    namedProfiles: [new SettingsProfile { Name = "wishlist" }],
                    cliProfile: null);
                var app = new DownloadEngine(engineSettings, clientManager, resolver);
                app.Enqueue(new ExtractJob(listPath, InputType.List), rootSettings);
                app.CompleteEnqueue();

                await app.RunAsync(CancellationToken.None);

                var downloadedFiles = Directory.GetFiles(outputDir, "*", SearchOption.AllDirectories)
                    .Where(Utils.IsMusicFile)
                    .ToList();
                Assert.AreEqual(0, downloadedFiles.Count,
                    $"The list-row format=flac condition should reject the only available mp3 album, but downloaded: {string.Join(", ", downloadedFiles)}");
            }
            finally
            {
                if (Directory.Exists(musicRoot)) Directory.Delete(musicRoot, true);
                if (Directory.Exists(outputDir)) Directory.Delete(outputDir, true);
                if (File.Exists(listPath)) File.Delete(listPath);
            }
        }

        [TestMethod]
        public async Task ListAlbumDownload_StrictAlbumRequiresFullAlbumNameInFolderPath()
        {
            Console.ResetColor();
            Console.OutputEncoding = Encoding.UTF8;

            var musicRoot = Path.Combine(Path.GetTempPath(), "slsk-list-strict-album-music-" + Guid.NewGuid());
            var albumDir  = Path.Combine(musicRoot, "Artist", "Album", "Disc 1");
            var outputDir = Path.Combine(Path.GetTempPath(), "slsk-list-strict-album-out-" + Guid.NewGuid());
            var listPath  = Path.GetTempFileName();
            Directory.CreateDirectory(albumDir);
            Directory.CreateDirectory(outputDir);

            File.WriteAllBytes(Path.Combine(albumDir, "01. Artist - Split Terms.mp3"), TestHelpers.EmptyMp3Bytes);
            File.WriteAllText(listPath, "a:\"Album 1\"                  strict-album=true\n");

            var testClient = LocalFilesSoulseekClient.FromLocalPaths(useTags: false, slowMode: false, musicRoot);

            try
            {
                var engineSettings = new EngineSettings { Username = "test_user", Password = "test_pass" };
                var rootSettings = new DownloadSettings();
                rootSettings.Extraction.Input = listPath;
                rootSettings.Extraction.InputType = InputType.List;
                rootSettings.Output.ParentDir = outputDir;
                rootSettings.Output.WriteIndex = false;
                rootSettings.Search.NecessaryCond.Formats = ["flac", "mp3"];
                rootSettings.Search.NecessaryCond.MinBitrate = 200;

                var clientManager = TestHelpers.CreateMockClientManager(testClient, engineSettings);
                var resolver = new ProfileJobSettingsResolver(
                    rootSettings,
                    defaultProfile: null,
                    autoProfiles: [],
                    namedProfiles: [new SettingsProfile { Name = "wishlist" }],
                    cliProfile: null);
                var app = new DownloadEngine(engineSettings, clientManager, resolver);
                app.Enqueue(new ExtractJob(listPath, InputType.List), rootSettings);
                app.CompleteEnqueue();

                await app.RunAsync(CancellationToken.None);

                var downloadedFiles = Directory.GetFiles(outputDir, "*", SearchOption.AllDirectories)
                    .Where(Utils.IsMusicFile)
                    .ToList();
                Assert.AreEqual(0, downloadedFiles.Count,
                    $"Soulseek search terms can match Album and 1 separately, but strict-album must require the full album name 'Album 1'. Downloaded: {string.Join(", ", downloadedFiles)}");
            }
            finally
            {
                if (Directory.Exists(musicRoot)) Directory.Delete(musicRoot, true);
                if (Directory.Exists(outputDir)) Directory.Delete(outputDir, true);
                if (File.Exists(listPath)) File.Delete(listPath);
            }
        }

        [TestMethod]
        public async Task ListAlbumDownload_StrictAlbumAndTrackCountMustBothMatchSameFolder()
        {
            Console.ResetColor();
            Console.OutputEncoding = Encoding.UTF8;

            var outputDir = Path.Combine(Path.GetTempPath(), "slsk-list-strict-count-out-" + Guid.NewGuid());
            var listPath  = Path.GetTempFileName();

            Directory.CreateDirectory(outputDir);

            List<Soulseek.File> Tracks(string folder, string marker, int count)
            {
                var files = new List<Soulseek.File>();
                for (int i = 1; i <= count; i++)
                    files.Add(TestHelpers.CreateSlFile($@"{folder}\{i:D2}. Artist - {marker} {i:D2}.mp3", bitrate: 320));
                return files;
            }

            var index = new List<Soulseek.SearchResponse>
            {
                new(
                    username: "strict-fails-count-passes",
                    token: 1,
                    hasFreeUploadSlot: true,
                    uploadSpeed: 500_000,
                    queueLength: 0,
                    fileList: Tracks(@"Artist\Album\Disc 1", "Strict Fails", 10)),
                new(
                    username: "strict-passes-count-fails",
                    token: 2,
                    hasFreeUploadSlot: true,
                    uploadSpeed: 400_000,
                    queueLength: 0,
                    fileList: Tracks(@"Artist\Album 1", "Count Fails", 9)),
                new(
                    username: "both-pass",
                    token: 3,
                    hasFreeUploadSlot: true,
                    uploadSpeed: 100_000,
                    queueLength: 0,
                    fileList: Tracks(@"Artist\Album 1", "Both Pass", 10)),
            };
            File.WriteAllText(listPath, "a:\"Album 1\"                         strict-album=true;album-track-count=10\n");

            var testClient = new LocalFilesSoulseekClient(index);

            try
            {
                var engineSettings = new EngineSettings { Username = "test_user", Password = "test_pass" };
                var rootSettings = new DownloadSettings();
                rootSettings.Extraction.Input = listPath;
                rootSettings.Extraction.InputType = InputType.List;
                rootSettings.Output.ParentDir = outputDir;
                rootSettings.Output.NameFormat = "{foldername}/{filename}";
                rootSettings.Output.WriteIndex = false;
                rootSettings.Search.NecessaryCond.Formats = ["flac", "mp3"];
                rootSettings.Search.NecessaryCond.MinBitrate = 200;

                var clientManager = TestHelpers.CreateMockClientManager(testClient, engineSettings);
                var resolver = new ProfileJobSettingsResolver(
                    rootSettings,
                    defaultProfile: null,
                    autoProfiles: [],
                    namedProfiles: [new SettingsProfile { Name = "wishlist" }],
                    cliProfile: null);
                var app = new DownloadEngine(engineSettings, clientManager, resolver);
                AlbumJob? albumJob = null;
                app.Events.JobRegistered += change =>
                {
                    if (change.Job.Kind == Sockseek.Core.Snapshots.JobSnapshotKind.Album
                        && app.GetJob(change.Job.Id) is AlbumJob aj)
                        albumJob = aj;
                };
                app.Enqueue(new ExtractJob(listPath, InputType.List), rootSettings);
                app.CompleteEnqueue();

                await app.RunAsync(CancellationToken.None);

                var downloadedFiles = Directory.GetFiles(outputDir, "*", SearchOption.AllDirectories)
                    .Where(Utils.IsMusicFile)
                    .ToList();

                Assert.IsNotNull(albumJob, "The list input should produce an album job.");
                Assert.AreEqual(JobTerminalOutcome.Succeeded, albumJob.TerminalOutcome);
                Assert.IsNotNull(albumJob.ResolvedTarget, "The album job should resolve to the one folder satisfying both conditions.");
                Assert.AreEqual("both-pass", albumJob.ResolvedTarget!.Username,
                    $"Wrong album source selected. Candidates: {string.Join(", ", albumJob.Results.Select(r => $"{r.Username}:{r.FolderPath}"))}");
                Assert.AreEqual("Artist\\Album 1", albumJob.ResolvedTarget.FolderPath.Replace('/', '\\'),
                    $"Wrong album folder selected. Candidates: {string.Join(", ", albumJob.Results.Select(r => r.FolderPath))}");
                Assert.AreEqual(1, albumJob.Results.Count,
                    $"Folders satisfying only one condition should be filtered or rejected before download. Candidates: {string.Join(", ", albumJob.Results.Select(r => $"{r.Username}:{r.FolderPath}"))}");
                Assert.AreEqual(10, downloadedFiles.Count,
                    $"Expected exactly the ten tracks from the folder satisfying both conditions. Downloaded: {string.Join(", ", downloadedFiles)}");
                Assert.IsTrue(downloadedFiles.All(f => Path.GetFileName(f).Contains("Both Pass")),
                    $"Folders satisfying only one condition must be rejected. Downloaded: {string.Join(", ", downloadedFiles)}");
                Assert.IsTrue(downloadedFiles.All(f => f.Contains($"{Path.DirectorySeparatorChar}Album 1{Path.DirectorySeparatorChar}")),
                    $"The selected output folder should be the strict Album 1 folder. Downloaded: {string.Join(", ", downloadedFiles)}");
            }
            finally
            {
                if (Directory.Exists(outputDir)) Directory.Delete(outputDir, true);
                if (File.Exists(listPath)) File.Delete(listPath);
            }
        }

        [TestMethod]
        public async Task ListAlbumDownload_AlbumTrackCountMinFiltersNormalAlbumSearchBeforeBrowse()
        {
            Console.ResetColor();
            Console.OutputEncoding = Encoding.UTF8;

            var outputDir = Path.Combine(Path.GetTempPath(), "slsk-list-track-count-browse-out-" + Guid.NewGuid());
            var listPath  = Path.GetTempFileName();
            Directory.CreateDirectory(outputDir);

            var files = new List<Soulseek.File>
            {
                TestHelpers.CreateSlFile(@"Artist\Candidate\01. Artist - Album 1.mp3", bitrate: 320),
            };

            for (int i = 2; i <= 10; i++)
                files.Add(TestHelpers.CreateSlFile($@"Artist\Candidate\{i:D2}. Artist - Track {i:D2}.mp3", bitrate: 320));

            var index = new List<Soulseek.SearchResponse>
            {
                new(
                    username: "partial-search-full-browse",
                    token: 1,
                    hasFreeUploadSlot: true,
                    uploadSpeed: 100_000,
                    queueLength: 0,
                    fileList: files),
            };
            File.WriteAllText(listPath, "a:\"Album 1\"                         album-track-count=10\n");

            var testClient = new ClientTests.MockSoulseekClient(index);

            try
            {
                var engineSettings = new EngineSettings { Username = "test_user", Password = "test_pass" };
                var rootSettings = new DownloadSettings();
                rootSettings.Extraction.Input = listPath;
                rootSettings.Extraction.InputType = InputType.List;
                rootSettings.Output.ParentDir = outputDir;
                rootSettings.Output.NameFormat = "{foldername}/{filename}";
                rootSettings.Output.WriteIndex = false;
                rootSettings.Search.NecessaryCond.Formats = ["flac", "mp3"];
                rootSettings.Search.NecessaryCond.MinBitrate = 200;

                var clientManager = TestHelpers.CreateMockClientManager(testClient, engineSettings);
                var resolver = new ProfileJobSettingsResolver(
                    rootSettings,
                    defaultProfile: null,
                    autoProfiles: [],
                    namedProfiles: [new SettingsProfile { Name = "wishlist" }],
                    cliProfile: null);
                var app = new DownloadEngine(engineSettings, clientManager, resolver);
                AlbumJob? albumJob = null;
                app.Events.JobRegistered += change =>
                {
                    if (change.Job.Kind == Sockseek.Core.Snapshots.JobSnapshotKind.Album
                        && app.GetJob(change.Job.Id) is AlbumJob aj)
                        albumJob = aj;
                };
                app.Enqueue(new ExtractJob(listPath, InputType.List), rootSettings);
                app.CompleteEnqueue();

                await app.RunAsync(CancellationToken.None);

                var downloadedFiles = Directory.GetFiles(outputDir, "*", SearchOption.AllDirectories)
                    .Where(Utils.IsMusicFile)
                    .ToList();

                Assert.IsNotNull(albumJob, "The list input should produce an album job.");
                Assert.IsTrue(albumJob.IsUnsuccessfulTerminal);
                Assert.AreEqual(JobFailureReason.NoMatchingResults, albumJob.FailureReason);
                Assert.AreEqual(0, testClient.BrowseCallCount,
                    "Normal album searches should filter visible min-count underflow before the slow full-user browse.");
                Assert.AreEqual(0, downloadedFiles.Count,
                    $"Min-count filtering should prevent downloads. Downloaded: {string.Join(", ", downloadedFiles)}");
            }
            finally
            {
                if (Directory.Exists(outputDir)) Directory.Delete(outputDir, true);
                if (File.Exists(listPath)) File.Delete(listPath);
            }
        }

        [TestMethod]
        public async Task PreselectedAlbumJob_SkipsSearchAndDownloadsResolvedFolder()
        {
            Console.ResetColor();
            Console.OutputEncoding = Encoding.UTF8;

            var musicRoot = Path.Combine(Path.GetTempPath(), "slsk-preselected-music-" + Guid.NewGuid());
            var albumDir  = Path.Combine(musicRoot, "Artist", "Chosen Album");
            var outputDir = Path.Combine(Path.GetTempPath(), "slsk-preselected-out-" + Guid.NewGuid());
            Directory.CreateDirectory(albumDir);
            Directory.CreateDirectory(outputDir);

            File.WriteAllBytes(Path.Combine(albumDir, "01. Artist - Track One.mp3"), TestHelpers.EmptyMp3Bytes);
            File.WriteAllBytes(Path.Combine(albumDir, "02. Artist - Track Two.mp3"), TestHelpers.EmptyMp3Bytes);

            var testClient = ClientTests.MockSoulseekClient.FromLocalPaths(useTags: false, musicRoot);

            try
            {
                var engineSettings = new EngineSettings { Username = "test_user", Password = "test_pass" };
                var rootSettings = new DownloadSettings();
                rootSettings.Output.ParentDir = outputDir;
                rootSettings.Output.NameFormat = "{foldername}/{filename}";
                rootSettings.Search.NoBrowseFolder = true;

                var clientManager = TestHelpers.CreateMockClientManager(testClient, engineSettings);
                var registry = TestHelpers.CreatePeerFailureTracker();
                var searcher = new Searcher(testClient, registry, new DownloadEvents(), 10, 10);
                var seedJob = new AlbumJob(new AlbumQuery { Artist = "Artist", Album = "Chosen Album" });
                await searcher.SearchAlbum(seedJob, rootSettings.Search, CancellationToken.None);
                var selected = seedJob.Results.Single();

                var concreteJob = new AlbumJob(new AlbumQuery { Artist = "Wrong Artist", Album = "Wrong Album" })
                {
                    ResolvedTarget = selected,
                    DirectoryResolutionPolicy = AlbumDirectoryResolutionPolicy.UseSelectedSnapshot,
                    Results = [selected],
                };

                var app = new DownloadEngine(engineSettings, clientManager);
                app.Enqueue(concreteJob, rootSettings);
                app.CompleteEnqueue();

                await app.RunAsync(CancellationToken.None);

                Assert.AreEqual(JobTerminalOutcome.Succeeded, concreteJob.TerminalOutcome);
                var downloadedFiles = Directory.GetFiles(Path.Combine(outputDir, "Chosen Album"), "*", SearchOption.AllDirectories);
                Assert.AreEqual(2, downloadedFiles.Length);
                Assert.IsTrue(downloadedFiles.Any(f => f.EndsWith("01. Artist - Track One.mp3")));
                Assert.IsTrue(downloadedFiles.Any(f => f.EndsWith("02. Artist - Track Two.mp3")));
            }
            finally
            {
                if (Directory.Exists(musicRoot)) Directory.Delete(musicRoot, true);
                if (Directory.Exists(outputDir)) Directory.Delete(outputDir, true);
            }
        }

        [TestMethod]
        public async Task PreselectedSongJob_SkipsSearchAndDownloadsResolvedFile()
        {
            Console.ResetColor();
            Console.OutputEncoding = Encoding.UTF8;

            var musicRoot = Path.Combine(Path.GetTempPath(), "slsk-preselected-song-music-" + Guid.NewGuid());
            var songDir   = Path.Combine(musicRoot, "Artist");
            var outputDir = Path.Combine(Path.GetTempPath(), "slsk-preselected-song-out-" + Guid.NewGuid());
            Directory.CreateDirectory(songDir);
            Directory.CreateDirectory(outputDir);

            File.WriteAllBytes(Path.Combine(songDir, "Artist - Real Track.mp3"), TestHelpers.EmptyMp3Bytes);

            var testClient = ClientTests.MockSoulseekClient.FromLocalPaths(useTags: false, musicRoot);

            try
            {
                var engineSettings = new EngineSettings { Username = "test_user", Password = "test_pass" };
                var rootSettings = new DownloadSettings();
                rootSettings.Output.ParentDir = outputDir;
                rootSettings.Output.NameFormat = "{filename}";

                var clientManager = TestHelpers.CreateMockClientManager(testClient, engineSettings);
                var registry = TestHelpers.CreatePeerFailureTracker();
                var searcher = new Searcher(testClient, registry, new DownloadEvents(), 10, 10);
                var seedSong = new SongJob(new SongQuery { Artist = "Artist", Title = "Real Track" });
                await searcher.SearchSong(seedSong, rootSettings.Search, CancellationToken.None);
                var selected = seedSong.Candidates!.Single();

                var concreteJob = new SongJob(new SongQuery { Artist = "Wrong Artist", Title = "Wrong Track" })
                {
                    ResolvedTarget = selected,
                };

                var app = new DownloadEngine(engineSettings, clientManager);
                app.Enqueue(concreteJob, rootSettings);
                app.CompleteEnqueue();

                await app.RunAsync(CancellationToken.None);

                Assert.AreEqual(JobTerminalOutcome.Succeeded, concreteJob.TerminalOutcome);
                var downloadedFiles = Directory.GetFiles(outputDir, "*", SearchOption.AllDirectories);
                Assert.AreEqual(1, downloadedFiles.Length);
                Assert.IsTrue(downloadedFiles.Any(f => f.EndsWith("Artist - Real Track.mp3")));
            }
            finally
            {
                if (Directory.Exists(musicRoot)) Directory.Delete(musicRoot, true);
                if (Directory.Exists(outputDir)) Directory.Delete(outputDir, true);
            }
        }

        [TestMethod]
        public async Task PrintJobs_SongGroupsJob_DoesNotSearchOrDownload()
        {
            var testClient = new ClientTests.MockSoulseekClient(TestHelpers.CreateTestIndex());
            var outputDir = Path.Combine(Path.GetTempPath(), "slsk-print-jobs-group-" + Guid.NewGuid());
            Directory.CreateDirectory(outputDir);

            try
            {
                var engineSettings = new EngineSettings();
                var rootSettings = new DownloadSettings();
                rootSettings.Output.ParentDir = outputDir;
                rootSettings.PrintOption = PrintOption.Jobs;

                var songGroupsJob = new SongGroupsJob(new SongQuery { Artist = "testartist" });
                var clientManager = TestHelpers.CreateMockClientManager(testClient, engineSettings);
                var app = new DownloadEngine(engineSettings, clientManager);
                var searched = false;
                app.Events.JobStateChanged += job =>
                {
                    if (job.ActivityPhase == JobActivityPhase.Searching)
                        searched = true;
                };

                app.Enqueue(songGroupsJob, rootSettings);
                app.CompleteEnqueue();

                await app.RunAsync(CancellationToken.None);

                Assert.AreEqual(JobTerminalOutcome.Succeeded, songGroupsJob.TerminalOutcome);
                Assert.IsFalse(searched, "Print-jobs mode should not search, even for group jobs.");
                Assert.AreEqual(0, songGroupsJob.Songs.Count, "Print-jobs mode should not populate group search results.");
                Assert.AreEqual(0, Directory.GetFiles(outputDir, "*", SearchOption.AllDirectories).Length,
                    "Print-jobs mode should not download files.");
            }
            finally
            {
                if (Directory.Exists(outputDir))
                    Directory.Delete(outputDir, true);
            }
        }

        [TestMethod]
        public async Task PrintResults_SongJob_SearchesWithoutDownloading()
        {
            var testClient = new ClientTests.MockSoulseekClient(TestHelpers.CreateTestIndex());
            var outputDir = Path.Combine(Path.GetTempPath(), "slsk-print-song-" + Guid.NewGuid());
            Directory.CreateDirectory(outputDir);

            try
            {
                var engineSettings = new EngineSettings { Username = "test_user", Password = "test_pass" };
                var rootSettings = new DownloadSettings();
                rootSettings.Output.ParentDir = outputDir;
                rootSettings.PrintOption = PrintOption.Results;

                var songJob = new SongJob(new SongQuery { Artist = "testartist", Title = "testsong" });
                var clientManager = TestHelpers.CreateMockClientManager(testClient, engineSettings);
                var app = new DownloadEngine(engineSettings, clientManager);
                app.Enqueue(songJob, rootSettings);
                app.CompleteEnqueue();

                await app.RunAsync(CancellationToken.None);

                Assert.AreEqual(JobTerminalOutcome.Succeeded, songJob.TerminalOutcome);
                Assert.IsTrue(songJob.Candidates?.Count > 0, "Print-results mode should populate song candidates.");
                Assert.AreEqual(0, Directory.GetFiles(outputDir, "*", SearchOption.AllDirectories).Length,
                    "Print-results mode should not download files.");
            }
            finally
            {
                if (Directory.Exists(outputDir))
                    Directory.Delete(outputDir, true);
            }
        }

        [TestMethod]
        public async Task PrintResults_AlbumJob_SearchesWithoutDownloading()
        {
            var testClient = new ClientTests.MockSoulseekClient(TestHelpers.CreateTestIndex());
            var outputDir = Path.Combine(Path.GetTempPath(), "slsk-print-album-" + Guid.NewGuid());
            Directory.CreateDirectory(outputDir);

            try
            {
                var engineSettings = new EngineSettings { Username = "test_user", Password = "test_pass" };
                var rootSettings = new DownloadSettings();
                rootSettings.Output.ParentDir = outputDir;
                rootSettings.PrintOption = PrintOption.Results;
                rootSettings.Extraction.RequestedMode = ExtractionMode.Album;

                var albumJob = new AlbumJob(new AlbumQuery { Artist = "testartist", Album = "testalbum" });
                var clientManager = TestHelpers.CreateMockClientManager(testClient, engineSettings);
                var app = new DownloadEngine(engineSettings, clientManager);
                app.Enqueue(albumJob, rootSettings);
                app.CompleteEnqueue();

                await app.RunAsync(CancellationToken.None);

                Assert.IsTrue(albumJob.Results.Count > 0, "Print-results mode should populate album search results.");
                Assert.AreEqual(4, albumJob.Discovery?.RawResultCount, "Live discovery count should remain the raw file-hit count, not the projected album-folder count.");
                Assert.IsTrue(albumJob.Results.Count < albumJob.Discovery?.RawResultCount, "This fixture must keep projected album folders fewer than raw file hits.");
                Assert.AreEqual(0, Directory.GetFiles(outputDir, "*", SearchOption.AllDirectories).Length,
                    "Print-results mode should not download album files.");
            }
            finally
            {
                if (Directory.Exists(outputDir))
                    Directory.Delete(outputDir, true);
            }
        }

        [TestMethod]
        public async Task PrintResults_AlbumGroupsJob_SearchesWithoutDownloading()
        {
            var lengthOne = new Soulseek.FileAttribute(Soulseek.FileAttributeType.Length, 120);
            var lengthTwo = new Soulseek.FileAttribute(Soulseek.FileAttributeType.Length, 180);
            var index = new List<Soulseek.SearchResponse>
            {
                new(
                    username: "user1",
                    token: 1,
                    hasFreeUploadSlot: true,
                    uploadSpeed: 100,
                    queueLength: 0,
                    fileList:
                    [
                        new Soulseek.File(1, "Music\\ELO\\Time\\01. ELO - First.mp3", 10000, ".mp3", [lengthOne]),
                        new Soulseek.File(2, "Music\\ELO\\Time\\02. ELO - Second.mp3", 10000, ".mp3", [lengthTwo]),
                    ]),
                new(
                    username: "user2",
                    token: 2,
                    hasFreeUploadSlot: true,
                    uploadSpeed: 100,
                    queueLength: 0,
                    fileList:
                    [
                        new Soulseek.File(3, "Shares\\Electric Light Orchestra\\Time\\01. ELO - First.mp3", 10000, ".mp3", [lengthOne]),
                        new Soulseek.File(4, "Shares\\Electric Light Orchestra\\Time\\02. ELO - Second.mp3", 10000, ".mp3", [lengthTwo]),
                    ]),
            };
            var testClient = new ClientTests.MockSoulseekClient(index);
            var outputDir = Path.Combine(Path.GetTempPath(), "slsk-print-album-groups-" + Guid.NewGuid());
            Directory.CreateDirectory(outputDir);

            try
            {
                var engineSettings = new EngineSettings { Username = "test_user", Password = "test_pass" };
                var rootSettings = new DownloadSettings();
                rootSettings.Output.ParentDir = outputDir;
                rootSettings.PrintOption = PrintOption.Results;

                var songGroupsJob = new AlbumGroupsJob(new AlbumQuery { Artist = "ELO" });
                var clientManager = TestHelpers.CreateMockClientManager(testClient, engineSettings);
                var app = new DownloadEngine(engineSettings, clientManager);
                var searchedAlbumJobs = 0;
                app.Events.JobStateChanged += change =>
                {
                    if (change.ActivityPhase == JobActivityPhase.Searching
                        && change.Job.Kind == Sockseek.Core.Snapshots.JobSnapshotKind.Album)
                        searchedAlbumJobs++;
                };
                app.Enqueue(songGroupsJob, rootSettings);
                app.CompleteEnqueue();

                await app.RunAsync(CancellationToken.None);

                Assert.AreEqual(JobTerminalOutcome.Succeeded, songGroupsJob.TerminalOutcome);
                Assert.IsTrue(songGroupsJob.Albums.Count > 0, "Print-results mode should retain album-groups candidates for printing.");
                Assert.AreEqual(4, songGroupsJob.Discovery?.RawResultCount, "Live discovery count should remain the raw file-hit count, not the projected album-bucket count.");
                Assert.IsTrue(songGroupsJob.Albums.Count < songGroupsJob.Discovery?.RawResultCount, "This fixture must keep projected album buckets fewer than raw file hits.");
                Assert.AreEqual(0, searchedAlbumJobs, "Print-results mode should not re-search album-groups candidate albums.");
                Assert.AreEqual(0, Directory.GetFiles(outputDir, "*", SearchOption.AllDirectories).Length,
                    "Print-results mode should not download album-groups files.");
            }
            finally
            {
                if (Directory.Exists(outputDir))
                    Directory.Delete(outputDir, true);
            }
        }

        [TestMethod]
        public async Task AlbumGroupsJob_DownloadsResolvedAlbumCandidatesWithoutResearchingThem()
        {
            var lengthOne = new Soulseek.FileAttribute(Soulseek.FileAttributeType.Length, 120);
            var lengthTwo = new Soulseek.FileAttribute(Soulseek.FileAttributeType.Length, 180);
            var index = new List<Soulseek.SearchResponse>
            {
                new(
                    username: "user1",
                    token: 1,
                    hasFreeUploadSlot: true,
                    uploadSpeed: 100,
                    queueLength: 0,
                    fileList:
                    [
                        new Soulseek.File(1, "Music\\ELO\\Time\\01. ELO - First.mp3", 10000, ".mp3", [lengthOne]),
                        new Soulseek.File(2, "Music\\ELO\\Time\\02. ELO - Second.mp3", 10000, ".mp3", [lengthTwo]),
                    ]),
                new(
                    username: "user2",
                    token: 2,
                    hasFreeUploadSlot: true,
                    uploadSpeed: 100,
                    queueLength: 0,
                    fileList:
                    [
                        new Soulseek.File(3, "Shares\\Electric Light Orchestra\\Time\\01. ELO - First.mp3", 10000, ".mp3", [lengthOne]),
                        new Soulseek.File(4, "Shares\\Electric Light Orchestra\\Time\\02. ELO - Second.mp3", 10000, ".mp3", [lengthTwo]),
                    ]),
            };
            var testClient = new ClientTests.MockSoulseekClient(index);
            var outputDir = Path.Combine(Path.GetTempPath(), "slsk-download-album-groups-" + Guid.NewGuid());
            Directory.CreateDirectory(outputDir);

            try
            {
                var engineSettings = new EngineSettings { Username = "test_user", Password = "test_pass" };
                var rootSettings = new DownloadSettings();
                rootSettings.Output.ParentDir = outputDir;
                rootSettings.Search.NoBrowseFolder = true;

                var songGroupsJob = new AlbumGroupsJob(new AlbumQuery { Artist = "ELO" });
                var clientManager = TestHelpers.CreateMockClientManager(testClient, engineSettings);
                var app = new DownloadEngine(engineSettings, clientManager);
                var searchedAlbumJobs = 0;
                var albumDownloadsStarted = 0;
                app.Events.JobStateChanged += change =>
                {
                    if (change.ActivityPhase == JobActivityPhase.Searching
                        && change.Job.Kind == Sockseek.Core.Snapshots.JobSnapshotKind.Album)
                        searchedAlbumJobs++;
                    else if (change.ActivityPhase == JobActivityPhase.Downloading
                        && change.Job.Kind == Sockseek.Core.Snapshots.JobSnapshotKind.Album)
                        albumDownloadsStarted++;
                };
                app.Enqueue(songGroupsJob, rootSettings);
                app.CompleteEnqueue();

                await app.RunAsync(CancellationToken.None);

                Assert.AreEqual(JobTerminalOutcome.Succeeded, songGroupsJob.TerminalOutcome);
                Assert.IsTrue(songGroupsJob.Albums.Count > 0, "Album group should produce resolved album candidates.");
                Assert.AreEqual(0, searchedAlbumJobs, "Resolved album-groups candidates should not run a second album search.");
                Assert.IsTrue(albumDownloadsStarted > 0, "Resolved album-groups candidates should still enter album download.");
                Assert.IsTrue(Directory.GetFiles(outputDir, "*", SearchOption.AllDirectories).Length > 0,
                    "Album group should download files from the resolved candidate album.");
            }
            finally
            {
                if (Directory.Exists(outputDir))
                    Directory.Delete(outputDir, true);
            }
        }

        // Bug: DownloadEngine calls extractor.RemoveTrackFromSource(new SongJob{...}) when a
        // JobList's directSongs all succeed. SongJob.LineNumber defaults to 1, so idx = 0,
        // which erases lines[0] = the CSV header instead of being a no-op.
        [TestMethod]
        public async Task CsvInput_SongDownload_RemoveFromSource_PreservesHeader()
        {
            Console.ResetColor();
            Console.OutputEncoding = Encoding.UTF8;

            var testClient = new ClientTests.MockSoulseekClient(TestHelpers.CreateTestIndex());
            var outputDir = Path.Combine(Path.GetTempPath(), "slsk-csv-song-rfs-" + Guid.NewGuid());
            var csvPath   = Path.GetTempFileName() + ".csv";
            Directory.CreateDirectory(outputDir);
            // testartist - testsong is in CreateTestIndex (user3)
            File.WriteAllText(csvPath, "artist,title\ntestartist,testsong\n");

            try
            {
                var engineSettings = new EngineSettings { Username = "test_user", Password = "test_pass" };
                var rootSettings = new DownloadSettings();
                rootSettings.Extraction.Input = csvPath;
                rootSettings.Extraction.RemoveTracksFromSource = true;
                rootSettings.Output.ParentDir = outputDir;

                var clientManager = TestHelpers.CreateMockClientManager(testClient, engineSettings);
                var app = new DownloadEngine(engineSettings, clientManager);
                app.Enqueue(new ExtractJob(csvPath, InputType.None), rootSettings);
                app.CompleteEnqueue();
                await app.RunAsync(CancellationToken.None);

                var lines = File.ReadAllLines(csvPath);
                Assert.IsTrue(lines.Length > 0, "CSV file should not be empty after removal");
                Assert.IsTrue(lines[0].Contains("artist") || lines[0].Contains("title"),
                    $"Header was erased by list-level cleanup. First line: '{lines[0]}'");
            }
            finally
            {
                if (Directory.Exists(outputDir)) Directory.Delete(outputDir, true);
                if (File.Exists(csvPath)) File.Delete(csvPath);
            }
        }

        // Bug: DownloadEngine only calls RemoveTrackFromSource for SongJobs inside a JobList's
        // directSongs, never for AlbumJobs. An album row in the CSV is never cleared after
        // a successful album download.
        [TestMethod]
        public async Task CsvInput_AlbumDownload_RemoveFromSource_ClearsAlbumRow()
        {
            Console.ResetColor();
            Console.OutputEncoding = Encoding.UTF8;

            var testClient = new ClientTests.MockSoulseekClient(TestHelpers.CreateTestIndex());
            var outputDir = Path.Combine(Path.GetTempPath(), "slsk-csv-album-rfs-" + Guid.NewGuid());
            var csvPath   = Path.GetTempFileName() + ".csv";
            Directory.CreateDirectory(outputDir);
            // testartist / testalbum is in CreateTestIndex (user3, folder "(2011) testalbum [MP3]")
            File.WriteAllText(csvPath, "artist,title,album\ntestartist,,testalbum\n");

            try
            {
                var engineSettings = new EngineSettings { Username = "test_user", Password = "test_pass" };
                var rootSettings = new DownloadSettings();
                rootSettings.Extraction.Input = csvPath;
                rootSettings.Extraction.RemoveTracksFromSource = true;
                rootSettings.Output.ParentDir = outputDir;

                var clientManager = TestHelpers.CreateMockClientManager(testClient, engineSettings);
                var app = new DownloadEngine(engineSettings, clientManager);
                app.Enqueue(new ExtractJob(csvPath, InputType.None), rootSettings);
                app.CompleteEnqueue();
                await app.RunAsync(CancellationToken.None);

                var lines = File.ReadAllLines(csvPath);
                Assert.IsTrue(lines.Length >= 2, "CSV should still have at least 2 lines (header + data)");
                Assert.AreEqual("artist,title,album", lines[0], "Header must be preserved");
                Assert.AreEqual(",,", lines[1],
                    $"Album row should be cleared after successful download, but got: '{lines[1]}'");
            }
            finally
            {
                if (Directory.Exists(outputDir)) Directory.Delete(outputDir, true);
                if (File.Exists(csvPath)) File.Delete(csvPath);
            }
        }

        // Bug: the fan-out branch only called MaybeRemoveFromSource on succeeded jobs, not already-existing skips.
        // Songs that are skipped because they already exist on disk were never removed from the CSV.
        [TestMethod]
        public async Task CsvInput_SongAlreadyExists_RemoveFromSource_ClearsSongRow()
        {
            Console.ResetColor();
            Console.OutputEncoding = Encoding.UTF8;

            var musicRoot = Path.Combine(Path.GetTempPath(), "slsk-csv-song-ae-music-" + Guid.NewGuid());
            var outputDir = Path.Combine(Path.GetTempPath(), "slsk-csv-song-ae-out-" + Guid.NewGuid());
            var csvPath   = Path.GetTempFileName() + ".csv";
            Directory.CreateDirectory(musicRoot);
            Directory.CreateDirectory(outputDir);
            File.WriteAllBytes(Path.Combine(musicRoot, "Artist - Track.mp3"), TestHelpers.EmptyMp3Bytes);
            File.WriteAllText(csvPath, "artist,title\nArtist,Track\n");

            var testClient = ClientTests.MockSoulseekClient.FromLocalPaths(useTags: false, musicRoot);

            try
            {
                var eng = new EngineSettings { Username = "test_user", Password = "test_pass" };

                // Run 1: download so the file lands in outputDir.
                var dl1 = new DownloadSettings();
                dl1.Extraction.Input = csvPath;
                dl1.Output.ParentDir = outputDir;
                var cm1 = TestHelpers.CreateMockClientManager(testClient, eng);
                var app1 = new DownloadEngine(eng, cm1);
                app1.Enqueue(new ExtractJob(csvPath, InputType.None), dl1);
                app1.CompleteEnqueue();
                await app1.RunAsync(CancellationToken.None);

                // Run 2: file exists → AlreadyExists; with RemoveFromSource the CSV row must be cleared.
                var dl2 = new DownloadSettings();
                dl2.Extraction.Input = csvPath;
                dl2.Extraction.RemoveTracksFromSource = true;
                dl2.Output.ParentDir = outputDir;
                dl2.Skip.SkipExisting = true;
                dl2.Skip.SkipMusicDirs = [outputDir];
                var cm2 = TestHelpers.CreateMockClientManager(testClient, eng);
                var app2 = new DownloadEngine(eng, cm2);
                app2.Enqueue(new ExtractJob(csvPath, InputType.None), dl2);
                app2.CompleteEnqueue();
                await app2.RunAsync(CancellationToken.None);

                var lines = File.ReadAllLines(csvPath);
                Assert.AreEqual("artist,title", lines[0], "Header must be preserved");
                Assert.AreEqual(",", lines[1],
                    $"Song row should be cleared when AlreadyExists, but got: '{lines[1]}'");
            }
            finally
            {
                if (Directory.Exists(musicRoot)) Directory.Delete(musicRoot, true);
                if (Directory.Exists(outputDir)) Directory.Delete(outputDir, true);
                if (File.Exists(csvPath)) File.Delete(csvPath);
            }
        }

        [TestMethod]
        public async Task SongInput_SkipMusicDir_SkipsMatchingLibraryTrack()
        {
            var sourceRoot = Path.Combine(Path.GetTempPath(), "slsk-smd-song-source-" + Guid.NewGuid());
            var musicDir = Path.Combine(Path.GetTempPath(), "slsk-smd-song-library-" + Guid.NewGuid());
            var outputDir = Path.Combine(Path.GetTempPath(), "slsk-smd-song-out-" + Guid.NewGuid());
            Directory.CreateDirectory(sourceRoot);
            Directory.CreateDirectory(musicDir);
            Directory.CreateDirectory(outputDir);
            File.WriteAllBytes(Path.Combine(sourceRoot, "Existing Artist - Existing Song.mp3"), TestHelpers.EmptyMp3Bytes);
            var existingPath = Path.Combine(musicDir, "Existing Artist - Existing Song.mp3");
            File.WriteAllBytes(existingPath, TestHelpers.EmptyMp3Bytes);

            try
            {
                var engineSettings = new EngineSettings { Username = "test_user", Password = "test_pass" };
                var settings = new DownloadSettings();
                settings.Output.ParentDir = outputDir;
                settings.Skip.SkipExisting = true;
                settings.Skip.SkipMusicDirs = [musicDir];
                var song = new SongJob(new SongQuery { Artist = "Existing Artist", Title = "Existing Song" });

                var client = LocalFilesSoulseekClient.FromLocalPaths(useTags: false, slowMode: false, failDownloads: 10, sourceRoot);
                var app = new DownloadEngine(engineSettings, TestHelpers.CreateMockClientManager(client, engineSettings));
                app.Enqueue(song, settings);
                app.CompleteEnqueue();

                await app.RunAsync(CancellationToken.None);

                Assert.IsTrue(song.IsSkippedAlreadyExists);
                Assert.AreEqual(existingPath, song.DownloadPath);
                Assert.AreEqual(0, Directory.GetFiles(outputDir, "*.mp3", SearchOption.AllDirectories).Length);
            }
            finally
            {
                if (Directory.Exists(sourceRoot)) Directory.Delete(sourceRoot, true);
                if (Directory.Exists(musicDir)) Directory.Delete(musicDir, true);
                if (Directory.Exists(outputDir)) Directory.Delete(outputDir, true);
            }
        }

        private sealed class MemoryDownloadRecord : IDownloadRecord
        {
            public readonly System.Collections.Concurrent.ConcurrentDictionary<string, RecordedDownload> Rows = new();
            public ValueTask<IReadOnlyDictionary<string, RecordedDownload>> FindAsync(IReadOnlyCollection<string> keys, CancellationToken cancellationToken)
                => new(keys.Where(Rows.ContainsKey).ToDictionary(key => key, key => Rows[key]));
            public void Add(RecordedDownload download) => Rows[download.Key] = download;
        }

        [TestMethod]
        public async Task ServerRecord_SkipsWhatWasDownloadedBefore_WhereverItIsAskedForAgain()
        {
            var sourceRoot = Path.Combine(Path.GetTempPath(), "slsk-record-source-" + Guid.NewGuid());
            var firstOutput = Path.Combine(Path.GetTempPath(), "slsk-record-out1-" + Guid.NewGuid());
            var secondOutput = Path.Combine(Path.GetTempPath(), "slsk-record-out2-" + Guid.NewGuid());
            Directory.CreateDirectory(sourceRoot);
            File.WriteAllBytes(Path.Combine(sourceRoot, "Some Artist - Some Song.mp3"), TestHelpers.EmptyMp3Bytes);

            try
            {
                var engineSettings = new EngineSettings { Username = "test_user", Password = "test_pass" };
                var record = new MemoryDownloadRecord();
                async Task<SongJob> Run(string outputDir, bool skipExisting, string artist = "Some Artist", bool downloadAgain = false)
                {
                    var settings = new DownloadSettings();
                    settings.Output.ParentDir = outputDir;
                    settings.Skip.SkipExisting = skipExisting;
                    var song = new SongJob(new SongQuery { Artist = artist, Title = "Some Song" });
                    if (downloadAgain) song.CanBeSkippedOverride = false;
                    var client = LocalFilesSoulseekClient.FromLocalPaths(useTags: false, slowMode: false, failDownloads: 0, sourceRoot);
                    await using var app = new DownloadEngine(engineSettings, TestHelpers.CreateMockClientManager(client, engineSettings), record: record);
                    app.Enqueue(song, settings);
                    app.CompleteEnqueue();
                    await app.RunAsync(CancellationToken.None);
                    return song;
                }

                var first = await Run(firstOutput, skipExisting: true);
                Assert.IsTrue(first.IsSuccessfulTerminal);
                var row = record.Rows.Values.Single();
                Assert.AreEqual(first.DownloadPath, row.Path);

                // Asked for again with another spelling and into another folder: the record is enough,
                // and stays enough once the file has been moved away.
                File.Delete(first.DownloadPath!);
                var again = await Run(secondOutput, skipExisting: true, artist: "SOME ARTIST ");
                Assert.IsTrue(again.IsSkippedAlreadyExists);
                Assert.AreEqual(ExistingFileSource.DownloadRecord, again.ExistingFileSource);
                Assert.AreEqual(row.DownloadedAt, again.RecordedAt);
                Assert.IsFalse(Directory.Exists(secondOutput) && Directory.GetFiles(secondOutput, "*.mp3", SearchOption.AllDirectories).Length > 0);

                // Skipping off downloads it, and the record then points at the new copy.
                var forced = await Run(secondOutput, skipExisting: false);
                Assert.IsTrue(forced.IsSuccessfulTerminal);
                Assert.AreEqual(forced.DownloadPath, record.Rows.Values.Single().Path);

                // So does a job that asks to be downloaded again, but it replaces no file.
                File.WriteAllText(forced.DownloadPath!, "edited");
                var requestedAgain = await Run(secondOutput, skipExisting: true, downloadAgain: true);
                Assert.IsTrue(requestedAgain.IsSuccessfulTerminal && !requestedAgain.IsSkippedAlreadyExists);
                Assert.IsTrue(File.Exists(requestedAgain.DownloadPath));
                Assert.AreEqual("edited", File.ReadAllText(forced.DownloadPath!));
            }
            finally
            {
                foreach (var dir in new[] { sourceRoot, firstOutput, secondOutput })
                    if (Directory.Exists(dir)) Directory.Delete(dir, true);
            }
        }

        [TestMethod]
        public async Task JobListInput_SkipMusicDir_SkipsMatchingLibraryTracks()
        {
            var sourceRoot = Path.Combine(Path.GetTempPath(), "slsk-smd-list-source-" + Guid.NewGuid());
            var musicDir = Path.Combine(Path.GetTempPath(), "slsk-smd-list-library-" + Guid.NewGuid());
            var outputDir = Path.Combine(Path.GetTempPath(), "slsk-smd-list-out-" + Guid.NewGuid());
            Directory.CreateDirectory(sourceRoot);
            Directory.CreateDirectory(musicDir);
            Directory.CreateDirectory(outputDir);
            File.WriteAllBytes(Path.Combine(sourceRoot, "Artist One - First Song.mp3"), TestHelpers.EmptyMp3Bytes);
            File.WriteAllBytes(Path.Combine(sourceRoot, "Artist Two - Second Song.mp3"), TestHelpers.EmptyMp3Bytes);
            var firstExistingPath = Path.Combine(musicDir, "Artist One - First Song.mp3");
            var secondExistingPath = Path.Combine(musicDir, "Artist Two - Second Song.mp3");
            File.WriteAllBytes(firstExistingPath, TestHelpers.EmptyMp3Bytes);
            File.WriteAllBytes(secondExistingPath, TestHelpers.EmptyMp3Bytes);

            try
            {
                var engineSettings = new EngineSettings { Username = "test_user", Password = "test_pass" };
                var settings = new DownloadSettings();
                settings.Output.ParentDir = outputDir;
                settings.Skip.SkipExisting = true;
                settings.Skip.SkipMusicDirs = [musicDir];
                var firstSong = new SongJob(new SongQuery { Artist = "Artist One", Title = "First Song" });
                var secondSong = new SongJob(new SongQuery { Artist = "Artist Two", Title = "Second Song" });
                var list = new JobList("skip music dir list", [firstSong, secondSong]);

                var client = LocalFilesSoulseekClient.FromLocalPaths(useTags: false, slowMode: false, failDownloads: 10, sourceRoot);
                var app = new DownloadEngine(engineSettings, TestHelpers.CreateMockClientManager(client, engineSettings));
                app.Enqueue(list, settings);
                app.CompleteEnqueue();

                await app.RunAsync(CancellationToken.None);

                Assert.IsTrue(firstSong.IsSkippedAlreadyExists);
                Assert.IsTrue(secondSong.IsSkippedAlreadyExists);
                Assert.AreEqual(firstExistingPath, firstSong.DownloadPath);
                Assert.AreEqual(secondExistingPath, secondSong.DownloadPath);
                Assert.AreEqual(0, Directory.GetFiles(outputDir, "*.mp3", SearchOption.AllDirectories).Length);
            }
            finally
            {
                if (Directory.Exists(sourceRoot)) Directory.Delete(sourceRoot, true);
                if (Directory.Exists(musicDir)) Directory.Delete(musicDir, true);
                if (Directory.Exists(outputDir)) Directory.Delete(outputDir, true);
            }
        }

        [TestMethod]
        public async Task AlbumInput_SkipMusicDir_SkipsMatchingLibraryAlbum()
        {
            var sourceRoot = Path.Combine(Path.GetTempPath(), "slsk-smd-album-source-" + Guid.NewGuid());
            var sourceAlbumDir = Path.Combine(sourceRoot, "Existing Artist", "Existing Album");
            var musicDir = Path.Combine(Path.GetTempPath(), "slsk-smd-album-library-" + Guid.NewGuid());
            var libraryAlbumDir = Path.Combine(musicDir, "Existing Artist", "Existing Album");
            var outputDir = Path.Combine(Path.GetTempPath(), "slsk-smd-album-out-" + Guid.NewGuid());
            Directory.CreateDirectory(sourceAlbumDir);
            Directory.CreateDirectory(libraryAlbumDir);
            Directory.CreateDirectory(outputDir);
            File.WriteAllBytes(Path.Combine(sourceAlbumDir, "01. Existing Artist - First Song.mp3"), TestHelpers.EmptyMp3Bytes);
            File.WriteAllBytes(Path.Combine(sourceAlbumDir, "02. Existing Artist - Second Song.mp3"), TestHelpers.EmptyMp3Bytes);
            File.WriteAllBytes(Path.Combine(libraryAlbumDir, "01. Existing Artist - First Song.mp3"), TestHelpers.EmptyMp3Bytes);
            File.WriteAllBytes(Path.Combine(libraryAlbumDir, "02. Existing Artist - Second Song.mp3"), TestHelpers.EmptyMp3Bytes);

            try
            {
                var engineSettings = new EngineSettings { Username = "test_user", Password = "test_pass" };
                var settings = new DownloadSettings();
                settings.Output.ParentDir = outputDir;
                settings.Skip.SkipExisting = true;
                settings.Skip.SkipMusicDirs = [musicDir];
                var album = new AlbumJob(new AlbumQuery { Artist = "Existing Artist", Album = "Existing Album" });

                var client = LocalFilesSoulseekClient.FromLocalPaths(useTags: false, slowMode: false, failDownloads: 10, sourceRoot);
                var app = new DownloadEngine(engineSettings, TestHelpers.CreateMockClientManager(client, engineSettings));
                app.Enqueue(album, settings);
                app.CompleteEnqueue();

                await app.RunAsync(CancellationToken.None);

                Assert.IsTrue(album.IsSkippedAlreadyExists);
                Assert.AreEqual(libraryAlbumDir, album.DownloadPath);
                Assert.AreEqual(0, Directory.GetFiles(outputDir, "*.mp3", SearchOption.AllDirectories).Length);
            }
            finally
            {
                if (Directory.Exists(sourceRoot)) Directory.Delete(sourceRoot, true);
                if (Directory.Exists(musicDir)) Directory.Delete(musicDir, true);
                if (Directory.Exists(outputDir)) Directory.Delete(outputDir, true);
            }
        }

        // Regression guard: albums with AlreadyExists should also be cleared (this already works via
        // the else-branch / post-ProcessJob path, but keep it tested).
        [TestMethod]
        public async Task CsvInput_AlbumAlreadyExists_RemoveFromSource_ClearsAlbumRow()
        {
            Console.ResetColor();
            Console.OutputEncoding = Encoding.UTF8;

            var musicRoot = Path.Combine(Path.GetTempPath(), "slsk-csv-album-ae-music-" + Guid.NewGuid());
            var albumDir  = Path.Combine(musicRoot, "TestArtist", "TestAlbum");
            var outputDir = Path.Combine(Path.GetTempPath(), "slsk-csv-album-ae-out-" + Guid.NewGuid());
            var csvPath   = Path.GetTempFileName() + ".csv";
            Directory.CreateDirectory(albumDir);
            Directory.CreateDirectory(outputDir);
            File.WriteAllBytes(Path.Combine(albumDir, "01. TestArtist - Track1.mp3"), TestHelpers.EmptyMp3Bytes);
            File.WriteAllBytes(Path.Combine(albumDir, "02. TestArtist - Track2.mp3"), TestHelpers.EmptyMp3Bytes);
            File.WriteAllText(csvPath, "artist,title,album\nTestArtist,,TestAlbum\n");

            var testClient = ClientTests.MockSoulseekClient.FromLocalPaths(useTags: false, musicRoot);

            try
            {
                var eng = new EngineSettings { Username = "test_user", Password = "test_pass" };

                // Run 1: download so the album folder lands in outputDir.
                var dl1 = new DownloadSettings();
                dl1.Extraction.Input = csvPath;
                dl1.Output.ParentDir = outputDir;
                var cm1 = TestHelpers.CreateMockClientManager(testClient, eng);
                var app1 = new DownloadEngine(eng, cm1);
                app1.Enqueue(new ExtractJob(csvPath, InputType.None), dl1);
                app1.CompleteEnqueue();
                await app1.RunAsync(CancellationToken.None);

                // Run 2: album folder exists → AlreadyExists; CSV row must be cleared.
                var dl2 = new DownloadSettings();
                dl2.Extraction.Input = csvPath;
                dl2.Extraction.RemoveTracksFromSource = true;
                dl2.Output.ParentDir = outputDir;
                dl2.Skip.SkipExisting = true;
                var cm2 = TestHelpers.CreateMockClientManager(testClient, eng);
                var app2 = new DownloadEngine(eng, cm2);
                app2.Enqueue(new ExtractJob(csvPath, InputType.None), dl2);
                app2.CompleteEnqueue();
                await app2.RunAsync(CancellationToken.None);

                var lines = File.ReadAllLines(csvPath);
                Assert.AreEqual("artist,title,album", lines[0], "Header must be preserved");
                Assert.AreEqual(",,", lines[1],
                    $"Album row should be cleared when AlreadyExists, but got: '{lines[1]}'");
            }
            finally
            {
                if (Directory.Exists(musicRoot)) Directory.Delete(musicRoot, true);
                if (Directory.Exists(outputDir)) Directory.Delete(outputDir, true);
                if (File.Exists(csvPath)) File.Delete(csvPath);
            }
        }

        [TestMethod]
        public async Task AlbumGroupsJob_FailsWhenNoAlbumsAreFound()
        {
            var testClient = new ClientTests.MockSoulseekClient([]);
            var outputDir = Path.Combine(Path.GetTempPath(), "slsk-empty-album-groups-" + Guid.NewGuid());
            Directory.CreateDirectory(outputDir);

            try
            {
                var engineSettings = new EngineSettings { Username = "test_user", Password = "test_pass" };
                var rootSettings = new DownloadSettings();
                rootSettings.Output.ParentDir = outputDir;
                rootSettings.Search.MinGroupShares = 1;

                var songGroupsJob = new AlbumGroupsJob(new AlbumQuery { Artist = "Missing Artist" });
                var clientManager = TestHelpers.CreateMockClientManager(testClient, engineSettings);
                var app = new DownloadEngine(engineSettings, clientManager);

                app.Enqueue(songGroupsJob, rootSettings);
                app.CompleteEnqueue();

                await app.RunAsync(CancellationToken.None);

                Assert.IsTrue(songGroupsJob.IsUnsuccessfulTerminal);
                Assert.AreEqual(JobFailureReason.NoSearchResults, songGroupsJob.FailureReason);
                Assert.AreEqual(0, songGroupsJob.Albums.Count);
            }
            finally
            {
                if (Directory.Exists(outputDir))
                    Directory.Delete(outputDir, true);
            }
        }

        [TestMethod]
        public async Task SongGroupsJob_DownloadsResolvedSongCandidatesWithoutResearchingThem()
        {
            var length = new Soulseek.FileAttribute(Soulseek.FileAttributeType.Length, 180);
            var index = new List<Soulseek.SearchResponse>
            {
                new(
                    username: "user1",
                    token: 1,
                    hasFreeUploadSlot: true,
                    uploadSpeed: 100,
                    queueLength: 0,
                    fileList:
                    [
                        new Soulseek.File(1, "Music\\ELO\\01. ELO - Blue Sky.mp3", 10000, ".mp3", [length]),
                    ]),
                new(
                    username: "user2",
                    token: 2,
                    hasFreeUploadSlot: true,
                    uploadSpeed: 100,
                    queueLength: 0,
                    fileList:
                    [
                        new Soulseek.File(2, "Shares\\Electric Light Orchestra\\01. ELO - Blue Sky.mp3", 10000, ".mp3", [length]),
                    ]),
            };
            var testClient = new ClientTests.MockSoulseekClient(index);
            var outputDir = Path.Combine(Path.GetTempPath(), "slsk-download-group-" + Guid.NewGuid());
            Directory.CreateDirectory(outputDir);

            try
            {
                var engineSettings = new EngineSettings { Username = "test_user", Password = "test_pass" };
                var rootSettings = new DownloadSettings();
                rootSettings.Output.ParentDir = outputDir;
                rootSettings.Search.MinGroupShares = 1;
                rootSettings.Skip.SkipExisting = false;

                var songGroupsJob = new SongGroupsJob(new SongQuery { Artist = "ELO", Title = "Blue Sky" });
                var clientManager = TestHelpers.CreateMockClientManager(testClient, engineSettings);
                var app = new DownloadEngine(engineSettings, clientManager);

                var songSearchesStarted = 0;
                var downloadsStarted = 0;
                app.Events.JobStateChanged += change =>
                {
                    if (change.Job.Kind == Sockseek.Core.Snapshots.JobSnapshotKind.Song
                        && change.ActivityPhase == JobActivityPhase.Searching)
                        songSearchesStarted++;
                };
                app.Events.DownloadStarted += _ => Interlocked.Increment(ref downloadsStarted);
                app.Enqueue(songGroupsJob, rootSettings);
                app.CompleteEnqueue();

                await app.RunAsync(CancellationToken.None);

                Assert.IsTrue(songGroupsJob.Songs.Count > 0, "Song Groups should produce resolved song candidates.");
                Assert.AreEqual(0, songSearchesStarted, "Resolved group child songs should not run a second song search.");
                Assert.IsTrue(downloadsStarted > 0, "Resolved group child songs should still download.");
            }
            finally
            {
                if (Directory.Exists(outputDir))
                    Directory.Delete(outputDir, true);
            }
        }

    }
}
