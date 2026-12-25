using Sockseek.Api;
using Sockseek.Core;
using Sockseek.Core.Diagnostics;
using Sockseek.Core.Models;
using Sockseek.Core.Services;

namespace Tests.Extractors
{
    [TestClass]
    public class ListExtractorTests
    {
        private string _tempList = "";

        [TestInitialize]
        public void Setup()
        {
            _tempList = Path.GetTempFileName() + ".txt";
        }

        [TestCleanup]
        public void Cleanup()
        {
            if (File.Exists(_tempList)) File.Delete(_tempList);
        }

        [TestMethod]
        public async Task ExtractAsync_AlbumLineWithAlbumTrackCountCondition_SetsExtractorFolderCond()
        {
            File.WriteAllText(_tempList, "a:\"some album\"    album-track-count=10");

            var extractor = new ListExtractor();
            var config = TestHelpers.CreateDefaultSettings().Download;

            var result = await extractor.ExtractAsync(_tempList, config.Extraction);
            var jobList = (JobList)result;
            var ej = (ExtractJob)jobList.Jobs[0];

            Assert.IsNotNull(ej.ExtractorFolderCond, "album-track-count in list.txt conditions is silently dropped (ExtractorFolderCond is null)");
            Assert.AreEqual(10, ej.ExtractorFolderCond.MinTrackCount);
            Assert.AreEqual(10, ej.ExtractorFolderCond.MaxTrackCount);
        }

        [TestMethod]
        [DataRow("Artist - Album  format = flac; album-track-count >= 8  br >= 320", "Artist - Album")]
        [DataRow("\"Artist - Album  Deluxe\"    format=flac;album-track-count>=8    br>=320", "Artist - Album  Deluxe")]
        [DataRow("Artist - Album\tformat=flac;album-track-count>=8\tbr>=320", "Artist - Album")]
        public async Task ExtractAsync_ListColumns_KeepSpacesWithinFields(string line, string expectedInput)
        {
            File.WriteAllText(_tempList, line);

            var extractor = new ListExtractor();
            var config = TestHelpers.CreateDefaultSettings().Download;
            var result = (JobList)await extractor.ExtractAsync(_tempList, config.Extraction);
            var job = (ExtractJob)result.Jobs.Single();

            Assert.AreEqual(expectedInput, job.Input);
            CollectionAssert.AreEqual(new[] { "flac" }, job.ExtractorCond?.Formats);
            Assert.AreEqual(8, job.ExtractorFolderCond?.MinTrackCount);
            Assert.AreEqual(320, job.ExtractorPrefCond?.MinBitrate);
        }

        [TestMethod]
        [DataRow("Artist - Album  format=flac  br>=320  extra", "Expected at most 3 fields, found 4.")]
        [DataRow("Artist - Album  \"\"  br>=320  extra", "Expected at most 3 fields, found 4.")]
        [DataRow("Artist - Album  unknown=true", "Unknown condition 'unknown=true'")]
        [DataRow("Artist - Album  format=flac  br>=fast", "fast")]
        [DataRow("\"Artist - Album", "Unclosed double quote.")]
        [DataRow("s:", "Missing input field.")]
        [DataRow("\"\"  format=flac", "Missing input field.")]
        public async Task ExtractAsync_MalformedLine_ReportsFileAndLine(string line, string reason)
        {
            File.WriteAllLines(_tempList, ["# comment", "Earlier Album", line, "Later Album"]);

            var extractor = new ListExtractor();
            var config = TestHelpers.CreateDefaultSettings().Download;
            var error = await Assert.ThrowsExactlyAsync<InvalidDataException>(
                () => extractor.ExtractAsync(_tempList, config.Extraction));

            var summary = ExceptionText.Summary(error);
            StringAssert.Contains(summary, $"'{_tempList}' at line 3");
            StringAssert.Contains(summary, reason);
        }

        [TestMethod]
        public async Task ExtractAsync_ModePrefixes_SetExplicitRequestedModeOverrides()
        {
            File.WriteAllText(_tempList,
                "s: Artist - Song\n" +
                "a:\"Artist - Album\"\n" +
                "\"Artist - Default\"");

            var extractor = new ListExtractor();
            var config = TestHelpers.CreateDefaultSettings().Download;

            var result = await extractor.ExtractAsync(_tempList, config.Extraction);
            var jobList = (JobList)result;

            Assert.AreEqual(3, jobList.Jobs.Count);
            Assert.AreEqual(ExtractionMode.Song, ((ExtractJob)jobList.Jobs[0]).RequestedModeOverride);
            Assert.AreEqual("Artist - Song", ((ExtractJob)jobList.Jobs[0]).Input);
            Assert.AreEqual(ExtractionMode.Album, ((ExtractJob)jobList.Jobs[1]).RequestedModeOverride);
            Assert.IsNull(((ExtractJob)jobList.Jobs[2]).RequestedModeOverride);
        }

        [TestMethod]
        public async Task ExtractAsync_AlbumPrefix_DoesNotRewriteInputWithHiddenProtocol()
        {
            File.WriteAllText(_tempList, "a:\"Artist - Album\"");

            var extractor = new ListExtractor();
            var config = TestHelpers.CreateDefaultSettings().Download;

            var result = await extractor.ExtractAsync(_tempList, config.Extraction);
            var jobList = (JobList)result;
            var ej = (ExtractJob)jobList.Jobs[0];

            Assert.AreEqual("Artist - Album", ej.Input);
        }

        [TestMethod]
        public async Task ExtractAsync_AlbumLineWithAlbumTrackCountGe_SetsMinOnly()
        {
            File.WriteAllText(_tempList, "a:\"some album\"    album-track-count>=8");

            var extractor = new ListExtractor();
            var config = TestHelpers.CreateDefaultSettings().Download;

            var result = await extractor.ExtractAsync(_tempList, config.Extraction);
            var jobList = (JobList)result;
            var ej = (ExtractJob)jobList.Jobs[0];

            Assert.IsNotNull(ej.ExtractorFolderCond);
            Assert.AreEqual(8,  ej.ExtractorFolderCond.MinTrackCount);
            Assert.IsNull(ej.ExtractorFolderCond.MaxTrackCount);
        }

        [TestMethod]
        public async Task ExtractAsync_AlbumLineWithStrictAlbumAndTrackCount_TrackCountInFolderCondStrictAlbumInFileCond()
        {
            // strict-album stays in FileConditions; album-track-count goes to FolderConditions
            File.WriteAllText(_tempList, "a:\"some album\"    strict-album=true;album-track-count=10");

            var extractor = new ListExtractor();
            var config = TestHelpers.CreateDefaultSettings().Download;

            var result = await extractor.ExtractAsync(_tempList, config.Extraction);
            var jobList = (JobList)result;
            var ej = (ExtractJob)jobList.Jobs[0];

            Assert.IsNotNull(ej.ExtractorFolderCond);
            Assert.AreEqual(10,  ej.ExtractorFolderCond.MinTrackCount);
            Assert.AreEqual(10,  ej.ExtractorFolderCond.MaxTrackCount);
            Assert.IsTrue(ej.ExtractorCond?.StrictAlbum == true);
        }

        [TestMethod]
        public async Task ExtractAsync_ConfigDirVariable_ResolvesListPath()
        {
            var configDir = Path.GetDirectoryName(_tempList)!;
            var listName = Path.GetFileName(_tempList);
            File.WriteAllText(_tempList, "Title");

            var extractor = new ListExtractor(new PathVariableContext(ConfigDir: configDir));
            var config = TestHelpers.CreateDefaultSettings().Download;

            var result = await extractor.ExtractAsync("{configdir}/" + listName, config.Extraction);
            var jobList = (JobList)result;

            Assert.AreEqual(1, jobList.Jobs.Count);
        }
    }


    [TestClass]
    public class SoulseekExtractorTests
    {
        [TestMethod]
        public void InputMatches_SlskUrl_ReturnsTrue()
        {
            Assert.IsTrue(SoulseekExtractor.InputMatches("slsk://user/path/to/file.mp3"));
        }

        [TestMethod]
        public void InputMatches_SlskUrlCaseInsensitive_ReturnsTrue()
        {
            Assert.IsTrue(SoulseekExtractor.InputMatches("SLSK://user/path/file.mp3"));
        }

        [TestMethod]
        public void InputMatches_HttpUrl_ReturnsFalse()
        {
            Assert.IsFalse(SoulseekExtractor.InputMatches("https://example.com/file.mp3"));
        }

        [TestMethod]
        public void InputMatches_PlainString_ReturnsFalse()
        {
            Assert.IsFalse(SoulseekExtractor.InputMatches("artist - title"));
        }

        [TestMethod]
        public async Task ExtractAsync_FileLink_CreatesDirectDownload()
        {
            var extractor = new SoulseekExtractor();
            var config = TestHelpers.CreateDefaultSettings().Download;
            var result = await extractor.ExtractAsync("slsk://someuser/Music/Artist/Song.mp3", config.Extraction);

            Assert.IsInstanceOfType<RemoteFileJob>(result);
            var remote = (RemoteFileJob)result;
            Assert.AreEqual("someuser", remote.Target.Username);
            Assert.AreEqual(@"Music\Artist\Song.mp3", remote.Target.Filename);
        }

        [TestMethod]
        public async Task ExtractAsync_FolderLink_CreatesRemoteDirectory()
        {
            var extractor = new SoulseekExtractor();
            var config = TestHelpers.CreateDefaultSettings().Download;
            var result = await extractor.ExtractAsync("slsk://someuser/Music/Artist/Album/", config.Extraction);

            Assert.IsInstanceOfType<RemoteDirectoryJob>(result);
            var remote = (RemoteDirectoryJob)result;
            Assert.IsInstanceOfType<RemoteDirectorySource.PeerDirectory>(remote.Source);
            var source = (RemoteDirectorySource.PeerDirectory)remote.Source;
            Assert.AreEqual("someuser", source.Directory.Username);
            Assert.AreEqual(@"Music\Artist\Album", source.Directory.FolderPath);
        }

        [TestMethod]
        public async Task ExtractAsync_WithAlbumConfig_CreatesAlbumType()
        {
            var extractor = new SoulseekExtractor();
            var config = TestHelpers.CreateDefaultSettings().Download;
            config.Extraction.RequestedMode = ExtractionMode.Album;
            var result = await extractor.ExtractAsync("slsk://someuser/Music/Song.mp3", config.Extraction);

            Assert.IsInstanceOfType(result, typeof(AlbumJob));
        }

        [TestMethod]
        public async Task ExtractAsync_FileLink_SetsUsernameAndPath()
        {
            var extractor = new SoulseekExtractor();
            var config = TestHelpers.CreateDefaultSettings().Download;
            var result = await extractor.ExtractAsync("slsk://myuser/Music/folder/track.mp3", config.Extraction);

            Assert.IsInstanceOfType<RemoteFileJob>(result);
            var remote = (RemoteFileJob)result;
            Assert.AreEqual("myuser", remote.Target.Username);
            Assert.AreEqual(@"Music\folder\track.mp3", remote.Target.Filename);

            // The dot of a folder does not start an extension.
            var bare = (RemoteFileJob)await extractor.ExtractAsync("slsk://myuser/Music/Vol.1/track", config.Extraction);
            Assert.IsTrue(string.IsNullOrEmpty(bare.Target.Extension), bare.Target.Extension);
        }

        [TestMethod]
        public async Task PrintedLinkAndLiteralPlusPreservePeerAndFileIdentity()
        {
            const string username = "Tess+Robin";
            const string filename = @"Music\A+B sessions\Café #1 100%2B.mp3";
            var extractor = new SoulseekExtractor();
            var settings = TestHelpers.CreateDefaultSettings().Download.Extraction;
            string link = SoulseekExtractor.FormatLink(username, filename);
            Assert.AreEqual("slsk://Tess%2BRobin/Music/A%2BB%20sessions/Caf%C3%A9%20%231%20100%252B.mp3", link);
            foreach (string input in new[] { link, link.Replace("%2B", "+") })
            {
                var file = (RemoteFileJob)await extractor.ExtractAsync(input, settings);
                Assert.AreEqual(username, file.Target.Username);
                Assert.AreEqual(filename, file.Target.Filename);
            }
        }

        [TestMethod]
        public async Task ExtractAsync_EncodedControlInRemotePath_PreservesExactDecodedIdentity()
        {
            var extractor = new SoulseekExtractor();
            var config = TestHelpers.CreateDefaultSettings().Download;

            Job result = await extractor.ExtractAsync(
                "slsk://myuser/Music/folder/track%1B%0A.mp3",
                config.Extraction);

            var remote = (RemoteFileJob)result;
            Assert.AreEqual("Music\\folder\\track\u001B\n.mp3", remote.Target.Filename);
        }

        [TestMethod]
        [DataRow("slsk:///bad")]
        [DataRow("slsk://local/")]
        [DataRow("slsk://local")]
        public async Task ExtractAsync_MalformedUri_ThrowsInputError(string uri)
        {
            var extractor = new SoulseekExtractor();
            var config = TestHelpers.CreateDefaultSettings().Download;

            await Assert.ThrowsExactlyAsync<ArgumentException>(() => extractor.ExtractAsync(uri, config.Extraction));
        }
    }

    [TestClass]
    public class CsvExtractorTests
    {
        private string _tempCsv = "";

        [TestInitialize]
        public void Setup()
        {
            _tempCsv = Path.GetTempFileName() + ".csv";
        }

        [TestCleanup]
        public void Cleanup()
        {
            if (File.Exists(_tempCsv)) File.Delete(_tempCsv);
        }

        [TestMethod]
        public void InputMatches_CsvFile_ReturnsTrue()
        {
            Assert.IsTrue(CsvExtractor.InputMatches("playlist.csv"));
        }

        [TestMethod]
        public void InputMatches_CsvFileWithPath_ReturnsTrue()
        {
            Assert.IsTrue(CsvExtractor.InputMatches("/home/user/music/list.csv"));
        }

        [TestMethod]
        public void InputMatches_NonCsv_ReturnsFalse()
        {
            Assert.IsFalse(CsvExtractor.InputMatches("playlist.m3u"));
        }

        [TestMethod]
        public void InputMatches_HttpCsvUrl_ReturnsFalse()
        {
            Assert.IsFalse(CsvExtractor.InputMatches("https://example.com/list.csv"));
        }

        [TestMethod]
        public async Task ExtractAsync_EmptyCsv_ReturnsEmptyJobList()
        {
            File.WriteAllText(_tempCsv, "");
            var config = TestHelpers.CreateDefaultSettings().Download;
            var extractor = new CsvExtractor(config.Csv);

            var extractTask = Task.Run(() => extractor.ExtractAsync(_tempCsv, config.Extraction));
            var list = (JobList)await extractTask.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.AreEqual(0, list.Jobs.Count);
        }

        [TestMethod]
        public async Task ExtractAsync_WithArtistTitleColumns_ParsesCorrectly()
        {
            File.WriteAllText(_tempCsv, "artist,title\nArtist1,Song1\nArtist2,Song2\n");
            var config = TestHelpers.CreateDefaultSettings().Download;
            var extractor = new CsvExtractor(config.Csv);

            var result = await extractor.ExtractAsync(_tempCsv, config.Extraction);
            var songs = ((JobList)result).AllSongs().ToList();

            Assert.AreEqual(2, songs.Count);
            Assert.AreEqual("Artist1", songs[0].Query.Artist);
            Assert.AreEqual("Song1",   songs[0].Query.Title);
            Assert.AreEqual("Artist2", songs[1].Query.Artist);
            Assert.AreEqual("Song2",   songs[1].Query.Title);
        }

        [TestMethod]
        public async Task ExtractAsync_ReturnsSingleFlatJobList()
        {
            File.WriteAllText(_tempCsv, "artist,title,album\nArtist1,Song1,\nAlbumArtist,,Album1\nArtist2,Song2,\n");
            var config = TestHelpers.CreateDefaultSettings().Download;
            var extractor = new CsvExtractor(config.Csv);

            var result = await extractor.ExtractAsync(_tempCsv, config.Extraction);
            var list = (JobList)result;

            Assert.AreEqual(3, list.Jobs.Count);
            Assert.IsInstanceOfType(list.Jobs[0], typeof(SongJob));
            Assert.IsInstanceOfType(list.Jobs[1], typeof(AlbumJob));
            Assert.IsInstanceOfType(list.Jobs[2], typeof(SongJob));
        }

        [TestMethod]
        public async Task ExtractAsync_WithAlbumColumn_ParsesAlbum()
        {
            File.WriteAllText(_tempCsv, "artist,title,album\nBand,Track,TheAlbum\n");
            var config = TestHelpers.CreateDefaultSettings().Download;
            var extractor = new CsvExtractor(config.Csv);

            var result = await extractor.ExtractAsync(_tempCsv, config.Extraction);
            var songs = ((JobList)result).AllSongs().ToList();

            Assert.AreEqual("TheAlbum", songs[0].Query.Album);
        }

        [TestMethod]
        public async Task ExtractAsync_NoTitleColumn_CreatesAlbumType()
        {
            File.WriteAllText(_tempCsv, "artist,album\nBand,TheAlbum\n");
            var config = TestHelpers.CreateDefaultSettings().Download;
            var extractor = new CsvExtractor(config.Csv);

            var result = await extractor.ExtractAsync(_tempCsv, config.Extraction);
            var list = (JobList)result;

            Assert.AreEqual(1, list.Jobs.Count);
            Assert.IsTrue(list.Jobs[0] is AlbumJob || list.Jobs[0] is AlbumGroupsJob);
        }

        [TestMethod]
        public async Task ExtractAsync_WithOffset_SkipsTracks()
        {
            File.WriteAllText(_tempCsv, "artist,title\nArtist1,Song1\nArtist2,Song2\nArtist3,Song3\n");
            var config = TestHelpers.CreateDefaultSettings().Download;
            var extractor = new CsvExtractor(config.Csv);
            config.Extraction.Offset = 1;

            var result = await extractor.ExtractAsync(_tempCsv, config.Extraction);
            var songs = ((JobList)result).AllSongs().ToList();

            Assert.AreEqual(2, songs.Count);
            Assert.AreEqual("Artist2", songs[0].Query.Artist);
        }

        [TestMethod]
        public async Task ExtractAsync_WithReverse_ReversesOrder()
        {
            File.WriteAllText(_tempCsv, "artist,title\nArtist1,Song1\nArtist2,Song2\n");
            var config = TestHelpers.CreateDefaultSettings().Download;
            var extractor = new CsvExtractor(config.Csv);
            config.Extraction.Reverse = true;

            var result = await extractor.ExtractAsync(_tempCsv, config.Extraction);
            var songs = ((JobList)result).AllSongs().ToList();

            Assert.AreEqual("Artist2", songs[0].Query.Artist);
            Assert.AreEqual("Artist1", songs[1].Query.Artist);
        }

        [TestMethod]
        public async Task ExtractAsync_WithMaxTracks_LimitsResults()
        {
            File.WriteAllText(_tempCsv, "artist,title\nA,T1\nB,T2\nC,T3\nD,T4\n");
            var config = TestHelpers.CreateDefaultSettings().Download;
            var extractor = new CsvExtractor(config.Csv);
            config.Extraction.MaxTracks = 2;

            var result = await extractor.ExtractAsync(_tempCsv, config.Extraction);
            var songs = ((JobList)result).AllSongs().ToList();

            Assert.AreEqual(2, songs.Count);
        }

        [TestMethod]
        [DataRow("200", "s", 200)]
        [DataRow("200", "auto", 200)]
        [DataRow("2:03", "auto", 123)]
        [DataRow("1:02:03", "auto", 3723)]
        [DataRow("2:03", "s", -1)]
        [DataRow("2:03", "m:s", 123)]
        [DataRow("1:02:03", "m:s", 3723)]
        [DataRow("1:02:03:04", "m:s", -1)]
        public async Task ExtractAsync_ParsesCompleteDuration(string value, string format, int seconds)
        {
            File.WriteAllText(_tempCsv, $"artist,title,length\nArtist,Track,{value}\n");
            var config = TestHelpers.CreateDefaultSettings().Download;
            var extractor = new CsvExtractor(config.Csv);
            config.Csv.TimeUnit = format;

            var result = await extractor.ExtractAsync(_tempCsv, config.Extraction);
            var songs = ((JobList)result).AllSongs().ToList();

            Assert.AreEqual(seconds, songs[0].Query.Length);
        }

        [TestMethod]
        public async Task ExtractAsync_InvalidTimeFormat_ThrowsInputError()
        {
            File.WriteAllText(_tempCsv, "artist,title,length\nArtist,Track,200\n");
            var config = TestHelpers.CreateDefaultSettings().Download;
            config.Csv.TimeUnit = "bogus";
            var extractor = new CsvExtractor(config.Csv);

            await Assert.ThrowsExactlyAsync<ArgumentException>(() => extractor.ExtractAsync(_tempCsv, config.Extraction));
        }

        [TestMethod]
        public async Task ExtractAsync_EmptyAlbumTrackCountCell_LeavesRowUnconstrained()
        {
            File.WriteAllText(_tempCsv, "artist,album,trackcount\nBand,Album1,10\nBand,Album2,\nBand,Album3,  \n");
            var config = TestHelpers.CreateDefaultSettings().Download;
            config.Csv.TrackCountCol = "trackcount";
            var extractor = new CsvExtractor(config.Csv);

            var result = await extractor.ExtractAsync(_tempCsv, config.Extraction);
            var albums = ((JobList)result).Jobs.Cast<AlbumJob>().ToList();

            Assert.AreEqual(3, albums.Count);
            Assert.AreEqual(10, albums[0].ExtractorFolderCond?.MinTrackCount);
            Assert.AreEqual(10, albums[0].ExtractorFolderCond?.MaxTrackCount);
            foreach (var album in albums.Skip(1))
            {
                Assert.IsNull(album.ExtractorFolderCond?.MinTrackCount);
                Assert.IsNull(album.ExtractorFolderCond?.MaxTrackCount);
            }
        }

        [TestMethod]
        public async Task ExtractAsync_ConfigDirVariable_ResolvesCsvPath()
        {
            var configDir = Path.GetDirectoryName(_tempCsv)!;
            var csvName = Path.GetFileName(_tempCsv);
            File.WriteAllText(_tempCsv, "artist,title\nArtist,Title\n");
            var config = TestHelpers.CreateDefaultSettings().Download;
            var extractor = new CsvExtractor(config.Csv, new PathVariableContext(ConfigDir: configDir));

            var result = await extractor.ExtractAsync("{configdir}/" + csvName, config.Extraction);
            var songs = ((JobList)result).AllSongs().ToList();

            Assert.AreEqual(1, songs.Count);
            Assert.AreEqual("Artist", songs[0].Query.Artist);
            Assert.AreEqual("Title", songs[0].Query.Title);
        }
    }

    [TestClass]
    public class CsvSourceMutationTests
    {
        private string _tempCsv = "";

        [TestInitialize]
        public void Setup()
        {
            _tempCsv = Path.GetTempFileName() + ".csv";
        }

        [TestCleanup]
        public void Cleanup()
        {
            if (File.Exists(_tempCsv)) File.Delete(_tempCsv);
        }

        [TestMethod]
        public async Task ExtractedSongRows_CarryDurableCsvMutationMetadata()
        {
            File.WriteAllText(_tempCsv, "artist,title\nArtist1,Song1\n");
            var config = TestHelpers.CreateDefaultSettings().Download;
            var extractor = new CsvExtractor(config.Csv);

            var result = await extractor.ExtractAsync(_tempCsv, config.Extraction);
            var song = ((JobList)result).AllSongs().Single();

            Assert.AreEqual(2, song.LineNumber);
            Assert.AreEqual(SourceMutationKind.ClearCsvRow, song.SourceMutation?.Kind);
            Assert.AreEqual(Utils.NormalizedPath(_tempCsv), song.SourceMutation?.Source);
            Assert.AreEqual(2, song.SourceMutation?.LineNumber);
            Assert.AreEqual(2, song.SourceMutation?.CsvColumnCount);
        }

        [TestMethod]
        public async Task SourceRemovalDeduplicatesWithinWorkflowButAllowsLaterRuns()
        {
            var mutations = new Sockseek.Core.Transfers.Downloads.SourceMutationCoordinator(
                new DownloadEvents(), Microsoft.Extensions.Logging.Abstractions.NullLogger<
                    Sockseek.Core.Transfers.Downloads.SourceMutationCoordinator>.Instance);
            var config = TestHelpers.CreateDefaultSettings().Download;
            config.Extraction.RemoveTracksFromSource = true;
            async Task<SongJob> Review(string title)
            {
                File.WriteAllText(_tempCsv, $"artist,title\nArtist,{title}\n");
                var rows = (JobList)await new CsvExtractor(config.Csv).ExtractAsync(_tempCsv, config.Extraction);
                return rows.AllSongs().Single();
            }
            async Task Complete(SongJob song)
            {
                song.Config = config;
                if (mutations.TryClaim(song)) await mutations.ApplyAsync([song]);
            }
            var first = await Review("First");
            await Complete(first);
            Assert.AreEqual(",", File.ReadAllLines(_tempCsv)[1]);

            var second = await Review("Later");
            await Complete(first);
            Assert.AreEqual("Artist,Later", File.ReadAllLines(_tempCsv)[1], "Duplicate completion must not mutate the source twice.");
            await Complete(second);
            Assert.AreEqual(",", File.ReadAllLines(_tempCsv)[1], "A new workflow must process a repopulated row.");
            Assert.AreEqual(2, mutations.RetainedWorkflowCount);
            mutations.RetireWorkflow(first.WorkflowId);
            mutations.RetireWorkflow(second.WorkflowId);
            Assert.AreEqual(0, mutations.RetainedWorkflowCount);
            var successor = await Review("Successor");
            first.SourceMutation = successor.SourceMutation;
            await Complete(first);
            Assert.AreEqual(",", File.ReadAllLines(_tempCsv)[1], "A successor generation can reuse a retired workflow identity.");
        }

        [TestMethod]
        public async Task SourceMutationExecutor_ClearsCsvRowsWithoutTouchingHeader()
        {
            File.WriteAllText(_tempCsv, "artist,title\nArtist1,Song1\nArtist2,Song2\n");
            var config = TestHelpers.CreateDefaultSettings().Download;
            var extractor = new CsvExtractor(config.Csv);
            var executor = new SourceMutationExecutor();
            var result = await extractor.ExtractAsync(_tempCsv, config.Extraction);
            var songs = ((JobList)result).AllSongs().ToList();

            foreach (var song in songs)
                await executor.ApplyAsync(song.SourceMutation!, config);

            var lines = await File.ReadAllLinesAsync(_tempCsv);
            Assert.AreEqual("artist,title", lines[0]);
            Assert.AreEqual(",", lines[1]);
            Assert.AreEqual(",", lines[2]);
        }

        [TestMethod]
        public async Task CsvRemovalPreservesMultilineNeighborsAndRefusesAnEditedRow()
        {
            const string header = "artist,title,note\r\n";
            const string neighbor = "North,Sky,\"first\r\nsecond\"\r\n";
            const string reviewed = "South,Sea,\"live, \"\"encore\"\"\r\nnight\"\r\n";
            const string last = "West,Wind,keep";
            var encoding = new System.Text.UTF8Encoding(true);
            File.WriteAllText(_tempCsv, header + neighbor + reviewed + last, encoding);
            var config = TestHelpers.CreateDefaultSettings().Download;
            var rows = (JobList)await new CsvExtractor(config.Csv).ExtractAsync(_tempCsv, config.Extraction);
            var target = rows.AllSongs().ElementAt(1).SourceMutation!;
            var executor = new SourceMutationExecutor();
            await executor.ApplyAsync(target, config);
            CollectionAssert.AreEqual(encoding.GetPreamble().Concat(encoding.GetBytes(header + neighbor + ",,\r\n" + last)).ToArray(),
                File.ReadAllBytes(_tempCsv));

            File.WriteAllText(_tempCsv, header + "New,Song,new\r\n" + neighbor + reviewed + last, encoding);
            byte[] edited = File.ReadAllBytes(_tempCsv);
            await Assert.ThrowsExactlyAsync<InvalidDataException>(() => executor.ApplyAsync(target, config));
            CollectionAssert.AreEqual(edited, File.ReadAllBytes(_tempCsv));
        }

        [TestMethod]
        public async Task ExtractAsync_AlbumRow_AlbumJobHasDurableCsvMutationMetadata()
        {
            File.WriteAllText(_tempCsv, "artist,title,album\nBand,,TheAlbum\n");
            var config = TestHelpers.CreateDefaultSettings().Download;
            var extractor = new CsvExtractor(config.Csv);

            var result = await extractor.ExtractAsync(_tempCsv, config.Extraction);

            var list = (JobList)result;
            var album = list.Jobs.OfType<AlbumJob>().Single();

            Assert.AreEqual(2, album.LineNumber, "AlbumJob.LineNumber must match the 1-based CSV line");
            Assert.AreEqual(SourceMutationKind.ClearCsvRow, album.SourceMutation?.Kind);
            Assert.AreEqual(Utils.NormalizedPath(_tempCsv), album.SourceMutation?.Source);
            Assert.AreEqual(2, album.SourceMutation?.LineNumber);
            Assert.AreEqual(3, album.SourceMutation?.CsvColumnCount);
        }
    }

    [TestClass]
    public class ListRemoveFromSourceTests
    {
        private string _tempList = "";

        [TestInitialize]
        public void Setup()
        {
            _tempList = Path.GetTempFileName() + ".txt";
        }

        [TestCleanup]
        public void Cleanup()
        {
            if (File.Exists(_tempList)) File.Delete(_tempList);
        }

        [TestMethod]
        public async Task ListInput_SongFails_RemoveFromSource_DoesNotClearRow()
        {
            File.WriteAllText(_tempList, "\"Valid - Song\"\n\"Missing - Song\"\n");

            var validFile = TestHelpers.CreateSlFile(@"Music\Valid - Song.mp3", length: 180);
            var response = new Soulseek.SearchResponse("User1", 1, true, 100, 0, [validFile]);
            var testClient = new ClientTests.MockSoulseekClient([response]);

            var eng = new EngineSettings { Username = "u", Password = "p" };
            var dl = new DownloadSettings();
            dl.Extraction.Input = _tempList;
            dl.Extraction.InputType = InputType.List;
            dl.Extraction.RemoveTracksFromSource = true;

            var outputDir = Path.Combine(Path.GetTempPath(), "Sockseek-test-list-rfs-" + Guid.NewGuid());
            Directory.CreateDirectory(outputDir);
            dl.Output.ParentDir = outputDir;

            try
            {
                var app = new DownloadEngine(eng, TestHelpers.CreateMockClientManager(testClient, eng));
                app.Enqueue(new ExtractJob(_tempList, InputType.List), dl);
                app.CompleteEnqueue();
                await app.RunAsync(CancellationToken.None);

                var listJob = app.Queue.AllJobs().OfType<JobList>().FirstOrDefault();
                Assert.IsNotNull(listJob);
                Assert.AreEqual(JobTerminalOutcome.PartialSuccess, listJob.TerminalOutcome);

                var lines = File.ReadAllLines(_tempList);
                Assert.AreEqual(2, lines.Length, "File should retain its physical lines (cleared lines become empty string).");
                Assert.AreEqual("", lines[0], "Successful song row should be cleared.");
                Assert.AreEqual("\"Missing - Song\"", lines[1], "Failed song row should NOT be cleared.");
            }
            finally
            {
                if (Directory.Exists(outputDir)) Directory.Delete(outputDir, true);
            }
        }

        [TestMethod]
        public async Task ListInput_RecursiveCsvPartiallyFails_RemoveFromSource_DoesNotClearListRow()
        {
            var csvPath = Path.GetTempFileName() + ".csv";
            File.WriteAllText(csvPath, "artist,title\nValid,Song\nMissing,Song\n");
            File.WriteAllText(_tempList, $"\"{csvPath}\"\n");

            var validFile = TestHelpers.CreateSlFile(@"Music\Valid - Song.mp3", length: 180);
            var response = new Soulseek.SearchResponse("User1", 1, true, 100, 0, [validFile]);
            var testClient = new ClientTests.MockSoulseekClient([response]);

            var eng = new EngineSettings { Username = "u", Password = "p" };
            var dl = new DownloadSettings();
            dl.Extraction.Input = _tempList;
            dl.Extraction.InputType = InputType.List;
            dl.Extraction.RemoveTracksFromSource = true;

            var outputDir = Path.Combine(Path.GetTempPath(), "Sockseek-test-list-rfs-csv-" + Guid.NewGuid());
            Directory.CreateDirectory(outputDir);
            dl.Output.ParentDir = outputDir;

            try
            {
                var app = new DownloadEngine(eng, TestHelpers.CreateMockClientManager(testClient, eng));
                app.Enqueue(new ExtractJob(_tempList, InputType.List), dl);
                app.CompleteEnqueue();
                await app.RunAsync(CancellationToken.None);

                Assert.IsTrue(
                    app.Queue.AllJobs().OfType<JobList>().Any(job => job.TerminalOutcome == JobTerminalOutcome.PartialSuccess),
                    "The nested CSV job list should be marked partial when some extracted children succeed and others fail.");

                var csvLines = File.ReadAllLines(csvPath);
                Assert.AreEqual("artist,title", csvLines[0]);
                Assert.AreEqual(",", csvLines[1], "Successful CSV song row should be cleared.");
                Assert.AreEqual("Missing,Song", csvLines[2], "Failed CSV song row should NOT be cleared.");

                var listLines = File.ReadAllLines(_tempList);
                Assert.AreEqual($"\"{csvPath}\"", listLines[0], "List row pointing to partially failed CSV should NOT be cleared.");
            }
            finally
            {
                if (File.Exists(csvPath)) File.Delete(csvPath);
                if (Directory.Exists(outputDir)) Directory.Delete(outputDir, true);
            }
        }

        [TestMethod]
        public async Task CsvInput_GroupChildrenFail_RemoveFromSource_DoesNotClearRow()
        {
            var csvPath = Path.GetTempFileName() + ".csv";
            File.WriteAllText(csvPath, "artist,title\nFail,Song\n");

            var failingFile = TestHelpers.CreateSlFile(@"Music\Fail - Song.mp3", length: 180);
            var response = new Soulseek.SearchResponse("failuser", 1, true, 100, 0, [failingFile]);
            var testClient = new ClientTests.MockSoulseekClient([response], failingUsers: ["failuser"]);

            var eng = new EngineSettings { Username = "u", Password = "p" };
            var dl = new DownloadSettings();
            dl.Extraction.Input = csvPath;
            dl.Extraction.InputType = InputType.CSV;
            dl.Extraction.RemoveTracksFromSource = true;
            dl.Search.GroupResults = true;
            dl.Search.MinGroupShares = 1;

            var outputDir = Path.Combine(Path.GetTempPath(), "Sockseek-test-csv-agg-rfs-" + Guid.NewGuid());
            Directory.CreateDirectory(outputDir);
            dl.Output.ParentDir = outputDir;

            try
            {
                var app = new DownloadEngine(eng, TestHelpers.CreateMockClientManager(testClient, eng));
                app.Enqueue(new ExtractJob(csvPath, InputType.CSV), dl);
                app.CompleteEnqueue();
                await app.RunAsync(CancellationToken.None);

                var songGroupsJob = app.Queue.AllJobs().OfType<SongGroupsJob>().FirstOrDefault();
                Assert.IsNotNull(songGroupsJob);
                Assert.IsTrue(songGroupsJob.IsUnsuccessfulTerminal);

                var lines = File.ReadAllLines(csvPath);
                Assert.AreEqual("artist,title", lines[0]);
                Assert.AreEqual("Fail,Song", lines[1], "SongGroups CSV row should NOT be cleared when its child download fails.");
            }
            finally
            {
                if (File.Exists(csvPath)) File.Delete(csvPath);
                if (Directory.Exists(outputDir)) Directory.Delete(outputDir, true);
            }
        }

        [TestMethod]
        public async Task CsvInput_AlbumGroupsChildrenFail_RemoveFromSource_DoesNotClearRow()
        {
            var csvPath = Path.GetTempFileName() + ".csv";
            File.WriteAllText(csvPath, "artist,title,album\nFail,,Album\n");

            var failingFile = TestHelpers.CreateSlFile(@"Music\Fail\Album\01. Fail - Song.mp3", length: 180);
            var response = new Soulseek.SearchResponse("failuser", 1, true, 100, 0, [failingFile]);
            var testClient = new ClientTests.MockSoulseekClient([response], failingUsers: ["failuser"]);

            var eng = new EngineSettings { Username = "u", Password = "p" };
            var dl = new DownloadSettings();
            dl.Extraction.Input = csvPath;
            dl.Extraction.InputType = InputType.CSV;
            dl.Extraction.RemoveTracksFromSource = true;
            dl.Search.GroupResults = true;
            dl.Search.MinGroupShares = 1;
            dl.Search.NoBrowseFolder = true;

            var outputDir = Path.Combine(Path.GetTempPath(), "Sockseek-test-csv-album-agg-rfs-" + Guid.NewGuid());
            Directory.CreateDirectory(outputDir);
            dl.Output.ParentDir = outputDir;

            try
            {
                var app = new DownloadEngine(eng, TestHelpers.CreateMockClientManager(testClient, eng));
                app.Enqueue(new ExtractJob(csvPath, InputType.CSV), dl);
                app.CompleteEnqueue();
                await app.RunAsync(CancellationToken.None);

                var songGroupsJob = app.Queue.AllJobs().OfType<AlbumGroupsJob>().FirstOrDefault();
                Assert.IsNotNull(songGroupsJob);
                Assert.IsTrue(
                    songGroupsJob.Albums.Any(album => album.IsUnsuccessfulTerminal),
                    "At least one generated album child should have failed.");

                var lines = File.ReadAllLines(csvPath);
                Assert.AreEqual("artist,title,album", lines[0]);
                Assert.AreEqual("Fail,,Album", lines[1], "Album group CSV row should NOT be cleared when its child album fails.");
            }
            finally
            {
                if (File.Exists(csvPath)) File.Delete(csvPath);
                if (Directory.Exists(outputDir)) Directory.Delete(outputDir, true);
            }
        }
    }

    [TestClass]
    public class ExtractorRegistryTests
    {
        private static readonly DownloadSettings _dl = TestHelpers.CreateDefaultSettings().Download;

        [TestMethod]
        public void CreateExtractor_CsvFile_ReturnsCsvExtractor()
        {
            var (type, extractor) = ExtractorRegistry.CreateExtractor("playlist.csv", InputType.None, _dl);
            Assert.AreEqual(InputType.CSV, type);
            Assert.IsInstanceOfType(extractor, typeof(CsvExtractor));
        }

        [TestMethod]
        public void CreateExtractor_SlskUrl_ReturnsSoulseekExtractor()
        {
            var (type, extractor) = ExtractorRegistry.CreateExtractor("slsk://user/file.mp3", InputType.None, _dl);
            Assert.AreEqual(InputType.SoulseekLink, type);
            Assert.IsInstanceOfType(extractor, typeof(SoulseekExtractor));
        }

        [TestMethod]
        public void CreateExtractor_PlainString_ReturnsStringExtractor()
        {
            var (type, extractor) = ExtractorRegistry.CreateExtractor("Artist - Title", InputType.None, _dl);
            Assert.AreEqual(InputType.String, type);
            Assert.IsInstanceOfType(extractor, typeof(StringExtractor));
        }

        [TestMethod]
        public void CreateExtractor_EmptyInput_Throws()
        {
            Assert.ThrowsExactly<ArgumentException>(() =>
                ExtractorRegistry.CreateExtractor("", InputType.None, _dl));
        }

        [TestMethod]
        public void CreateExtractor_ExplicitInputType_ReturnsCorrectExtractor()
        {
            var (type, extractor) = ExtractorRegistry.CreateExtractor("anything", InputType.SoulseekLink, _dl);
            Assert.AreEqual(InputType.SoulseekLink, type);
            Assert.IsInstanceOfType(extractor, typeof(SoulseekExtractor));
        }

        [TestMethod]
        public void TryResolveInputType_UsesTheSameAutomaticClassificationAsExtraction()
        {
            Assert.IsTrue(ExtractorRegistry.TryResolveInputType(
                "https://www.youtube.com/playlist?list=test",
                InputType.None,
                out InputType youtube));
            Assert.AreEqual(InputType.YouTube, youtube);

            Assert.IsTrue(ExtractorRegistry.TryResolveInputType(
                "slsk://Peer/Share/File.bin",
                InputType.None,
                out InputType soulseek));
            Assert.AreEqual(InputType.SoulseekLink, soulseek);

            Assert.IsFalse(ExtractorRegistry.TryResolveInputType(null, InputType.None, out InputType none));
            Assert.AreEqual(InputType.None, none);
        }
    }
}
