using Sockseek.Api;
using Soulseek;
using Sockseek.Core.PeerBrowsing;
using Sockseek.Core.Services;
using Tests.ClientTests;
using System.Collections.Concurrent;

namespace Tests.Unit
{
    [TestClass]
    public class SearcherTests
    {
        private MockSoulseekClient CreateMockClient(List<Soulseek.SearchResponse> index)
        {
            return new MockSoulseekClient(index);
        }

        private List<SearchResponse> CreateSophisticatedIndex()
        {
            var index = new List<SearchResponse>();

            // User1: Full ELO - Time (Standard, 10 tracks)
            var u1Files = new List<Soulseek.File>();
            for (int i = 1; i <= 10; i++)
                u1Files.Add(TestHelpers.CreateSlFile($@"ELO\Time\{i:D2}. Track {i}.mp3", length: 180 + i));
            u1Files.Add(TestHelpers.CreateSlFile(@"Abba\Gold\Dancing Queen.mp3", length: 230)); // Noise
            index.Add(new SearchResponse("User1", 1, true, 100, 0, u1Files));

            // User2: Full ELO - Time (Deluxe, 13 tracks)
            var u2Files = new List<Soulseek.File>();
            for (int i = 1; i <= 13; i++)
                u2Files.Add(TestHelpers.CreateSlFile($@"ELO\Time (Deluxe)\{i:D2}. Track {i}.mp3", length: 180 + i));
            index.Add(new SearchResponse("User2", 1, true, 100, 0, u2Files));

            // User3: Partial ELO - Time (Standard, 5 tracks - matching User1 lengths)
            var u3Files = new List<Soulseek.File>();
            for (int i = 1; i <= 5; i++)
                u3Files.Add(TestHelpers.CreateSlFile($@"Music\ELO - Time\{i:D2}. Track {i}.mp3", length: 180 + i));
            index.Add(new SearchResponse("User3", 1, true, 100, 0, u3Files));

            // User4: ELO - Discovery (Full, 9 tracks)
            var u4Files = new List<Soulseek.File>();
            for (int i = 1; i <= 9; i++)
                u4Files.Add(TestHelpers.CreateSlFile($@"ELO\Discovery\{i:D2}. Track {i}.mp3", length: 240 + i));
            index.Add(new SearchResponse("User4", 1, true, 100, 0, u4Files));

            // User5: "ELO" but bad uploader/fake version (drastically different lengths)
            var u5Files = new List<Soulseek.File>();
            for (int i = 1; i <= 10; i++)
                u5Files.Add(TestHelpers.CreateSlFile($@"ELO - Time\{i:D2}. Track {i}.mp3", length: 60)); 
            index.Add(new SearchResponse("User5", 1, true, 100, 0, u5Files));

            // User6: Same as User1 (Standard Time 10 tracks) to test multiple shares
            var u6Files = new List<Soulseek.File>();
            for (int i = 1; i <= 10; i++)
                u6Files.Add(TestHelpers.CreateSlFile($@"Shared\ELO\Time\{i:D2}. Track {i}.mp3", length: 180 + i));
            index.Add(new SearchResponse("User6", 1, true, 100, 0, u6Files));

            return index;
        }

        [TestMethod]
        [DataRow(false)]
        [DataRow(true)]
        public async Task AutomaticAlbumDiscovery_UsesWorkflowFailureCounts(bool grouped)
        {
            var files = Enumerable.Range(1, 3).Select(i =>
                TestHelpers.CreateSlFile($@"Artist\Album\{i:D2} - Track.mp3", length: 180)).ToArray();
            var responses = new[] { "downranked", "healthy", "ignored" }.Select(peer =>
                new SearchResponse(peer, 1, true, peer == "healthy" ? 100 : 10_000_000, 0, files)).ToList();
            var client = new MockSoulseekClient(responses);
            var settings = TestHelpers.CreateDefaultSettings().Download;
            settings.Search.MinGroupShares = 1;
            var failures = new PeerFailureTracker();
            using var searcher = new Searcher(client, failures, new DownloadEvents(), 10, 10);
            var query = new AlbumQuery { Artist = "Artist", Album = "Album" };
            Job job = grouped ? new AlbumGroupsJob(query) : new AlbumJob(query);
            job.Config = settings;
            for (int n = 0; n < 2; n++) failures.RecordFailure(job.WorkflowId, "downranked");
            for (int n = 0; n < 3; n++) failures.RecordFailure(job.WorkflowId, "ignored");
            IReadOnlyList<AlbumFolder> folders;
            if (job is AlbumGroupsJob groups)
            {
                await searcher.SearchAlbumGroups(groups, settings.Search, CancellationToken.None);
                folders = groups.Albums.Single().Results;
            }
            else
            {
                var album = (AlbumJob)job;
                await searcher.SearchAlbum(album, settings.Search, CancellationToken.None);
                folders = album.Results;
            }
            CollectionAssert.AreEqual(new[] { "healthy", "downranked" }, folders.Select(folder => folder.Username).ToArray());
        }

        private Searcher CreateSearcher(ISoulseekClient client, DownloadSettings config)
        {
            var registry = TestHelpers.CreatePeerFailureTracker();
            return new Searcher(client, registry, new DownloadEvents(), 10, 10);
        }

        [TestMethod]
        [DataRow(false, 1000)]
        [DataRow(false, 0)]
        [DataRow(true, 1000)]
        public async Task SearchSong_FiltersKnownWrongLength_OnlyWhenRequired(bool requireLength, int uploadSpeed)
        {
            var response = new SearchResponse("User", 1, true, uploadSpeed, 0,
            [
                TestHelpers.CreateSlFile(@"Music\Artist\Twilight.flac", length: 209),
            ]);
            var client = CreateMockClient([response]);
            var settings = TestHelpers.CreateDefaultSettings().Download;
            if (requireLength)
                settings.Search.NecessaryCond.LengthTolerance = 3;
            var searcher = CreateSearcher(client, settings);
            var song = new SongJob(new SongQuery { Artist = "Artist", Title = "Twilight", Length = 522 });

            await searcher.SearchSong(song, settings.Search, CancellationToken.None);

            Assert.AreEqual(requireLength ? 0 : 1, song.Candidates?.Count ?? 0);
        }

        [TestMethod]
        [DataRow(false)]
        [DataRow(true)]
        public async Task AutomaticTrackSearch_RejectsWrongLengthUntilFallbackRelaxesAdmission(bool group)
        {
            var response = new SearchResponse("User", 1, true, 1000, 0,
            [
                TestHelpers.CreateSlFile(@"Music\Artist\Twilight.flac", length: 209),
            ]);
            var client = CreateMockClient([response]);
            var settings = TestHelpers.CreateDefaultSettings().Download;
            settings.Search.MinGroupShares = 1;
            settings.Search.NecessaryCond.LengthTolerance = 3;
            var searcher = CreateSearcher(client, settings);
            var query = new SongQuery { Artist = "Artist", Title = "Twilight", Length = 522 };
            async Task<(Job Job, int Candidates)> Discover()
            {
                if (group)
                {
                    var job = new SongGroupsJob(query);
                    await searcher.SearchSongGroups(job, settings.Search, CancellationToken.None);
                    return (job, job.Songs.Sum(song => song.Candidates?.Count ?? 0));
                }
                var song = new SongJob(query);
                await searcher.SearchSong(song, settings.Search, CancellationToken.None);
                return (song, song.Candidates?.Count ?? 0);
            }
            var initial = await Discover();
            Assert.AreEqual(0, initial.Candidates);
            Assert.AreEqual(0, initial.Job.SearchObservationSession?.RawSnapshot().Count,
                "Fixed automatic discovery must not retain rejected hits or count them against fallback eligibility.");
            Assert.AreEqual(1, client.SearchCallCount);

            settings.Search.FallbackLevel = 4;
            var relaxed = await Discover();
            Assert.AreEqual(1, relaxed.Job.SearchObservationSession?.RawSnapshot().Count);
            Assert.AreEqual(1, relaxed.Candidates, "Projection must preserve candidates admitted by a deliberately relaxed fallback.");
            Assert.AreEqual(3, client.SearchCallCount, "One rejected initial attempt followed by one relaxed attempt.");
        }

        [TestMethod]
        [DataRow(false, 1000)]
        [DataRow(true, 1000)]
        [DataRow(false, 0)]
        [DataRow(true, 0)]
        public async Task ReadOnlyTrackDiscoveryIncludesLockedOnlyPeers(bool group, int uploadSpeed)
        {
            var client = CreateMockClient([new SearchResponse("private", 1, true, uploadSpeed, 0, [],
                lockedFileList: [TestHelpers.CreateSlFile(@"Artist\Album\Track.flac", length: 180)])]);
            var settings = TestHelpers.CreateDefaultSettings().Download;
            settings.Search.MinGroupShares = 1;
            settings.Search.FastSearch = true;
            using var searcher = CreateSearcher(client, settings);
            var query = new SongQuery { Artist = "Artist", Title = "Track" };
            int provisional = 0;
            async Task<List<FileCandidate>> Discover(bool print)
            {
                settings.PrintOption = print ? PrintOption.Results | PrintOption.Full : PrintOption.None;
                if (group)
                {
                    var job = new SongGroupsJob(query) { Config = settings };
                    await searcher.SearchSongGroups(job, settings.Search, CancellationToken.None);
                    return job.Songs.SelectMany(song => song.Candidates!).ToList();
                }
                var song = new SongJob(query) { Config = settings };
                await searcher.SearchSong(song, settings.Search, CancellationToken.None,
                    onFastSearchCandidate: _ => provisional++);
                return song.Candidates!;
            }

            Assert.AreEqual(0, (await Discover(print: false)).Count);
            var displayed = await Discover(print: true);
            Assert.AreEqual(1, displayed.Count, "A read-only print must not discard a peer solely because all matching files are locked.");
            Assert.AreEqual(SearchResultVisibility.Locked, displayed.Single().Visibility);
            Assert.AreEqual(0, provisional, "Read-only discovery must not start a provisional download.");
            Assert.AreEqual(0, client.DownloadCallCount);
            settings.Search.NecessaryCond.ExcludeLocked = true;
            Assert.AreEqual(0, (await Discover(print: true)).Count);
            settings.Search.NecessaryCond.ExcludeLocked = false;
            settings.Search.PreferredCond.ExcludeLocked = false;
            Assert.AreEqual(0, (await Discover(print: false)).Count);
            settings.Search.NecessaryCond.BannedUsers = ["private"];
            Assert.AreEqual(0, (await Discover(print: true)).Count,
                "Read-only visibility must still respect configured peer conditions.");
        }

        [TestMethod]
        public async Task FileSearchPreservesProtocolTermsAndCapsConcurrentReplies()
        {
            var client = CreateMockClient([]);
            string text = "*rossing -live";
            var native = SearchQuery.FromText(text);
            client.SearchHandler = (query, receive, options, ct) =>
            {
                CollectionAssert.AreEqual(native.Terms.ToArray(), query.Terms.ToArray());
                CollectionAssert.AreEqual(native.Exclusions.ToArray(), query.Exclusions.ToArray());
                foreach (string peer in new[] { "first", "second" })
                    receive(new SearchResponse(peer, 1, true, 0, 0, [TestHelpers.CreateSlFile("Crossing.mp3")]));
                return Task.FromResult(new Search(query, new SearchScope(SearchScopeType.Network), 1, SearchStates.Completed, 2, 2, 0));
            };
            var settings = TestHelpers.CreateDefaultSettings().Download;
            settings.Search.ResponseLimit = 1;
            using var searcher = CreateSearcher(client, settings);
            var job = new SearchJob(text);
            await searcher.Search(job, settings.Search, CancellationToken.None);
            Assert.AreEqual(1, job.ResultCount);
        }

        [TestMethod]
        public async Task Search_StartedByTheUser_DoesNotQueueBehindAutomaticSearches()
        {
            var client = CreateMockClient(TestHelpers.CreateTestIndex());
            var settings = TestHelpers.CreateDefaultSettings().Download;
            var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            int searches = 0;
            client.BeforeSearchAsync = (_, _) => Interlocked.Increment(ref searches) == 1 ? held.Task : Task.CompletedTask;
            using var searcher = new Searcher(client, TestHelpers.CreatePeerFailureTracker(), new DownloadEvents(), 10, 10,
                concurrentSearches: 1);
            Task automatic = searcher.SearchSong(new SongJob(new SongQuery { Artist = "testartist", Title = "testsong" }),
                settings.Search, CancellationToken.None);

            var manual = new SearchJob("testartist testsong");
            await searcher.Search(manual, settings.Search, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));

            Assert.IsFalse(automatic.IsCompleted);
            held.SetResult();
            await automatic;
        }

        [TestMethod]
        public async Task SearchSong_ConnectionLostDuringSearch_WaitsForLoginAndSearchesAgain()
        {
            var client = CreateMockClient(TestHelpers.CreateTestIndex());
            client.FailNextSearchWithDisconnect();
            var settings = TestHelpers.CreateDefaultSettings().Download;
            int waits = 0;
            using var searcher = new Searcher(client, TestHelpers.CreatePeerFailureTracker(), new DownloadEvents(), 10, 10,
                waitUntilReady: _ =>
                {
                    if (Interlocked.Increment(ref waits) == 2)
                        client.RaiseStateChanged(SoulseekClientStates.Connected | SoulseekClientStates.LoggedIn);
                    return Task.CompletedTask;
                });
            var song = new SongJob(new SongQuery { Artist = "testartist", Title = "testsong" });

            await searcher.SearchSong(song, settings.Search, CancellationToken.None);

            Assert.AreEqual(2, client.SearchCallCount);
            Assert.IsTrue(song.Candidates!.Count > 0);
        }

        [TestMethod]
        public async Task SearchSong_UpdatesActivityPhaseThroughSearchAndProjection()
        {
            var client = CreateMockClient(TestHelpers.CreateTestIndex());
            var settings = TestHelpers.CreateDefaultSettings().Download;
            var registry = TestHelpers.CreatePeerFailureTracker();
            var searcher = new Searcher(client, registry, new DownloadEvents(), 10, 10);
            var song = new SongJob(new SongQuery { Artist = "testartist", Title = "testsong" });
            var phases = new List<JobActivityPhase>();

            song.PropertyChanged += (_, args) =>
            {
                if (args.PropertyName == nameof(Job.ActivityPhase))
                    phases.Add(song.ActivityPhase);
            };

            await searcher.SearchSong(song, settings.Search, CancellationToken.None);

            AssertPhaseOrder(
                phases,
                JobActivityPhase.WaitingForSearchConcurrency,
                JobActivityPhase.Searching,
                JobActivityPhase.ProcessingSearchResults);
            Assert.AreEqual(JobLifecycleState.Running, song.LifecycleState);
            Assert.AreEqual(JobActivityPhase.ProcessingSearchResults, song.ActivityPhase);
            Assert.AreEqual(JobTerminalOutcome.None, song.TerminalOutcome);
        }

        [TestMethod]
        public async Task SearchAlbum_CoalescesDiscoveryProgressPerResponseAndPublishesExactFinalCount()
        {
            Soulseek.File[] files = Enumerable.Range(1, 256)
                .Select(index => TestHelpers.CreateSlFile(
                    $@"ELO\Time\{index:D3}. Track.mp3",
                    length: 180 + index))
                .ToArray();
            var response = new SearchResponse("User", 1, true, 1000, 0, files);
            var client = CreateMockClient([response]);
            var settings = TestHelpers.CreateDefaultSettings().Download;
            var registry = TestHelpers.CreatePeerFailureTracker();
            var events = new DownloadEvents();
            var searcher = new Searcher(client, registry, events, 10, 10);
            var album = new AlbumJob(new AlbumQuery { Artist = "ELO", Album = "Time" });
            var counts = new List<int>();

            events.JobDiscoveryChanged += change =>
            {
                if (change.Job.Id == album.Id && change.Discovery != null)
                    counts.Add(change.Discovery.RawResultCount);
            };

            await searcher.SearchAlbum(album, settings.Search, CancellationToken.None);

            Assert.IsTrue(counts.Count > 0, "The visible album job must receive discovery progress.");
            Assert.AreEqual(files.Length, counts[^1], "The final progress count must include every result.");
            Assert.AreEqual(files.Length, album.Discovery?.RawResultCount);
            Assert.AreEqual(1, album.Results.Count);
        }

        [TestMethod]
        public async Task SearchAlbum_ReturnsMatchingResults()
        {
            var index = TestHelpers.CreateTestIndex();
            var settings = TestHelpers.CreateDefaultSettings().Download;
            var client = CreateMockClient(index);
            var searcher = CreateSearcher(client, settings);
            var album = new AlbumJob(new AlbumQuery { Album = "testalbum", Artist = "testartist" });

            await searcher.SearchAlbum(album, settings.Search, CancellationToken.None);

            var testUserFolder = album.Results.First(folder => folder.Username == "testuser");
            Assert.AreEqual(4, testUserFolder.Files.Count);
            CollectionAssert.AreEqual(
                index.First(response => response.Username == "testuser").Files.Select(file => file.Filename).ToList(),
                testUserFolder.Files.Select(file => file.Candidate.Target.Filename).ToList());
        }

        [TestMethod]
        public void AlbumFolders_PreservesAlbumModeSorterOrder()
        {
            var badResponse = new SearchResponse("SlowUser", 1, false, 1, 10,
            [
                TestHelpers.CreateSlFile(@"ELO\Discovery\01. Track.mp3", length: 200),
            ]);
            var goodResponse = new SearchResponse("GoodUser", 2, true, 1000, 0,
            [
                TestHelpers.CreateSlFile(@"ELO\Time\01. Track.mp3", length: 200),
            ]);

            var rawResults = new List<(SearchResponse Response, Soulseek.File File)>
            {
                (badResponse, badResponse.Files.First()),
                (goodResponse, goodResponse.Files.First()),
            };
            var search = TestHelpers.CreateDefaultSettings().Download.Search;
            var folders = SearchResultProjector.AlbumFolders(rawResults, new AlbumQuery { Artist = "ELO", Album = "Time" }, search);

            Assert.AreEqual(2, folders.Count);
            Assert.AreEqual("GoodUser", folders[0].Username, "Album folders should inherit first-seen order from album-mode result sorting, not raw arrival order.");
            Assert.AreEqual(@"ELO\Time", folders[0].FolderPath);
        }

        [TestMethod]
        public void AlbumFolders_PrefersFuzzyStrictAlbumMatchOverTechnicalPrefs()
        {
            var unrelated = new SearchResponse("FastUnrelated", 1, true, 30_000 * 1024, 0,
            [
                TestHelpers.CreateSlFile(@"FLAC\CD1\18 - Forze DJ Team - '98 To Piano.flac", length: 210, sampleRate: 44100),
            ]);
            var matching = new SearchResponse("SlowAlbumMatch", 2, true, 500 * 1024, 0,
            [
                TestHelpers.CreateSlFile(@"Diverse System\AD：PIANO X\01 - 噓喰らいの怪物.flac", length: 238, sampleRate: 44100),
            ]);

            var rawResults = new List<(SearchResponse Response, Soulseek.File File)>
            {
                (unrelated, unrelated.Files.First()),
                (matching, matching.Files.First()),
            };
            var search = TestHelpers.CreateDefaultSettings().Download.Search;

            var folders = SearchResultProjector.AlbumFolders(rawResults, new AlbumQuery { Album = "AD:PIANO X" }, search);

            Assert.AreEqual(2, folders.Count);
            Assert.AreEqual("SlowAlbumMatch", folders[0].Username);
            Assert.AreEqual(@"Diverse System\AD：PIANO X", folders[0].FolderPath);
        }

        [TestMethod]
        public void AlbumFolders_MeetAPreferredQualityOnlyWhenEveryTrackDoes()
        {
            // The partial folder holds the single best file. One preferred track must not carry the rest.
            var partial = new SearchResponse("Partial", 1, true, 1000 * 1024, 0,
            [
                TestHelpers.CreateSlFile(@"Artist\Album\01. Track.flac", bitrate: 1400, length: 180),
                TestHelpers.CreateSlFile(@"Artist\Album\02. Track.mp3", bitrate: 320, length: 200),
                TestHelpers.CreateSlFile(@"Artist\Album\cover.jpg"),
            ]);
            var whole = new SearchResponse("Whole", 2, true, 1000 * 1024, 0,
            [
                TestHelpers.CreateSlFile(@"Artist\Album\01. Track.flac", bitrate: 900, length: 180),
                TestHelpers.CreateSlFile(@"Artist\Album\02. Track.flac", bitrate: 900, length: 200),
                TestHelpers.CreateSlFile(@"Artist\Album\cover.jpg"),
            ]);
            var search = TestHelpers.CreateDefaultSettings().Download.Search;
            search.PreferredCond = new FileConditions { Formats = ["flac"] };

            var folders = SearchResultProjector.AlbumFolders(
                new[] { partial, whole }.SelectMany(response => response.Files.Select(file => (response, file))).ToList(),
                new AlbumQuery { Artist = "Artist", Album = "Album" }, search);

            CollectionAssert.AreEqual(new[] { "Whole", "Partial" }, folders.Select(folder => folder.Username).ToArray());
            Assert.AreEqual(SearchPreferenceTier.Preferred, folders[0].BestProjectionFile!.ConditionFacts.PreferenceTier);
            Assert.AreEqual(SearchPreferenceTier.Other, folders[1].BestProjectionFile!.ConditionFacts.PreferenceTier);
            // The file itself keeps its own facts.
            Assert.AreEqual(SearchPreferenceTier.Preferred, folders[1].ProjectionFiles!
                .Single(file => file.Input.Filename.EndsWith(".flac", StringComparison.Ordinal)).ConditionFacts.PreferenceTier);
        }

        [TestMethod]
        [DataRow(false, false)]
        [DataRow(false, true)]
        [DataRow(true, false)]
        [DataRow(true, true)]
        public async Task AlbumQualityUsesLockedEvidenceOnlyForReadOnlyDiscovery(bool group, bool strict)
        {
            var responses = new[]
            {
                new SearchResponse("mixed", 1, true, 1000, 0,
                    [TestHelpers.CreateSlFile(@"Artist\Album\01. Track.mp3", length: 180)],
                    lockedFileList: [TestHelpers.CreateSlFile(@"Artist\Album\02. Track.flac", length: 180)]),
                new SearchResponse("private", 2, true, 1000, 0, [],
                    lockedFileList: [TestHelpers.CreateSlFile(@"Artist\Album\01. Track.flac", length: 180)]),
            };
            var client = CreateMockClient(responses.ToList());
            var settings = TestHelpers.CreateDefaultSettings().Download;
            settings.Search.NecessaryCond.Formats = ["flac"];
            settings.Search.StrictAlbumQuality = strict;
            settings.Search.MinGroupShares = 1;
            using var searcher = CreateSearcher(client, settings);
            var query = new AlbumQuery { Artist = "Artist", Album = "Album" };
            async Task<List<AlbumFolder>> Discover(bool print)
            {
                settings.PrintOption = print ? PrintOption.Results | PrintOption.Full : PrintOption.None;
                if (group)
                {
                    var job = new AlbumGroupsJob(query) { Config = settings };
                    await searcher.SearchAlbumGroups(job, settings.Search, CancellationToken.None);
                    return job.Albums.SelectMany(album => album.Results).ToList();
                }
                var album = new AlbumJob(query) { Config = settings };
                await searcher.SearchAlbum(album, settings.Search, CancellationToken.None);
                return album.Results;
            }

            Assert.AreEqual(0, (await Discover(print: false)).Count,
                "A private FLAC must not qualify public MP3s for automatic album execution.");
            var displayed = await Discover(print: true);
            CollectionAssert.AreEquivalent(strict ? new[] { "private" } : ["mixed", "private"],
                displayed.Select(folder => folder.Username).ToArray());
            Assert.IsTrue(displayed.Single(folder => folder.Username == "private").Files.All(
                file => file.Candidate.Visibility == SearchResultVisibility.Locked));
            if (!strict)
            {
                Assert.AreEqual(2, displayed.Single(folder => folder.Username == "mixed").Files.Count,
                    "Read-only quality covers the whole observed folder, including its public nonmatching track.");
            }
            Assert.AreEqual(2, client.SearchCallCount);
        }

        [TestMethod]
        public void AlbumFolders_RequiredQualityConditions_RankFoldersByCoverageWithoutPartialFiltering()
        {
            static SearchResponse Response(string user, params string[] extensions)
            {
                var files = extensions
                    .Select((extension, index) => TestHelpers.CreateSlFile($@"ELO\Time\{index + 1:D2}. Track {index + 1}.{extension}", length: 180 + index))
                    .ToArray();
                return new SearchResponse(user, 1, true, 1000, 0, files);
            }

            var full = Response("full", "flac", "flac", "flac");
            var high = Response("high", "flac", "flac", "mp3");
            var low = Response("low", "flac", "mp3", "mp3");
            var none = Response("none", "mp3", "mp3", "mp3");
            var rawResults = new[] { none, low, high, full }
                .SelectMany(response => response.Files.Select(file => (response, file)))
                .ToList();
            var search = TestHelpers.CreateDefaultSettings().Download.Search;
            search.NecessaryCond.Formats = ["flac"];

            var folders = SearchResultProjector.AlbumFolders(rawResults, new AlbumQuery { Artist = "ELO", Album = "Time" }, search);

            CollectionAssert.AreEqual(new[] { "full", "high", "low" }, folders.Select(f => f.Username).ToList());
            Assert.AreEqual(3, folders.Single(f => f.Username == "high").Files.Count, "Mixed-quality folders must remain whole; quality conditions rank/reject folders, not individual files.");
            Assert.AreEqual(2, folders.Single(f => f.Username == "high").SearchAudioQualityCoverage.MatchingFileCount);
            Assert.AreEqual(3, folders.Single(f => f.Username == "high").SearchAudioQualityCoverage.AudioFileCount);
            Assert.AreEqual(2, folders.Single(f => f.Username == "high").SearchAudioQualityCoverage.Format.MatchingFileCount);
        }

        [TestMethod]
        public void AlbumFolders_StrictAlbumQuality_RequiresEveryAudioFileToMatch()
        {
            var full = new SearchResponse("full", 1, true, 1000, 0,
            [
                TestHelpers.CreateSlFile(@"ELO\Time\01. Track 1.flac", length: 180),
                TestHelpers.CreateSlFile(@"ELO\Time\02. Track 2.flac", length: 181),
            ]);
            var mixed = new SearchResponse("mixed", 1, true, 1000, 0,
            [
                TestHelpers.CreateSlFile(@"ELO\Time\01. Track 1.flac", length: 180),
                TestHelpers.CreateSlFile(@"ELO\Time\02. Track 2.mp3", length: 181),
            ]);
            var rawResults = new[] { mixed, full }
                .SelectMany(response => response.Files.Select(file => (response, file)))
                .ToList();
            var search = TestHelpers.CreateDefaultSettings().Download.Search;
            search.NecessaryCond.Formats = ["flac"];
            search.StrictAlbumQuality = true;

            var folders = SearchResultProjector.AlbumFolders(rawResults, new AlbumQuery { Artist = "ELO", Album = "Time" }, search);

            CollectionAssert.AreEqual(new[] { "full" }, folders.Select(f => f.Username).ToList());
        }

        [TestMethod]
        public void AlbumFolders_AlbumIdentityBeatsQualityCoverage()
        {
            var matchingMixed = new SearchResponse("matching-mixed", 1, true, 500 * 1024, 0,
            [
                TestHelpers.CreateSlFile(@"Diverse System\AD：PIANO X\01 - Song.flac", length: 180),
                TestHelpers.CreateSlFile(@"Diverse System\AD：PIANO X\02 - Song.mp3", length: 181),
            ]);
            var unrelatedFull = new SearchResponse("unrelated-full", 1, true, 30_000 * 1024, 0,
            [
                TestHelpers.CreateSlFile(@"FLAC\CD1\01 - Song.flac", length: 180),
                TestHelpers.CreateSlFile(@"FLAC\CD1\02 - Song.flac", length: 181),
            ]);
            var rawResults = new[] { unrelatedFull, matchingMixed }
                .SelectMany(response => response.Files.Select(file => (response, file)))
                .ToList();
            var search = TestHelpers.CreateDefaultSettings().Download.Search;
            search.NecessaryCond.Formats = ["flac"];

            var folders = SearchResultProjector.AlbumFolders(rawResults, new AlbumQuery { Album = "AD:PIANO X" }, search);

            Assert.AreEqual("matching-mixed", folders[0].Username);
        }

        [TestMethod]
        public void AlbumFolders_RequiredQualityConditions_RankSeparateCoverageBucketsInSortOrder()
        {
            static SearchResponse Response(string user, params Soulseek.File[] files)
                => new(user, 1, true, 1000, 0, files);

            var perfectFormatWeakBitrate = Response("format-wins",
                TestHelpers.CreateSlFile(@"ELO\Time\01. Track 1.flac", length: 180, bitrate: 900),
                TestHelpers.CreateSlFile(@"ELO\Time\02. Track 2.flac", length: 181, bitrate: 128),
                TestHelpers.CreateSlFile(@"ELO\Time\03. Track 3.flac", length: 182, bitrate: 128));
            var weakerFormatPerfectBitrate = Response("bitrate-loses",
                TestHelpers.CreateSlFile(@"ELO\Time\01. Track 1.flac", length: 180, bitrate: 900),
                TestHelpers.CreateSlFile(@"ELO\Time\02. Track 2.flac", length: 181, bitrate: 900),
                TestHelpers.CreateSlFile(@"ELO\Time\03. Track 3.mp3", length: 182, bitrate: 900));
            var rawResults = new[] { weakerFormatPerfectBitrate, perfectFormatWeakBitrate }
                .SelectMany(response => response.Files.Select(file => (response, file)))
                .ToList();
            var search = TestHelpers.CreateDefaultSettings().Download.Search;
            search.NecessaryCond.Formats = ["flac"];
            search.NecessaryCond.MinBitrate = 900;

            var folders = SearchResultProjector.AlbumFolders(rawResults, new AlbumQuery { Artist = "ELO", Album = "Time" }, search);

            CollectionAssert.AreEqual(new[] { "format-wins", "bitrate-loses" }, folders.Select(f => f.Username).ToList());
            Assert.AreEqual(3, folders[0].SearchAudioQualityCoverage.Format.MatchingFileCount);
            Assert.AreEqual(1, folders[0].SearchAudioQualityCoverage.Bitrate.MatchingFileCount);
            Assert.AreEqual(2, folders[1].SearchAudioQualityCoverage.Format.MatchingFileCount);
            Assert.AreEqual(3, folders[1].SearchAudioQualityCoverage.Bitrate.MatchingFileCount);
        }

        [TestMethod]
        public void AlbumFolders_IgnoresFuzzyStrictAlbumMatch_WhenStringSortConditionsIgnored()
        {
            var unrelated = new SearchResponse("FastUnrelated", 1, true, 30_000 * 1024, 0,
            [
                TestHelpers.CreateSlFile(@"FLAC\CD1\18 - Forze DJ Team - '98 To Piano.flac", length: 210, sampleRate: 44100),
            ]);
            var matching = new SearchResponse("SlowAlbumMatch", 2, true, 500 * 1024, 0,
            [
                TestHelpers.CreateSlFile(@"Diverse System\AD：PIANO X\01 - 噓喰らいの怪物.flac", length: 238, sampleRate: 44100),
            ]);

            var rawResults = new List<(SearchResponse Response, Soulseek.File File)>
            {
                (matching, matching.Files.First()),
                (unrelated, unrelated.Files.First()),
            };
            var search = TestHelpers.CreateDefaultSettings().Download.Search;

            var folders = SearchResultProjector.AlbumFolders(
                rawResults,
                new AlbumQuery { Album = "AD:PIANO X" },
                search,
                ignoreStringSortConditions: true);

            Assert.AreEqual(2, folders.Count);
            Assert.AreEqual("FastUnrelated", folders[0].Username);
        }

        [TestMethod]
        public void IncrementalAlbumFolders_MatchesFullAlbumFolders_WhenFedInChunks()
        {
            var rawResults = new List<(SearchResponse Response, Soulseek.File File)>();
            for (int user = 0; user < 8; user++)
            {
                var files = new List<Soulseek.File>();
                for (int track = 1; track <= 4; track++)
                    files.Add(TestHelpers.CreateSlFile($@"Music\User{user}\Album {user % 3}\{track:D2}. Track {track}.flac", length: 180 + track));
                files.Add(TestHelpers.CreateSlFile($@"Music\User{user}\Album {user % 3}\cover.jpg"));

                var response = new SearchResponse($"User{user}", 1, user % 2 == 0, (100 + user) * 1024, 0, files);
                rawResults.AddRange(files.Select(file => (response, file)));
            }

            var query = new AlbumQuery { Artist = "Artist", Album = "Album" };
            var search = TestHelpers.CreateDefaultSettings().Download.Search;
            var expected = SearchResultProjector.AlbumFolders(rawResults, query, search);
            var incremental = new IncrementalAlbumFolderProjector(query, search, new ConcurrentDictionary<string, int>());

            var observedPrefix = new List<(SearchResponse Response, Soulseek.File File)>();
            foreach (var chunk in rawResults.Chunk(5))
            {
                observedPrefix.AddRange(chunk);
                AlbumFolderProjectionChanges changes = incremental.AddRangeAndGetChanges(chunk);
                List<AlbumFolder> expectedPrefix = SearchResultProjector.AlbumFolders(
                    observedPrefix, query, search);
                CollectionAssert.AreEqual(
                    expectedPrefix.Select(x => x.Username + "\\" + x.FolderPath).ToList(),
                    changes.Folders.Select(x => x.Username + "\\" + x.FolderPath).ToList());
            }

            var actual = incremental.Snapshot();

            CollectionAssert.AreEqual(
                expected.Select(x => x.Username + "\\" + x.FolderPath).ToList(),
                actual.Select(x => x.Username + "\\" + x.FolderPath).ToList());
            CollectionAssert.AreEqual(
                expected.Select(x => x.SearchAudioFileCount).ToList(),
                actual.Select(x => x.SearchAudioFileCount).ToList());
        }

        [TestMethod]
        public void IncrementalAlbumFolders_MatchesFullAlbumFolders_WithProjectionOptions()
        {
            static SearchResponse Response(string user, params Soulseek.File[] files)
                => new(user, 1, true, 1000, 0, files);

            var goodMixed = Response(
                "good-mixed",
                TestHelpers.CreateSlFile(@"Diverse System\AD：PIANO X\01 - Song.flac", length: 180),
                TestHelpers.CreateSlFile(@"Diverse System\AD：PIANO X\02 - Song.mp3", length: 181));
            var unrelatedFull = Response(
                "unrelated-full",
                TestHelpers.CreateSlFile(@"FLAC\CD1\01 - Song.flac", length: 180),
                TestHelpers.CreateSlFile(@"FLAC\CD1\02 - Song.flac", length: 181));
            var rawResults = new[] { goodMixed, unrelatedFull }
                .SelectMany(response => response.Files.Select(file => (response, file)))
                .ToList();
            var query = new AlbumQuery { Album = "AD:PIANO X" };
            var search = TestHelpers.CreateDefaultSettings().Download.Search;
            search.NecessaryCond.Formats = ["flac"];

            var expected = SearchResultProjector.AlbumFolders(
                rawResults,
                query,
                search,
                ignoreStringSortConditions: true);
            var incremental = new IncrementalAlbumFolderProjector(
                query,
                search,
                ignoreStringSortConditions: true);

            foreach (var chunk in rawResults.Chunk(1))
                incremental.AddRange(chunk);

            var actual = incremental.Snapshot();

            CollectionAssert.AreEqual(
                expected.Select(FolderKey).ToList(),
                actual.Select(FolderKey).ToList());
            CollectionAssert.AreEqual(
                expected.Select(x => x.SearchAudioQualityCoverage.Format.MatchingFileCount).ToList(),
                actual.Select(x => x.SearchAudioQualityCoverage.Format.MatchingFileCount).ToList());

            static string FolderKey(AlbumFolder folder)
                => folder.Username + "\\" + folder.FolderPath;
        }

        [TestMethod]
        public void IncrementalAlbumFolders_DeterministicOrderAdmitsEarlierFoldersLater()
        {
            var query = new AlbumQuery { Album = "Album" };
            var search = TestHelpers.CreateDefaultSettings().Download.Search;
            var incremental = new IncrementalAlbumFolderProjector(
                query, search, sortMode: FolderSortMode.DeterministicUnranked);
            var expected = new List<string>();
            foreach ((string username, string path) in new[]
            {
                ("z-peer", @"Music\Album Z"),
                ("a-peer", @"Music\Album B"),
                ("a-peer", @"Music\Album A"),
            })
            {
                Soulseek.File file = TestHelpers.CreateSlFile(
                    $@"{path}\01. Track.flac", length: 180);
                var response = new SearchResponse(username, 1, true, 1000, 0, [file]);
                expected.Add(username + "\\" + path);
                AlbumFolderProjectionChanges changes = incremental.AddRangeAndGetChanges(
                    [(response, file)]);
                CollectionAssert.AreEqual(
                    expected.Order(StringComparer.Ordinal).ToArray(),
                    changes.Folders.Select(folder => folder.Username + "\\" + folder.FolderPath)
                        .ToArray());
            }
        }

        private static (SearchResponse Response, Soulseek.File File)[] AlbumPeer(string user, int tracks, int uploadSpeed)
        {
            var files = Enumerable.Range(1, tracks).Select(i =>
                TestHelpers.CreateSlFile($@"Music\Artist\Album\{i:D2} - Track {i}.mp3", bitrate: 320, length: 180)).ToArray();
            var response = new SearchResponse(user, 1, true, uploadSpeed, 0, files);
            return files.Select(file => (response, file)).ToArray();
        }

        [TestMethod]
        public void AlbumFolders_RankFoldersBelowTheCommonTrackCountAfterCompleteOnes()
        {
            var query = new AlbumQuery { Artist = "Artist", Album = "Album" };
            var search = TestHelpers.CreateDefaultSettings().Download.Search;
            search.PreferCommonTrackCount = true;
            var fragment = AlbumPeer("fragment", 2, 10_000_000);
            var complete = AlbumPeer("complete1", 12, 1000).Concat(AlbumPeer("complete2", 12, 1000)).ToArray();
            var incremental = new IncrementalAlbumFolderProjector(query, search, new ConcurrentDictionary<string, int>());

            AlbumFolderProjectionChanges first = incremental.AddRangeAndGetChanges(fragment);
            AlbumFolderProjectionChanges second = incremental.AddRangeAndGetChanges(complete);

            Assert.AreEqual("fragment", first.Folders[0].Username);
            Assert.AreEqual("fragment", second.Folders[^1].Username);
            Assert.IsTrue(second.Updated.Any(folder => folder.Username == "fragment"),
                "A moved reference republishes the folder it re-ranks.");
            CollectionAssert.AreEqual(
                SearchResultProjector.AlbumFolders(fragment.Concat(complete), query, search).Select(folder => folder.Username).ToList(),
                second.Folders.Select(folder => folder.Username).ToList());

            search.PreferCommonTrackCount = false;
            Assert.AreEqual("fragment",
                SearchResultProjector.AlbumFolders(fragment.Concat(complete), query, search)[0].Username);
        }

        [TestMethod]
        [DataRow(null, "deluxe")]
        [DataRow(12, "standard")]
        public void AlbumFolders_TrackCountReferenceStaysWithinRequestedBounds(int? maxTrackCount, string expectedFirst)
        {
            var query = new AlbumQuery { Artist = "Artist", Album = "Album" };
            var search = TestHelpers.CreateDefaultSettings().Download.Search;
            search.NecessaryFolderCond.MaxTrackCount = maxTrackCount;
            search.PreferCommonTrackCount = true;
            var results = AlbumPeer("standard1", 12, 2000).Concat(AlbumPeer("standard2", 12, 1000))
                .Concat(AlbumPeer("deluxe1", 14, 2000)).Concat(AlbumPeer("deluxe2", 14, 1000)).Concat(AlbumPeer("deluxe3", 14, 1000))
                .Concat(AlbumPeer("fragment", 2, 20_000_000)).ToArray();

            List<AlbumFolder> folders = SearchResultProjector.AlbumFolders(results, query, search);

            Assert.IsTrue(folders.Take(2).All(folder => folder.Username.StartsWith(expectedFirst)));
            Assert.IsTrue(folders.FindIndex(folder => folder.Username == "fragment") >= 2);
        }

        [TestMethod]
        public void IncrementalAlbumFolders_MergesParentAndChildDirectories_WhenParentArrivesLast()
        {
            var childFile = TestHelpers.CreateSlFile(@"ELO\Time\Disc 1\01. Twilight.flac", length: 209);
            var parentFile = TestHelpers.CreateSlFile(@"ELO\Time\Cover.jpg");
            var childResponse = new SearchResponse("User1", 1, true, 1000, 0, [childFile]);
            var parentResponse = new SearchResponse("User1", 1, true, 1000, 0, [parentFile]);
            var query = new AlbumQuery { Artist = "ELO", Album = "Time" };
            var search = TestHelpers.CreateDefaultSettings().Download.Search;
            var incremental = new IncrementalAlbumFolderProjector(query, search);

            incremental.AddRange([(childResponse, childFile)]);
            incremental.AddRange([(parentResponse, parentFile)]);

            var folders = incremental.Snapshot();

            Assert.AreEqual(1, folders.Count);
            Assert.AreEqual(@"ELO\Time", folders[0].FolderPath);
            Assert.AreEqual(1, folders[0].SearchAudioFileCount);
            Assert.AreEqual(2, folders[0].Files.Count);
        }

        [TestMethod]
        [DataRow(false, false)]
        [DataRow(true, false)]
        [DataRow(false, true)]
        [DataRow(true, true)]
        public void IncrementalAlbumBranchesMatchOneShotAtEveryPrefix(bool reverse, bool discQuery)
        {
            var query = new AlbumQuery { Album = discQuery ? "CD1" : "" };
            var search = new SearchSettings
            {
                NecessaryCond = new FileConditions(), PreferredCond = new FileConditions { MinBitrate = 256 },
                NecessaryFolderCond = new FolderConditions { MaxTrackCount = 4 },
            };
            string[] paths =
            [
                @"共有\Album\Bonus\one.flac", @"共有\Album2\one.flac",
                "共有/Album/Extra/two.flac", @"共有\Album\CD1\two.flac",
                @"共有\Album\booklet.pdf", "共有/Album/cover.jpg",
                @"共有\Album\Bonus\Deep\three.flac", @"共有\Album2\two.flac",
                @"共有\Album\four.flac", @"共有\Album\five.flac", @"共有\root.flac",
                @"共有\Album\Bonus\one.flac",
            ];
            if (reverse) Array.Reverse(paths);
            var inputs = paths.Select((path, index) =>
            {
                var file = TestHelpers.CreateSlFile(path, length: 180 + index);
                var response = new SearchResponse("Péér", 1, true, 1000, 0, [file]);
                return SearchProjectionInput.FromLive(index + 1L, index + 1, response, file, DateTimeOffset.UnixEpoch)
                    with { Visibility = index % 2 == 0 ? SearchResultVisibility.Public : SearchResultVisibility.Locked };
            }).ToArray();
            var projector = new IncrementalAlbumFolderProjector(query, search);
            var snapshots = new List<(IReadOnlyList<AlbumFolder> Folders, string[] Expected)>();
            for (int count = 1; count <= inputs.Length; count++)
            {
                AlbumFolderProjectionChanges changes = projector.AddRangeAndGetChanges([inputs[count - 1]]);
                var expected = SearchResultProjector.AlbumFolders(inputs.Take(count), query, search);
                snapshots.Add((changes.Folders, Rows(expected)));
                // A retained target may hydrate just its connected branch, but
                // ancestors (including disc siblings) still decide its identity.
                foreach (string target in paths.Select(path => path[..Math.Max(path.LastIndexOf('\\'), path.LastIndexOf('/'))])
                    .Append("共有").Distinct(StringComparer.Ordinal))
                {
                    var scope = new AlbumFolderInputScope(query, target);
                    var scoped = SearchResultProjector.AlbumFolders(inputs.Take(count).Where(input => scope.Includes(input.Filename)), query, search);
                    CollectionAssert.AreEqual(Rows(expected.Where(folder => folder.FolderPath == target)),
                        Rows(scoped.Where(folder => folder.FolderPath == target)), target);
                }
            }
            projector.Clear();
            foreach (var snapshot in snapshots)
                CollectionAssert.AreEqual(snapshot.Expected, Rows(snapshot.Folders),
                    "Arrivals and Clear must not change an earlier folder, even when files were read lazily.");
            CollectionAssert.AreEqual(Rows(SearchResultProjector.AlbumFolders(inputs, query, search)),
                Rows(projector.AddRangeAndGetChanges(inputs).Folders));

            static string[] Rows(IEnumerable<AlbumFolder> folders) => folders.Select(folder =>
                System.Text.Json.JsonSerializer.Serialize(new
                {
                    folder.Username, folder.FolderPath, folder.SearchFileCount, folder.SearchAudioFileCount,
                    folder.SearchAudioQualityCoverage, folder.SearchSortedAudioLengths,
                    Files = folder.Files.Select(file => new { file.Query, file.Candidate.Target, file.Candidate.Evidence }),
                })).ToArray();
        }

        [TestMethod]
        [TestCategory("Load")]
        [DataRow(false)]
        [DataRow(true)]
        public void IncrementalAlbumFoldersPublishesWithoutMaterializingCandidatePrefixes(bool singleAlbum)
        {
            var query = new AlbumQuery();
            var search = new SearchSettings
            {
                NecessaryCond = new FileConditions(), PreferredCond = new FileConditions { ExcludeLocked = true },
                NecessaryFolderCond = new FolderConditions(),
            };
            var inputs = Enumerable.Range(0, 4_096).Select(index =>
            {
                var file = TestHelpers.CreateSlFile($@"Music\Album-{(singleAlbum ? 0 : index / 8):D4}\{index:D4}.flac", length: 180);
                var response = new SearchResponse("Peer", 1, true, 1000, 0, [file]);
                return SearchProjectionInput.FromLive(index + 1L, 1, response, file, DateTimeOffset.UnixEpoch)
                    with { Visibility = index % 8 == 7 ? SearchResultVisibility.Locked : SearchResultVisibility.Public };
            }).ToArray();
            var projector = new IncrementalAlbumFolderProjector(query, search);
            long before = GC.GetAllocatedBytesForCurrentThread();
            foreach (var batch in inputs.Chunk(64)) projector.AddRangeAndGetChanges(batch);
            var folders = projector.Snapshot();
            long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            Assert.AreEqual(singleAlbum ? 1 : 512, folders.Count);
            int filesPerAlbum = singleAlbum ? inputs.Length : 8;
            Assert.IsTrue(folders.All(folder => folder.SearchAudioFileCount == filesPerAlbum && folder.Files.Count == filesPerAlbum));
            Assert.IsLessThan(64L * 1024 * 1024, allocated,
                "Publishing album metadata must not repeatedly construct candidate files for an existing prefix.");
        }

        [TestMethod]
        public void IncrementalAlbumFolderChanges_ReportsAddedAndUpdatedFolders()
        {
            var track1 = TestHelpers.CreateSlFile(@"ELO\Time\01. Twilight.flac", length: 209);
            var track2 = TestHelpers.CreateSlFile(@"ELO\Time\02. Yours Truly.flac", length: 200);
            var response = new SearchResponse("User1", 1, true, 1000, 0, [track1, track2]);
            var query = new AlbumQuery { Artist = "ELO", Album = "Time" };
            var search = TestHelpers.CreateDefaultSettings().Download.Search;
            var incremental = new IncrementalAlbumFolderProjector(query, search);

            var first = incremental.AddRangeAndGetChanges([(response, track1)]);
            var second = incremental.AddRangeAndGetChanges([(response, track2)]);

            Assert.AreEqual(1, first.Added.Count);
            Assert.AreEqual(0, first.Updated.Count);
            Assert.AreEqual(0, first.Removed.Count);
            Assert.AreEqual(0, second.Added.Count);
            Assert.AreEqual(1, second.Updated.Count);
            Assert.AreEqual(0, second.Removed.Count);
            Assert.AreEqual(2, second.Updated[0].SearchAudioFileCount);


        }

        [TestMethod]
        public void IncrementalAlbumFolderChanges_DistinguishesSeparatorBearingIdentityComponents()
        {
            var firstFile = TestHelpers.CreateSlFile(@"beta\Album\01. Track.mp3", length: 180);
            var secondFile = TestHelpers.CreateSlFile(@"Album\01. Track.mp3", length: 181);
            var first = new SearchResponse("alpha", 1, true, 1000, 0, [firstFile]);
            var second = new SearchResponse(@"alpha\beta", 1, true, 1000, 0, [secondFile]);
            var query = new AlbumQuery { Album = "Album" };
            var search = TestHelpers.CreateDefaultSettings().Download.Search;
            var incremental = new IncrementalAlbumFolderProjector(query, search);

            AlbumFolderProjectionChanges changes = incremental.AddRangeAndGetChanges(
                [(first, firstFile), (second, secondFile)]);

            Assert.AreEqual(2, changes.Folders.Count);
            Assert.AreEqual(2, changes.Added.Count);
        }

        [TestMethod]
        public void IncrementalAlbumFolderChanges_ReportsRemovedFolderWhenNewFilesViolateTrackCount()
        {
            var track1 = TestHelpers.CreateSlFile(@"ELO\Time\01. Twilight.flac", length: 209);
            var track2 = TestHelpers.CreateSlFile(@"ELO\Time\02. Yours Truly.flac", length: 200);
            var response = new SearchResponse("User1", 1, true, 1000, 0, [track1, track2]);
            var search = TestHelpers.CreateDefaultSettings().Download.Search;
            search.NecessaryFolderCond.MaxTrackCount = 1;
            var query = new AlbumQuery { Artist = "ELO", Album = "Time" };
            var incremental = new IncrementalAlbumFolderProjector(query, search);

            var first = incremental.AddRangeAndGetChanges([(response, track1)]);
            var second = incremental.AddRangeAndGetChanges([(response, track2)]);

            Assert.AreEqual(@"ELO\Time", first.Added[0].FolderPath);
            Assert.AreEqual(0, second.Added.Count);
            Assert.AreEqual(0, second.Updated.Count);
            Assert.AreEqual(1, second.Removed.Count);
            Assert.AreEqual(@"ELO\Time", second.Removed[0].FolderPath);
            Assert.AreEqual(0, second.Folders.Count);
        }

        [TestMethod]
        public void AlbumFolders_MinTrackCount_FiltersNormalAlbumSearchResult()
        {
            var track = TestHelpers.CreateSlFile(@"ELO\Time\01. Twilight.flac", length: 209);
            var response = new SearchResponse("User1", 1, true, 1000, 0, [track]);
            var search = TestHelpers.CreateDefaultSettings().Download.Search;
            search.NecessaryFolderCond.MinTrackCount = 10;
            var query = new AlbumQuery { Artist = "ELO", Album = "Time" };

            var folders = SearchResultProjector.AlbumFolders([(response, track)], query, search);

            Assert.AreEqual(0, folders.Count,
                "A normal album search result with too few visible tracks should be filtered before slow folder browsing.");
        }

        [TestMethod]
        public void AlbumFolders_IgnoresRootFilesAndKeepsTopLevelDiscFolders()
        {
            var rootFile = TestHelpers.CreateSlFile("Artist - Loose Track.mp3", length: 180);
            var discFile = TestHelpers.CreateSlFile(@"CD 1\01. Artist - Track.mp3", length: 181);
            var response = new SearchResponse("User1", 2, true, 1000, 0, [rootFile, discFile]);
            var search = TestHelpers.CreateDefaultSettings().Download.Search;

            List<AlbumFolder> folders = SearchResultProjector.AlbumFolders(
                [(response, rootFile), (response, discFile)],
                new AlbumQuery { Artist = "Artist" },
                search);

            Assert.AreEqual(1, folders.Count);
            Assert.AreEqual(@"CD 1", folders[0].FolderPath);
        }

        [TestMethod]
        public void AlbumFolders_MinTrackCount_DoesNotFilterTrackHintNetworkSearchResult()
        {
            var track = TestHelpers.CreateSlFile(@"ELO\Time\01. Twilight.flac", length: 209);
            var response = new SearchResponse("User1", 1, true, 1000, 0, [track]);
            var search = TestHelpers.CreateDefaultSettings().Download.Search;
            search.NecessaryFolderCond.MinTrackCount = 10;
            var query = new AlbumQuery { Artist = "ELO", SearchHint = "Twilight" };

            var folders = SearchResultProjector.AlbumFolders([(response, track)], query, search, enforceMinimumTrackCount: false);

            Assert.AreEqual(0, SearchResultProjector.AlbumFolders([(response, track)], query, search).Count,
                "A displayed minimum filters observed tracks even when discovery can defer it.");
            Assert.AreEqual(1, folders.Count,
                "When SearchHint supplies the network query, visible results may be only the hinted track and must not prove min-count failure.");
            Assert.AreEqual(@"ELO\Time", folders[0].FolderPath);
            Assert.AreEqual(1, folders[0].SearchAudioFileCount);
            Assert.IsFalse(folders[0].IsFullyRetrieved);
        }

        [TestMethod]
        public void AlbumFolders_MinTrackCount_DoesNotFilterStrictTitleSearchHintResult()
        {
            var track = TestHelpers.CreateSlFile(@"ELO\Time\01. Twilight.flac", length: 209);
            var response = new SearchResponse("User1", 1, true, 1000, 0, [track]);
            var search = TestHelpers.CreateDefaultSettings().Download.Search;
            search.NecessaryFolderCond.MinTrackCount = 10;
            search.NecessaryCond.StrictTitle = true;
            var query = new AlbumQuery { Artist = "ELO", Album = "Time", SearchHint = "Twilight" };

            var folders = SearchResultProjector.AlbumFolders([(response, track)], query, search, enforceMinimumTrackCount: false);

            Assert.AreEqual(0, SearchResultProjector.AlbumFolders([(response, track)], query, search).Count,
                "A displayed minimum filters observed tracks even when discovery can defer it.");
            Assert.AreEqual(1, folders.Count,
                "When SearchHint can become a title filter, visible results may be partial and must not prove min-count failure.");
            Assert.AreEqual(@"ELO\Time", folders[0].FolderPath);
        }

        [TestMethod]
        public void AlbumFolders_MaxTrackCount_FiltersVisibleOverflow()
        {
            var track1 = TestHelpers.CreateSlFile(@"ELO\Time\01. Twilight.flac", length: 209);
            var track2 = TestHelpers.CreateSlFile(@"ELO\Time\02. Yours Truly.flac", length: 200);
            var response = new SearchResponse("User1", 1, true, 1000, 0, [track1, track2]);
            var search = TestHelpers.CreateDefaultSettings().Download.Search;
            search.NecessaryFolderCond.MaxTrackCount = 1;
            var query = new AlbumQuery { Artist = "ELO", Album = "Time" };

            var folders = SearchResultProjector.AlbumFolders([(response, track1), (response, track2)], query, search);

            Assert.AreEqual(0, folders.Count,
                "A search result with more visible tracks than the max proves the complete folder cannot satisfy the max.");
        }

        [TestMethod]
        public void IncrementalAlbumFolderChanges_MinTrackCount_FiltersNormalAlbumSearchResult()
        {
            var track = TestHelpers.CreateSlFile(@"ELO\Time\01. Twilight.flac", length: 209);
            var response = new SearchResponse("User1", 1, true, 1000, 0, [track]);
            var search = TestHelpers.CreateDefaultSettings().Download.Search;
            search.NecessaryFolderCond.MinTrackCount = 10;
            var query = new AlbumQuery { Artist = "ELO", Album = "Time" };
            var incremental = new IncrementalAlbumFolderProjector(query, search);

            var changes = incremental.AddRangeAndGetChanges([(response, track)]);

            Assert.AreEqual(0, changes.Added.Count);
            Assert.AreEqual(0, changes.Folders.Count);
        }

        [TestMethod]
        [DataRow(@"ELO\Time", "CD 1", "CD 2", true)]
        [DataRow(@"ELO\Time", "[Disc One]", "cd-2", true)]
        [DataRow(@"ELO\ELO - Time (1981) {2CD}", "CD1 - Time", "Disc 2 [Time]", true)]
        [DataRow(@"ELO\Time", "ELO CD1", "ELO CD2", false)]
        [DataRow(@"Time\ELO", "Time CD1", "Time CD2", false)]
        [DataRow(@"ELO\Time Box", "CD1 - Timeless", "CD2 - Balance of Power", false)]
        [DataRow(@"ELO\Time", "ABCD 1", "CD 2001", false)]
        public void IncrementalAlbumFolders_CollapsesDiscFoldersLikeFullAlbumFolders(string album, string disc1, string disc2, bool joined)
        {
            var disc1File = TestHelpers.CreateSlFile($@"{album}\{disc1}\01. Twilight.flac", length: 209);
            var disc2File = TestHelpers.CreateSlFile($@"{album}\{disc2}\02. Hold On Tight.flac", length: 200);
            var response = new SearchResponse("User1", 1, true, 1000, 0, [disc1File, disc2File]);
            var rawResults = new List<(SearchResponse Response, Soulseek.File File)>
            {
                (response, disc1File),
                (response, disc2File),
            };
            var query = new AlbumQuery { Artist = "ELO", Album = "Time" };
            var search = TestHelpers.CreateDefaultSettings().Download.Search;
            var expected = SearchResultProjector.AlbumFolders(rawResults, query, search);
            var incremental = new IncrementalAlbumFolderProjector(query, search);

            incremental.AddRange(rawResults.Take(1));
            incremental.AddRange(rawResults.Skip(1));
            var actual = incremental.Snapshot();

            CollectionAssert.AreEqual(expected.Select(folder => folder.FolderPath).ToList(), actual.Select(folder => folder.FolderPath).ToList());
            CollectionAssert.AreEquivalent(joined ? [album] : new[] { $@"{album}\{disc1}", $@"{album}\{disc2}" },
                actual.Select(folder => folder.FolderPath).ToList());
        }

        [TestMethod]
        public void AlbumFolders_GroupsParentArtAndDiscSiblings_OrderIndependently()
        {
            var cover = TestHelpers.CreateSlFile(@"ELO\Time\cover.jpg", extension: ".jpg");
            var disc1 = TestHelpers.CreateSlFile(@"ELO\Time\Disc 1\01. Prologue.flac", length: 60);
            var disc2 = TestHelpers.CreateSlFile(@"ELO\Time\Disc 2\01. Twilight.flac", length: 209);
            var response = new SearchResponse("User1", 1, true, 1000, 0, [cover, disc1, disc2]);
            var query = new AlbumQuery { Artist = "ELO", Album = "Time" };
            var search = TestHelpers.CreateDefaultSettings().Download.Search;

            var forward = SearchResultProjector.AlbumFolders(
                [(response, cover), (response, disc1), (response, disc2)],
                query,
                search);
            var reversed = SearchResultProjector.AlbumFolders(
                [(response, disc2), (response, disc1), (response, cover)],
                query,
                search);

            Assert.AreEqual(1, forward.Count);
            Assert.AreEqual(1, reversed.Count);
            Assert.AreEqual(@"ELO\Time", forward[0].FolderPath);
            Assert.AreEqual(@"ELO\Time", reversed[0].FolderPath);
            CollectionAssert.AreEqual(
                forward[0].Files.Select(x => x.Filename).ToList(),
                reversed[0].Files.Select(x => x.Filename).ToList());
        }

        [TestMethod]
        public void SongUpgrade_ToAlbum_UsesSourceAlbumAndRequiresSourceTrackInFolder()
        {
            var song = new SongJob(new SongQuery
            {
                Artist = "Electric Light Orchestra",
                Album = "Time",
                Title = "Twilight",
                Length = 209,
            });

            var upgraded = song.Upgrade(album: true, group: false).Single();
            var album = (AlbumJob)upgraded;

            Assert.AreEqual("Electric Light Orchestra", album.Query.Artist);
            Assert.AreEqual("Time", album.Query.Album);
            Assert.AreEqual("", album.Query.SearchHint);
            Assert.IsNotNull(album.ExtractorFolderCond);
            CollectionAssert.AreEqual(new[] { "Twilight" }, album.ExtractorFolderCond.RequiredTrackTitles);
        }

        [TestMethod]
        public async Task SearchAlbum_RequiredTrackTitle_FiltersFoldersWithoutSourceTrack()
        {
            var index = new List<SearchResponse>
            {
                new("User1", 1, true, 100, 0,
                [
                    TestHelpers.CreateSlFile(@"ELO\Time\01. Prologue.mp3", length: 60),
                    TestHelpers.CreateSlFile(@"ELO\Time\02. Twilight.mp3", length: 209),
                    TestHelpers.CreateSlFile(@"ELO\Time\03. Yours Truly 2095.mp3", length: 201),
                ]),
                new("User2", 1, true, 100, 0,
                [
                    TestHelpers.CreateSlFile(@"ELO\Time\Twilight.jpg"),
                    TestHelpers.CreateSlFile(@"ELO\Time\01. Prologue.mp3", length: 60),
                    TestHelpers.CreateSlFile(@"ELO\Time\03. Yours Truly 2095.mp3", length: 201),
                ]),
            };
            var client = new MockSoulseekClient(index);
            var config = TestHelpers.CreateDefaultSettings().Download;
            config.Search.NecessaryFolderCond.RequiredTrackTitles = ["Twilight"];
            var searcher = CreateSearcher(client, config);
            var job = new AlbumJob(new AlbumQuery { Artist = "ELO", Album = "Time" });

            await searcher.SearchAlbum(job, config.Search, CancellationToken.None);

            Assert.AreEqual(1, job.Results.Count);
            Assert.AreEqual("User1", job.Results[0].Username);
        }

        [TestMethod]
        [DataRow("found-whole", "elo time", 0, 0)]
        [DataRow("found-in-part", "twilight", 1, 0)]
        [DataRow("found-too-many", "elo time", 1, 1)]
        [DataRow("no-answer", "twilight", 1, 1)]
        [DataRow("answer-lacks-known-file", "unrelated", 1, 1)]
        [DataRow("recent-browse", "twilight", 0, 0)]
        [DataRow("recent-browse-lacks-known-file", "twilight", 1, 0)]
        [DataRow("only-recent-browse", "twilight", 1, 0)]
        [DataRow("browsed-meanwhile", "twilight", 1, 0)]
        [DataRow("search-fails", "twilight", 1, 1)]
        [DataRow("nothing-known", "unrelated", 1, 0)]
        public async Task RetrieveDirectory_BrowsesOnlyWithoutAnotherWholeAnswer(
            string caseName, string query, int expectedPeerSearches, int expectedBrowses)
        {
            var directory = new PeerDirectoryIdentity("Peer", @"Music\ELO\Time");
            var files = new List<Soulseek.File>
            {
                TestHelpers.CreateSlFile(@"Music\ELO\Time\CD1\01. Twilight.mp3", length: 209),
                TestHelpers.CreateSlFile(@"Music\ELO\Time\CD2\01. Yours Truly 2095.mp3", length: 201),
                TestHelpers.CreateSlFile(@"Music\ELO\Time\CD2\Scans\back.jpg"),
                TestHelpers.CreateSlFile(@"Music\ELO\Time Remixes\01. Twilight.mp3", length: 209),
            };
            string[] expected = [.. files.Take(3).Select(file => file.Filename)];
            if (caseName == "found-too-many")
                files.AddRange(Enumerable.Range(0, 100).Select(i => TestHelpers.CreateSlFile($@"Music\ELO\Time Remixes\{i}.mp3")));
            var other = new SearchResponse("Other", 1, true, 100, 0, [TestHelpers.CreateSlFile(@"Music\ELO\Time\Other.mp3")]);
            var client = new MockSoulseekClient([other, new("Peer", 1, true, 100, 0, files)])
            {
                AnswersUserSearches = caseName is not ("no-answer" or "only-recent-browse" or "browsed-meanwhile"),
            };
            PeerDirectorySnapshot Listing(bool complete, params string[] names)
                => new(directory, [.. names.Select(name => new PeerFileTarget(new("Peer", name), 1, null))], complete);
            var source = new FakeDirectorySource(Listing(true, expected), caseName switch
            {
                "recent-browse" => [Listing(true, expected)],
                "recent-browse-lacks-known-file" => [Listing(true, expected[1])],
                "only-recent-browse" => [Listing(true, expected[1]), Listing(true, expected[1])],
                "browsed-meanwhile" => [null, Listing(true, expected)],
                _ => [],
            });
            using var searcher = new Searcher(client, TestHelpers.CreatePeerFailureTracker(), new DownloadEvents(), 10, 10, directorySource: source);
            var job = new SearchJob(query);
            await searcher.Search(job, new SearchSettings(), CancellationToken.None);
            var found = caseName == "answer-lacks-known-file"
                ? Listing(false, @"Music\ELO\Time\Gone.mp3")
                : job.Session.FindDirectory(directory);
            if (caseName == "only-recent-browse")
                expected = [expected[1]];
            if (caseName == "search-fails")
                client.FailNextSearch();

            var result = await searcher.RetrieveDirectory(directory, found, job, CancellationToken.None);

            Assert.IsTrue(result.IsComplete);
            CollectionAssert.AreEquivalent(expected, result.Files.Select(file => file.Filename).ToArray());
            Assert.AreEqual(expectedPeerSearches, client.UserSearchCallCount);
            Assert.AreEqual(expectedBrowses, source.BrowseCount);
        }

        [TestMethod]
        public async Task RetrieveDirectory_SearchesForOneQueuedFolderAtATime()
        {
            var answer = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var client = new MockSoulseekClient([new("Peer", 1, true, 100, 0, [TestHelpers.CreateSlFile(@"Music\Album\One.mp3")])])
            {
                AnswersUserSearches = true,
                BeforeSearchAsync = (_, _) => answer.Task,
            };
            using var searcher = new Searcher(client, TestHelpers.CreatePeerFailureTracker(), new DownloadEvents(), 10, 10);
            var directory = new PeerDirectoryIdentity("Peer", @"Music\Album");
            Task<PeerDirectorySnapshot> Retrieve(Job job)
                => searcher.RetrieveDirectory(directory, new(directory, [], isComplete: false), job, CancellationToken.None);

            var downloads = Enumerable.Range(0, 3)
                .Select(_ => Retrieve(new RemoteDirectoryJob(new RemoteDirectorySource.PeerDirectory(directory)))).ToList();
            Assert.AreEqual(1, client.UserSearchCallCount);
            // Someone waiting to see a folder does not queue behind downloads.
            var opened = Retrieve(new RetrieveFolderJob(directory));
            Assert.AreEqual(2, client.UserSearchCallCount);

            answer.SetResult();
            var results = await Task.WhenAll([.. downloads, opened]);
            Assert.IsTrue(results.All(result => result.Files.Count == 1));
        }

        private sealed class FakeDirectorySource(PeerDirectorySnapshot browsed, PeerDirectorySnapshot?[] recent) : IPeerDirectorySource
        {
            private readonly Queue<PeerDirectorySnapshot?> recent = new(recent);
            public int BrowseCount { get; private set; }

            public Task<PeerDirectorySnapshot?> FindRecentDirectoryAsync(PeerDirectoryIdentity directory, CancellationToken cancellationToken = default)
                => Task.FromResult(recent.TryDequeue(out var listing) ? listing : null);

            public Task<PeerDirectorySnapshot> RetrieveDirectoryAsync(PeerDirectoryIdentity directory, CancellationToken cancellationToken = default)
            {
                BrowseCount++;
                return Task.FromResult(browsed);
            }
        }

        [TestMethod]
        [DataRow(@"@@abcde\Music\Guns N' Roses\(1987) Appetite, Disc 1", "music guns n roses 1987 appetite disc 1")]
        [DataRow("Music/The Beatles/Café – Live", "music the *eatles café live")]
        [DataRow("Musik\\Cafe\u0301 Musik", "musik")]
        [DataRow("@@abcde", null)]
        [DataRow(@"U\2", null)]
        public void FolderSearch_UsesOnlyWordsEveryClientReadsAlike(string folderPath, string? expected)
        {
            var directory = new PeerDirectoryIdentity("Peer", folderPath);

            var query = FolderSearch.QueryFor(directory);

            Assert.AreEqual(expected, query?.SearchText);
            if (query != null)
                Assert.IsTrue(FolderSearch.AnyFindsWhole(directory, [query]));
        }

        [TestMethod]
        public async Task SearchAlbum_RequiredTrackTitles_RequiresEverySourceTrack()
        {
            var index = new List<SearchResponse>
            {
                new("User1", 1, true, 100, 0,
                [
                    TestHelpers.CreateSlFile(@"ELO\Time\01. Prologue.mp3", length: 60),
                    TestHelpers.CreateSlFile(@"ELO\Time\02. Twilight.mp3", length: 209),
                ]),
                new("User2", 1, true, 100, 0,
                [
                    TestHelpers.CreateSlFile(@"ELO\Time\01. Prologue.mp3", length: 60),
                    TestHelpers.CreateSlFile(@"ELO\Time\02. Twilight.mp3", length: 209),
                    TestHelpers.CreateSlFile(@"ELO\Time\03. Yours Truly 2095.mp3", length: 201),
                ]),
            };
            var client = new MockSoulseekClient(index);
            var config = TestHelpers.CreateDefaultSettings().Download;
            config.Search.NecessaryFolderCond.RequiredTrackTitles = ["Twilight", "Yours Truly 2095"];
            var searcher = CreateSearcher(client, config);
            var job = new AlbumJob(new AlbumQuery { Artist = "ELO", Album = "Time" });

            await searcher.SearchAlbum(job, config.Search, CancellationToken.None);

            Assert.AreEqual(1, job.Results.Count);
            Assert.AreEqual("User2", job.Results[0].Username);
        }

        [TestMethod]
        public async Task SearchAlbum_LargeResult_GroupsByFolderAndFiltersIncomplete()
        {
            var index = CreateSophisticatedIndex();
            var client = new MockSoulseekClient(index);
            var config = TestHelpers.CreateDefaultSettings().Download;
            var searcher = CreateSearcher(client, config);
            
            // Search for "ELO Time" specifically
            var job = new AlbumJob(new AlbumQuery { Artist = "ELO", Album = "Time" });

            await searcher.SearchAlbum(job, config.Search, CancellationToken.None);

            // We expect folders matching "ELO" AND "Time" (or at least "Time")
            // 1. User1: ELO\Time (10 tracks)
            // 2. User2: ELO\Time (Deluxe) (13 tracks)
            // 3. User3: Music\ELO - Time (5 tracks)
            // 5. User5: ELO - Time (10 tracks)
            // 6. User6: Shared\ELO\Time (10 tracks)
            // (User4: Discovery - should NOT be returned by MockSoulseekClient because query terms include "Time")
            
            Assert.AreEqual(5, job.Results.Count, "Should find folders matching album name search terms.");
            Assert.IsTrue(job.Results.Any(f => f.Username == "User1"), "User1 folder missing.");
            Assert.IsTrue(job.Results.All(f => !f.Files.Any(fi => fi.Filename.Contains("Dancing Queen"))), "Noise file not filtered!");
        }

        [TestMethod]
        public async Task SearchAlbum_MergesChildDirectoriesIntoAlbumFolder()
        {
            var index = new List<SearchResponse>
            {
                new("User1", 1, true, 100, 0,
                [
                    TestHelpers.CreateSlFile(@"ELO\Time\01. Prologue.mp3", length: 60),
                    TestHelpers.CreateSlFile(@"ELO\Time\02. Twilight.mp3", length: 209),
                    TestHelpers.CreateSlFile(@"ELO\Time\Scans\Time booklet.jpg"),
                ]),
            };
            var client = new MockSoulseekClient(index);
            var config = TestHelpers.CreateDefaultSettings().Download;
            var searcher = CreateSearcher(client, config);
            var job = new AlbumJob(new AlbumQuery { Artist = "ELO", Album = "Time" });

            await searcher.SearchAlbum(job, config.Search, CancellationToken.None);

            Assert.AreEqual(1, job.Results.Count, "Child directories should merge into the parent album folder.");
            Assert.AreEqual(@"ELO\Time", job.Results[0].FolderPath);
            Assert.IsTrue(job.Results[0].Files.Any(f => f.Filename.EndsWith(@"Scans\Time booklet.jpg")),
                "Merged album folder should retain non-audio files from child directories.");
        }

        [TestMethod]
        public async Task SearchAlbum_DiscSubfoldersCollapseToAlbumFolder()
        {
            var index = new List<SearchResponse>
            {
                new("User1", 1, true, 100, 0,
                [
                    TestHelpers.CreateSlFile(@"ELO\Time\Disc 1\01. Prologue.mp3", length: 60),
                    TestHelpers.CreateSlFile(@"ELO\Time\Disc 2\01. Twilight.mp3", length: 209),
                ]),
            };
            var client = new MockSoulseekClient(index);
            var config = TestHelpers.CreateDefaultSettings().Download;
            var searcher = CreateSearcher(client, config);
            var job = new AlbumJob(new AlbumQuery { Artist = "ELO", Album = "Time" });

            await searcher.SearchAlbum(job, config.Search, CancellationToken.None);

            Assert.AreEqual(1, job.Results.Count, "Disc folders should be treated as one album folder.");
            Assert.AreEqual(@"ELO\Time", job.Results[0].FolderPath);
            Assert.AreEqual(2, job.Results[0].Files.Count(f => !f.IsNotAudio));
        }

        [TestMethod]
        public async Task SearchAlbum_MatchesSearchJobAlbumProjection()
        {
            var index = CreateSophisticatedIndex();
            var client = new MockSoulseekClient(index);
            var config = TestHelpers.CreateDefaultSettings().Download;
            var searcher = CreateSearcher(client, config);
            var albumQuery = new AlbumQuery { Artist = "ELO", Album = "Time" };
            var albumJob = new AlbumJob(albumQuery);
            var searchJob = new SearchJob(albumQuery);

            await searcher.SearchAlbum(albumJob, config.Search, CancellationToken.None);
            await searcher.Search(searchJob, config.Search, CancellationToken.None);

            var projected = searchJob.GetAlbumFolders(config.Search).Items;

            CollectionAssert.AreEqual(
                albumJob.Results.Select(x => x.Username + "\\" + x.FolderPath).ToList(),
                projected.Select(x => x.Username + "\\" + x.FolderPath).ToList());
            CollectionAssert.AreEqual(
                albumJob.Results.Select(x => x.SearchAudioFileCount).ToList(),
                projected.Select(x => x.SearchAudioFileCount).ToList());
        }

        [TestMethod]
        public async Task SearchAlbum_DoesNotRequireAlbumNameInBasenames()
        {
            var index = new List<SearchResponse>
            {
                new("User1", 1, true, 100, 0,
                [
                    TestHelpers.CreateSlFile(@"Artist\Album\01. Track One.mp3", length: 180),
                    TestHelpers.CreateSlFile(@"Artist\Album\02. Track Two.mp3", length: 181),
                ]),
            };

            var client = new MockSoulseekClient(index);
            var config = TestHelpers.CreateDefaultSettings().Download;
            var searcher = CreateSearcher(client, config);
            var job = new AlbumJob(new AlbumQuery { Artist = "Artist", Album = "Album" });

            await searcher.SearchAlbum(job, config.Search, CancellationToken.None);

            Assert.AreEqual(1, job.Results.Count);
            Assert.AreEqual(@"Artist\Album", job.Results[0].FolderPath);
            Assert.AreEqual(2, job.Results[0].SearchAudioFileCount);
        }

        [TestMethod]
        public async Task SearchAlbum_StrictTitle_IsNoOpWithoutSearchHint()
        {
            var index = new List<SearchResponse>
            {
                new("User1", 1, true, 100, 0,
                [
                    TestHelpers.CreateSlFile(@"Artist\Album\01. Track One.mp3", length: 180),
                    TestHelpers.CreateSlFile(@"Artist\Album\02. Track Two.mp3", length: 181),
                ]),
            };

            var client = new MockSoulseekClient(index);
            var config = TestHelpers.CreateDefaultSettings().Download;
            config.Search.NecessaryCond.StrictTitle = true;
            config.Search.PreferredCond.StrictTitle = true;
            var searcher = CreateSearcher(client, config);
            var job = new AlbumJob(new AlbumQuery { Artist = "Artist", Album = "Album" });

            await searcher.SearchAlbum(job, config.Search, CancellationToken.None);

            Assert.AreEqual(1, job.Results.Count, "StrictTitle should not require album names to appear in basenames for normal album searches.");
        }

        [TestMethod]
        public async Task SearchAlbum_StrictTitle_UsesSearchHintWhenPresent()
        {
            var index = new List<SearchResponse>
            {
                new("User1", 1, true, 100, 0,
                [
                    TestHelpers.CreateSlFile(@"Artist\Album\01. Blue Sky.mp3", length: 180),
                ]),
                new("User2", 1, true, 100, 0,
                [
                    TestHelpers.CreateSlFile(@"Artist\Album\01. Other Song.mp3", length: 180),
                ]),
            };

            var client = new MockSoulseekClient(index);
            var config = TestHelpers.CreateDefaultSettings().Download;
            config.Search.NecessaryCond.StrictTitle = true;
            config.Search.PreferredCond.StrictTitle = true;
            var searcher = CreateSearcher(client, config);
            var job = new AlbumJob(new AlbumQuery { Artist = "Artist", Album = "Album", SearchHint = "Blue Sky" });

            await searcher.SearchAlbum(job, config.Search, CancellationToken.None);

            Assert.AreEqual(1, job.Results.Count);
            Assert.AreEqual("User1", job.Results[0].Username);
        }

        [TestMethod]
        public async Task AlbumGroup_DiscographySearch_IdentifiesAllUniqueAlbums()
        {
            var index = CreateSophisticatedIndex();
            var client = new MockSoulseekClient(index);
            var config = TestHelpers.CreateDefaultSettings().Download;
            config.Search.MinGroupShares = 1;

            var registry = TestHelpers.CreatePeerFailureTracker();
            var searcher = new Searcher(client, registry, new DownloadEvents(), 10, 10);
            var job = new AlbumGroupsJob(new AlbumQuery { Artist = "ELO" });

            await searcher.SearchAlbumGroups(job, config.Search, CancellationToken.None);
            var results = job.Albums;

            // Expected groups:
            // 1. Time Standard (10 tracks, lengths 181..190 - shared by User1, User6)
            // 2. Time Deluxe (13 tracks, User2)
            // 3. Time Partial (5 tracks, User3)
            // 4. Discovery (9 tracks, User4)
            // 5. Time BadVersion (10 tracks, length 60 - User5)
            Assert.AreEqual(5, results.Count, "Should identify 5 distinct album/version groups.");
            
            var multiShare = results.FirstOrDefault(r => r.Results.Count == 2);
            Assert.IsNotNull(multiShare, "Standard Multi-Share version missing.");
            Assert.AreEqual(10, multiShare.Results[0].Files.Count(f => !f.IsNotAudio));
        }

        [TestMethod]
        public async Task AlbumGroup_HighEntropy_FiltersByShares()
        {
            var index = CreateSophisticatedIndex();
            var client = new MockSoulseekClient(index);
            var config = TestHelpers.CreateDefaultSettings().Download;
            config.Search.MinGroupShares = 2; // Only return if shared by 2+ peers

            var registry = TestHelpers.CreatePeerFailureTracker();
            var searcher = new Searcher(client, registry, new DownloadEvents(), 10, 10);
            var job = new AlbumGroupsJob(new AlbumQuery { Artist = "ELO" });

            await searcher.SearchAlbumGroups(job, config.Search, CancellationToken.None);
            var results = job.Albums;

            // Only the "Standard Time" version (shared by User1 and User6) meets the threshold.
            Assert.AreEqual(1, results.Count, "High entropy filter (minShares=2) failed.");
            Assert.AreEqual(2, results[0].Results.Count);
        }

        [TestMethod]
        public void AlbumGroups_AssignsItemNameFromFolderName()
        {
            var folders = new List<AlbumFolder>
            {
                AlbumFolder("User1", @"Music\Rock\ELO\Time",[180, 181, 182]),
            };

            var search = TestHelpers.CreateDefaultSettings().Download.Search;
            search.MinGroupShares = 1;
            var query = new AlbumQuery { Artist = "ELO", Album = "Time" };

            // Check full projector
            var fullProjected = SearchResultProjector.GroupAlbums(folders, query, search);
            Assert.AreEqual(1, fullProjected.Count);
            Assert.AreEqual("Time", fullProjected[0].ItemName, "Full projector should derive the item name from the representative folder path.");
            Assert.AreEqual("Time", fullProjected[0].Query.Album, "Full projector should use the representative folder name as the executable album query.");

            // Check incremental projector
            var incrementalProjector = new IncrementalAlbumGroupProjector(query, search);
            incrementalProjector.AddRange(folders);
            var incrementalProjected = incrementalProjector.Snapshot();
            Assert.AreEqual(1, incrementalProjected.Count);
            Assert.AreEqual("Time", incrementalProjected[0].ItemName, "Incremental projector should derive the item name from the representative folder path.");
            Assert.AreEqual("Time", incrementalProjected[0].Query.Album, "Incremental projector should use the same executable album query as the full projector.");
        }

        [TestMethod]
        public void IncrementalAlbumGroups_DistinguishesSeparatorBearingIdentityComponents()
        {
            AlbumFolder[] folders =
            [
                AlbumFolder("alpha", @"beta\Album", [180]),
                AlbumFolder(@"alpha\beta", "Album", [180]),
            ];
            var search = TestHelpers.CreateDefaultSettings().Download.Search;
            search.MinGroupShares = 2;
            var projector = new IncrementalAlbumGroupProjector(
                new AlbumQuery { Album = "Album" }, search);

            projector.AddRange(folders);

            Assert.AreEqual(2, projector.Count);
            Assert.AreEqual(2, projector.Snapshot().Single().Results.Count);
        }

        [TestMethod]
        public void AlbumGroups_UsesSearchMetadataWithoutMaterializingFiles()
        {
            List<AlbumFile> ThrowIfMaterialized() => throw new AssertFailedException("AlbumGroups should not force AlbumFolder.Files when search metadata is available.");

            var folders = new List<AlbumFolder>
            {
                new(
                    "User1",
                    @"ELO\Time",
                    ThrowIfMaterialized,
                    searchAudioFileCount: 1,
                    searchSortedAudioLengths: [209],
                    searchRepresentativeAudioFilename: @"ELO\Time\02. Twilight.mp3"),
                new(
                    "User2",
                    @"Shared\ELO\Time",
                    ThrowIfMaterialized,
                    searchAudioFileCount: 1,
                    searchSortedAudioLengths: [210],
                    searchRepresentativeAudioFilename: @"Shared\ELO\Time\02. Twilight.mp3"),
            };
            var search = TestHelpers.CreateDefaultSettings().Download.Search;
            search.MinGroupShares = 2;
            search.GroupLengthTol = 2;

            var results = SearchResultProjector.GroupAlbums(
                folders,
                new AlbumQuery { Artist = "ELO", Album = "Time" },
                search);

            Assert.AreEqual(1, results.Count);
            Assert.AreEqual(2, results[0].Results.Count);
        }

        [TestMethod]
        public void IncrementalTrackGroups_MatchesFullTrackGroups_WhenFedInChunks()
        {
            var rawResults = new List<(SearchResponse Response, Soulseek.File File)>();
            for (int user = 0; user < 6; user++)
            {
                var file = TestHelpers.CreateSlFile($@"Music\User{user}\ELO - Blue Sky.mp3", length: user < 4 ? 180 : 260);
                var response = new SearchResponse($"User{user}", 1, user % 2 == 0, 1000 + user, user, [file]);
                rawResults.Add((response, file));
            }

            var query = new SongQuery { Artist = "ELO", Title = "Blue Sky" };
            var search = TestHelpers.CreateDefaultSettings().Download.Search;
            search.MinGroupShares = 1;
            var counts = new ConcurrentDictionary<string, int>();
            var expected = SearchResultProjector.GroupTracks(rawResults, query, search, counts);
            var incremental = new IncrementalTrackGroupProjector(query, search, counts);

            foreach (var chunk in rawResults.Chunk(2))
                incremental.AddRange(chunk);

            var actual = incremental.Snapshot();

            CollectionAssert.AreEqual(
                expected.Select(x => $"{x.Query.Artist}|{x.Query.Title}|{x.Query.Length}|{x.Candidates!.Count}").ToList(),
                actual.Select(x => $"{x.Query.Artist}|{x.Query.Title}|{x.Query.Length}|{x.Candidates!.Count}").ToList());
            CollectionAssert.AreEqual(
                expected.SelectMany(x => x.Candidates!.Select(c => c.Username + "\\" + c.Filename)).ToList(),
                actual.SelectMany(x => x.Candidates!.Select(c => c.Username + "\\" + c.Filename)).ToList());
        }

        [TestMethod]
        [DataRow(false)]
        [DataRow(true)]
        public void IncrementalTrackGroups_IgnoredPeersDoNotAbortOtherOptions(bool readView)
        {
            var settings = TestHelpers.CreateDefaultSettings().Download.Search;
            settings.MinGroupShares = 2;
            settings.GroupLengthTol = -1;
            var counts = new ConcurrentDictionary<string, int>();
            counts["ignored-first"] = counts["ignored-second"] = counts["ignored-late"] = settings.IgnoreOn;
            var projector = new IncrementalTrackGroupProjector(
                new SongQuery { Artist = "ELO", Title = "Blue Sky" }, settings, counts);
            SearchProjectionInput Input(long sequence, string user, int? length) => new(
                sequence, 1, user, 1, @"Music\ELO - Blue Sky.mp3", 1000,
                320, null, null, length, ".mp3", 1000, true, DateTimeOffset.UnixEpoch);
            void Add(params SearchProjectionInput[] inputs)
            {
                if (readView) projector.AddRangeForSearchView(inputs);
                else projector.AddRange(inputs);
            }
            Add(Input(1, "ignored-first", null), Input(2, "ignored-second", null));
            Assert.AreEqual(0, projector.SnapshotForSearchView().Count);
            Assert.AreEqual(0, projector.Snapshot().Count);

            Add(Input(3, "good", 180));
            Add(Input(4, "ignored-late", 181));
            var group = projector.SnapshotForSearchView().Single();
            Assert.AreEqual(4, group.ShareCount, "Discovery sharers survive workflow-local downranking.");
            Assert.AreEqual(1L, group.SelectableOptionCount);
            Assert.AreEqual("good", group.Representative.Input.Username);
            Assert.AreEqual("good", group.NewOptions.Single().Input.Username);
            Assert.AreEqual(180, group.Query.Length, "Retain the first known length after unknown metadata.");
            var execution = projector.Snapshot().Single();
            Assert.AreEqual("good", execution.Candidates!.Single().Username);
            Assert.AreEqual(180, execution.Query.Length);
        }

        [TestMethod]
        [DataRow(false, "Rare")]
        [DataRow(true, "Rare")]
        [DataRow(true, "LATE")]
        public void IncrementalTrackGroups_LateTextMatchKeepsAdmissionTimePeerPenalties(bool readView, string filter)
        {
            var settings = new SearchSettings
            {
                NecessaryCond = new(), PreferredCond = new(), MinGroupShares = 2,
                DownrankOn = 1, IgnoreOn = 2,
            };
            var counts = new ConcurrentDictionary<string, int>();
            counts["ignored"] = 2;
            counts["late"] = 1;
            var projector = new IncrementalTrackGroupProjector(
                new SongQuery { Artist = "ELO", Title = "Track" }, settings, counts, filterText: filter);
            SearchProjectionInput Input(long sequence, string user, string folder, int speed) => new(
                sequence, 1, user, 1, folder + @"\ELO - Track.flac", 1000,
                320, null, null, 180, ".flac", speed, true, DateTimeOffset.UnixEpoch);
            void Add(SearchProjectionInput input)
            {
                if (readView) projector.AddRangeForSearchView([input]);
                else projector.AddRange([input]);
            }
            Add(Input(1, "early", "Common", 1000));
            Add(Input(2, "ignored", "Rare", 9000));
            Assert.AreEqual(0, projector.SnapshotForSearchView().Count,
                "An ignored peer's filename must not reveal the group.");

            counts["early"] = 2;
            counts["ignored"] = 0;
            Add(Input(3, "late", "Rare", 9000));
            var group = projector.SnapshotForSearchView().Single();
            Assert.AreEqual(3, group.ShareCount);
            Assert.AreEqual(2L, group.SelectableOptionCount);
            CollectionAssert.AreEqual(new[] { "early", "late" },
                group.NewOptions.Select(option => option.Input.Username).ToArray(),
                "Deferring ranking must preserve admission-time inclusion and downranking.");
            Assert.AreEqual("early", group.Representative.Input.Username);
            CollectionAssert.AreEqual(new[] { "early", "late" },
                projector.Snapshot().Single().Candidates!.Select(file => file.Username).ToArray());
        }

        [TestMethod]
        [DataRow(false)]
        [DataRow(true)]
        public void IncrementalTrackGroups_RelaxationChangesVisibilityWithoutChangingTheGroup(bool initiallyRelaxed)
        {
            var settings = new SearchSettings
            {
                NecessaryCond = new(), PreferredCond = new(), MinGroupShares = 1, Relax = initiallyRelaxed,
            };
            var projector = new IncrementalTrackGroupProjector(
                new SongQuery { Artist = "Expected", Title = "Song" }, settings);
            projector.AddRange([new SearchProjectionInput(1, 1, "Peer", 1,
                @"Music\Other - Song.mp3", 1000, 320, null, null, 180, ".mp3",
                1000, true, DateTimeOffset.UnixEpoch)]);
            Assert.AreEqual(initiallyRelaxed ? 1 : 0, projector.Snapshot().Count);
            foreach (bool relaxed in new[] { false, true, false })
            {
                settings.Relax = relaxed;
                Assert.AreEqual(relaxed ? 1 : 0, projector.Snapshot().Count);
                Assert.AreEqual(relaxed ? 1 : 0, projector.SnapshotForSearchView().Count);
            }
        }

        [TestMethod]
        public void IncrementalTrackGroups_DistinguishesSeparatorBearingIdentityComponents()
        {
            var firstFile = TestHelpers.CreateSlFile(@"beta\Artist - Track.mp3", length: 180);
            var secondFile = TestHelpers.CreateSlFile("Artist - Track.mp3", length: 180);
            var first = new SearchResponse("alpha", 1, true, 1000, 0, [firstFile]);
            var second = new SearchResponse(@"alpha\beta", 1, true, 1000, 0, [secondFile]);
            var search = TestHelpers.CreateDefaultSettings().Download.Search;
            search.MinGroupShares = 1;
            var incremental = new IncrementalTrackGroupProjector(
                new SongQuery { Artist = "Artist", Title = "Track" }, search);

            incremental.AddRange([(first, firstFile), (second, secondFile)]);

            Assert.AreEqual(2, incremental.Count);
        }

        [TestMethod]
        public void IncrementalTrackGroups_AppliesNecessaryFiltersLikeFullTrackGroups()
        {
            var flac = TestHelpers.CreateSlFile(@"Music\ELO - Blue Sky.flac", length: 180);
            var mp3 = TestHelpers.CreateSlFile(@"Music\ELO - Blue Sky.mp3", length: 180);
            var banned = TestHelpers.CreateSlFile(@"Music\ELO - Blue Sky.wav", length: 180);
            var flacResponse = new SearchResponse("AllowedFlac", 1, true, 1000, 0, [flac]);
            var mp3Response = new SearchResponse("AllowedMp3", 1, true, 1000, 0, [mp3]);
            var bannedResponse = new SearchResponse("BannedUser", 1, true, 1000, 0, [banned]);
            var rawResults = new List<(SearchResponse Response, Soulseek.File File)>
            {
                (flacResponse, flac),
                (mp3Response, mp3),
                (bannedResponse, banned),
            };

            var query = new SongQuery { Artist = "ELO", Title = "Blue Sky" };
            var search = TestHelpers.CreateDefaultSettings().Download.Search;
            search.MinGroupShares = 1;
            search.NecessaryCond.Formats = ["flac"];
            search.NecessaryCond.BannedUsers = ["BannedUser"];
            var counts = new ConcurrentDictionary<string, int>();

            var expected = SearchResultProjector.GroupTracks(rawResults, query, search, counts);
            var incremental = new IncrementalTrackGroupProjector(query, search, counts);
            incremental.AddRange(rawResults);
            var actual = incremental.Snapshot();

            CollectionAssert.AreEqual(
                expected.SelectMany(x => x.Candidates!.Select(c => c.Username + "\\" + c.Filename)).ToList(),
                actual.SelectMany(x => x.Candidates!.Select(c => c.Username + "\\" + c.Filename)).ToList());
            CollectionAssert.AreEqual(
                new[] { @"AllowedFlac\Music\ELO - Blue Sky.flac" },
                actual.SelectMany(x => x.Candidates!.Select(c => c.Username + "\\" + c.Filename)).ToArray());
        }

        [TestMethod]
        public void TrackGroups_DoesNotSortBucketByStrictArtist()
        {
            var artistMatch = TestHelpers.CreateSlFile(@"Music\Right Artist\Track.mp3", length: 200);
            var titleOnly = TestHelpers.CreateSlFile(@"Music\Other Artist\Track.mp3", length: 200);
            var artistResponse = new SearchResponse("artist-match", 1, true, 100 * 1024, 0, [artistMatch]);
            var titleOnlyResponse = new SearchResponse("title-only", 1, true, 800 * 1024, 0, [titleOnly]);

            var search = TestHelpers.CreateDefaultSettings().Download.Search;
            search.MinGroupShares = 1;
            search.PreferredCond.StrictArtist = true;
            var counts = new ConcurrentDictionary<string, int>();
            var query = new SongQuery { Artist = "Right Artist", Title = "Track" };

            var group = SearchResultProjector.GroupTracks(
                [(artistResponse, artistMatch), (titleOnlyResponse, titleOnly)],
                query,
                search,
                counts);

            Assert.AreEqual(1, group.Count);
            Assert.AreEqual("title-only", group[0].Candidates![0].Username);
        }

        [TestMethod]
        public void IncrementalAlbumGroups_MatchesFullGroup_WhenFedInChunks()
        {
            var folders = new List<AlbumFolder>
            {
                AlbumFolder("User1", @"ELO\Time", [180, 181, 182]),
                AlbumFolder("User2", @"Shared\ELO\Time", [180, 181, 182]),
                AlbumFolder("User3", @"ELO\Time Deluxe", [180, 181, 182, 183]),
                AlbumFolder("User4", @"ELO\Discovery", [240, 241, 242]),
            };
            var query = new AlbumQuery { Artist = "ELO", Album = "Time" };
            var search = TestHelpers.CreateDefaultSettings().Download.Search;
            search.MinGroupShares = 1;
            var expected = SearchResultProjector.GroupAlbums(folders, query, search);
            var incremental = new IncrementalAlbumGroupProjector(query, search);

            foreach (var chunk in folders.Chunk(2))
                incremental.AddRange(chunk);

            var actual = incremental.Snapshot();

            CollectionAssert.AreEqual(
                expected.Select(x => x.Results.Count).ToList(),
                actual.Select(x => x.Results.Count).ToList());
            CollectionAssert.AreEqual(
                expected.Select(x => $"{x.ItemName}|{x.Query.Album}").ToList(),
                actual.Select(x => $"{x.ItemName}|{x.Query.Album}").ToList());
            CollectionAssert.AreEqual(
                expected.SelectMany(x => x.Results.Select(r => r.Username + "\\" + r.FolderPath)).ToList(),
                actual.SelectMany(x => x.Results.Select(r => r.Username + "\\" + r.FolderPath)).ToList());
        }

        [TestMethod]
        public void IncrementalAlbumGroups_SortsEachBucketByAlbumSort()
        {
            var query = new AlbumQuery { Artist = "ELO", Album = "Time" };
            var search = TestHelpers.CreateDefaultSettings().Download.Search;
            search.MinGroupShares = 1;
            search.PreferredCond.Formats = ["flac"];
            var folderProjector = new IncrementalAlbumFolderProjector(query, search);
            var groupProjector = new IncrementalAlbumGroupProjector(query, search);

            var responses = new[]
            {
                AlbumSearchResponse("OpusTimeUser", false, 1000, @"Music\ELO\Time [OPUS]", ".opus", [209, 200]),
                AlbumSearchResponse("OpusLiveUser", false, 1000, @"Music\ELO\Time Live [OPUS]", ".opus", [300, 301]),
                AlbumSearchResponse("FlacTimeUser", true, 5000, @"Music\ELO\Time [FLAC]", ".flac", [209, 200]),
                AlbumSearchResponse("FlacLiveUser", true, 5000, @"Music\ELO\Time Live [FLAC]", ".flac", [300, 301]),
            };

            foreach (var response in responses)
            {
                var changes = folderProjector.AddRangeAndGetChanges(
                    response.Files.Select(file => (response, file)));
                groupProjector.ApplyChanges(changes);
            }

            var albumFolders = folderProjector.Snapshot();
            var groupBuckets = groupProjector.Snapshot();

            AssertAlbumSortRanksLaterFlacAheadOfEarlierOpus(albumFolders);
            Assert.AreEqual(2, groupBuckets.Count);
            foreach (var bucket in groupBuckets)
                Assert.AreEqual(2, bucket.Results.Count);
            AssertBucketsSortedByAlbumSort(groupBuckets, albumFolders);

            static SearchResponse AlbumSearchResponse(
                string username,
                bool hasFreeUploadSlot,
                int uploadSpeedKibPerSecond,
                string folderPath,
                string extension,
                int[] lengths)
            {
                var files = lengths
                    .Select((length, index) => TestHelpers.CreateSlFile(
                        $@"{folderPath}\{index + 1:D2}. Track {index + 1}{extension}",
                        extension: extension,
                        bitrate: extension == ".flac" ? 900 : 192,
                        length: length,
                        sampleRate: 44100))
                    .ToList();
                return new SearchResponse(username, 1, hasFreeUploadSlot, uploadSpeedKibPerSecond * 1024, 0, files);
            }

            static void AssertAlbumSortRanksLaterFlacAheadOfEarlierOpus(IReadOnlyList<AlbumFolder> albumSortedFolders)
            {
                var albumSortOrder = albumSortedFolders
                    .Select((folder, index) => new { Key = FolderKey(folder), Index = index })
                    .ToDictionary(x => x.Key, x => x.Index, StringComparer.Ordinal);

                Assert.IsTrue(
                    albumSortOrder[@"FlacTimeUser\Music\ELO\Time [FLAC]"] < albumSortOrder[@"OpusTimeUser\Music\ELO\Time [OPUS]"],
                    "Test setup should rank later-arriving FLAC Time ahead of earlier-arriving OPUS Time.");
                Assert.IsTrue(
                    albumSortOrder[@"FlacLiveUser\Music\ELO\Time Live [FLAC]"] < albumSortOrder[@"OpusLiveUser\Music\ELO\Time Live [OPUS]"],
                    "Test setup should rank later-arriving FLAC Live ahead of earlier-arriving OPUS Live.");
            }

            static void AssertBucketsSortedByAlbumSort(
                IEnumerable<AlbumJob> buckets,
                IReadOnlyList<AlbumFolder> albumSortedFolders)
            {
                var albumSortOrder = albumSortedFolders
                    .Select((folder, index) => new { Key = FolderKey(folder), Index = index })
                    .ToDictionary(x => x.Key, x => x.Index, StringComparer.Ordinal);

                foreach (var bucket in buckets)
                {
                    var actual = bucket.Results.Select(FolderKey).ToList();
                    var expected = bucket.Results
                        .OrderBy(folder => albumSortOrder[FolderKey(folder)])
                        .Select(FolderKey)
                        .ToList();

                    CollectionAssert.AreEqual(
                        expected,
                        actual,
                        $"Album group '{bucket.ItemName}' should be sorted by the normal album-folder ranking.");
                }
            }

            static string FolderKey(AlbumFolder folder)
                => folder.Username + '\\' + folder.FolderPath;
        }

        [TestMethod]
        public void IncrementalAlbumGroups_AncillaryUpdateTouchesOnlyItsExistingGroup()
        {
            var query = new AlbumQuery { Artist = "ELO", Album = "Time" };
            var search = TestHelpers.CreateDefaultSettings().Download.Search;
            search.MinGroupShares = 1;
            var folders = new IncrementalAlbumFolderProjector(
                query, search,
                ignoreStringSortConditions: true,
                sortMode: FolderSortMode.DeterministicUnranked);
            var group = new IncrementalAlbumGroupProjector(query, search);
            Soulseek.File first = TestHelpers.CreateSlFile(
                @"ELO\Time A\01. Twilight.flac", length: 209);
            Soulseek.File second = TestHelpers.CreateSlFile(
                @"ELO\Time B\01. Prologue.flac", length: 300);
            var firstResponse = new SearchResponse("a-peer", 1, true, 1000, 0, [first]);
            var secondResponse = new SearchResponse("b-peer", 1, true, 1000, 0, [second]);
            group.ApplyChangesForSearchView(folders.AddRangeAndGetChanges(
                [(firstResponse, first), (secondResponse, second)]));
            Assert.AreEqual(2, group.SnapshotForSearchView().Count);

            Soulseek.File artwork = TestHelpers.CreateSlFile(@"ELO\Time A\cover.jpg");
            var artworkResponse = new SearchResponse("a-peer", 1, true, 1000, 0, [artwork]);
            AlbumFolderProjectionChanges change = folders.AddRangeAndGetChanges(
                [(artworkResponse, artwork)]);
            Assert.AreEqual(1, change.Updated.Count);
            AlbumGroupsSearchViewChanges affected = group.ApplyChangesForSearchView(change);

            CollectionAssert.AreEqual(new[] { 0 }, affected.AffectedGroupIndexes.ToArray());
            IReadOnlyList<SearchViewProjectedAlbumGroup> groups =
                group.SnapshotForSearchView();
            Assert.AreEqual(2, groups.Count);
            Assert.AreEqual(2, groups[0].Representative.Files.Count);
            Assert.AreEqual(1, groups[1].Representative.Files.Count);

            var rebuilt = new IncrementalAlbumGroupProjector(query, search);
            rebuilt.Reset(change.Folders);
            CollectionAssert.AreEqual(
                rebuilt.SnapshotForSearchView().Select(group =>
                    (group.Index, group.StableIdentity, group.ShareCount,
                        group.Representative.Files.Count)).ToArray(),
                groups.Select(group =>
                    (group.Index, group.StableIdentity, group.ShareCount,
                        group.Representative.Files.Count)).ToArray());
        }

        [TestMethod]
        public void AlbumGroups_RealProjection_RanksBucketByFormatButNotStrictAlbum()
        {
            var query = new AlbumQuery { Artist = "ELO", Album = "Time" };
            var search = TestHelpers.CreateDefaultSettings().Download.Search;
            search.MinGroupShares = 1;
            search.PreferredCond.Formats = ["flac"];
            search.PreferredCond.StrictAlbum = true;
            var job = new SearchJob(query);

            var opusStrictAlbum = AlbumSearchResponse("AOpusTimeUser", false, 1000, @"Music\ELO\Time [OPUS]", ".opus", [209, 200]);
            var flacOtherAlbum = AlbumSearchResponse("ZFlacOtherUser", true, 5000, @"Music\ELO\Other [FLAC]", ".flac", [209, 200]);

            job.Session.AddResponse(opusStrictAlbum);
            job.Session.AddResponse(flacOtherAlbum);

            var buckets = job.GetAlbumGroups(search).Items;

            Assert.AreEqual(1, buckets.Count);
            Assert.AreEqual("ZFlacOtherUser", buckets[0].Results[0].Username,
                "The real album-groups projection should honor non-string preferences within a bucket while ignoring strict string ranking.");

            static SearchResponse AlbumSearchResponse(
                string username,
                bool hasFreeUploadSlot,
                int uploadSpeedKibPerSecond,
                string folderPath,
                string extension,
                int[] lengths)
            {
                var files = lengths
                    .Select((length, index) => TestHelpers.CreateSlFile(
                        $@"{folderPath}\{index + 1:D2}. Track {index + 1}{extension}",
                        extension: extension,
                        bitrate: extension == ".flac" ? 900 : 192,
                        length: length,
                        sampleRate: 44100))
                    .ToList();
                return new SearchResponse(username, 1, hasFreeUploadSlot, uploadSpeedKibPerSecond * 1024, 0, files);
            }
        }

        [TestMethod]
        public void IncrementalAlbumGroups_DoesNotMergeSingleTrackAlbumsByLengthOnly()
        {
            var folders = new List<AlbumFolder>
            {
                AlbumFolder("User1", @"ELO\Blue Sky", [180], representativeFilename: @"ELO\Blue Sky\01. ELO - Blue Sky.mp3"),
                AlbumFolder("User2", @"ELO\Telephone Line", [180], representativeFilename: @"ELO\Telephone Line\01. ELO - Telephone Line.mp3"),
            };
            var query = new AlbumQuery { Artist = "ELO" };
            var search = TestHelpers.CreateDefaultSettings().Download.Search;
            search.MinGroupShares = 1;
            var incremental = new IncrementalAlbumGroupProjector(query, search);

            incremental.AddRange(folders);
            var actual = incremental.Snapshot();

            Assert.AreEqual(2, actual.Count);
        }

        [TestMethod]
        public void IncrementalAlbumGroups_AppliesFolderUpdatesConservatively()
        {
            var track1 = TestHelpers.CreateSlFile(@"ELO\Time\01. Twilight.flac", length: 209);
            var track2 = TestHelpers.CreateSlFile(@"ELO\Time\02. Yours Truly.flac", length: 200);
            var response = new SearchResponse("User1", 1, true, 1000, 0, [track1, track2]);
            var query = new AlbumQuery { Artist = "ELO", Album = "Time" };
            var search = TestHelpers.CreateDefaultSettings().Download.Search;
            search.MinGroupShares = 1;
            var folderProjector = new IncrementalAlbumFolderProjector(query, search);
            var groupProjector = new IncrementalAlbumGroupProjector(query, search);

            groupProjector.ApplyChanges(folderProjector.AddRangeAndGetChanges([(response, track1)]));
            var changes = folderProjector.AddRangeAndGetChanges([(response, track2)]);
            groupProjector.ApplyChanges(changes);

            var expected = SearchResultProjector.GroupAlbums(changes.Folders, query, search);
            var actual = groupProjector.Snapshot();

            Assert.AreEqual(expected.Count, actual.Count);
            Assert.AreEqual(2, actual[0].Results[0].SearchAudioFileCount);
        }

        private static AlbumFolder AlbumFolder(
            string username,
            string folderPath,
            int[] lengths,
            string? representativeFilename = null)
            => new(
                username,
                folderPath,
                () => throw new AssertFailedException("Test group should not materialize album files."),
                searchAudioFileCount: lengths.Length,
                searchSortedAudioLengths: lengths,
                searchRepresentativeAudioFilename: representativeFilename ?? $@"{folderPath}\01. Track.mp3");

        [TestMethod]
        public async Task SongGroup_Comprehensive_GroupsEquivalentTracks()
        {
            var index = new List<SearchResponse>();
            
            // Standard version (User1 and User2 share lengths 180-181)
            index.Add(new SearchResponse("User1", 1, true, 100, 0, new List<Soulseek.File> {
                TestHelpers.CreateSlFile(@"ELO\Time\Blue Sky.mp3", length: 180)
            }));
            index.Add(new SearchResponse("User2", 1, true, 100, 0, new List<Soulseek.File> {
                TestHelpers.CreateSlFile(@"ELO - Blue Sky.mp3", length: 181)
            }));
            
            // Group 2: Live/Odd Version (User3 - diff length)
            index.Add(new SearchResponse("User3", 1, true, 100, 0, new List<Soulseek.File> {
                TestHelpers.CreateSlFile(@"ELO - Blue Sky (Live).mp3", length: 300)
            }));

            var client = new MockSoulseekClient(index);
            var config = TestHelpers.CreateDefaultSettings().Download;
            config.Search.MinGroupShares = 1;

            var registry = TestHelpers.CreatePeerFailureTracker();
            var searcher = new Searcher(client, registry, new DownloadEvents(), 10, 10);
            var job = new SongGroupsJob(new SongQuery { Artist = "ELO", Title = "Blue Sky" });

            await searcher.SearchSongGroups(job, config.Search, CancellationToken.None);

            // Verified groups: 
            // 1. "Blue Sky" group (User1, User2)
            // 2. "Live Blue Sky" group (User3)
            var songs = job.Songs!;
            Assert.AreEqual(2, songs.Count);
            var shared = songs.FirstOrDefault(s => s.Candidates!.Count == 2);
            Assert.IsNotNull(shared, "Failed to group shared track version across users.");
        }
        [TestMethod]
        public async Task SongGroup_NameVariations_GroupedByInference()
        {
            var index = new List<SearchResponse>();
            
            // Three variations of the same track name
            index.Add(new SearchResponse("User1", 1, true, 100, 0, new List<Soulseek.File> {
                TestHelpers.CreateSlFile(@"ELO - Blue Sky.mp3", length: 180)
            }));
            index.Add(new SearchResponse("User2", 1, true, 100, 0, new List<Soulseek.File> {
                TestHelpers.CreateSlFile(@"01. ELO - Blue Sky.mp3", length: 180) // With track number
            }));
            index.Add(new SearchResponse("User3", 1, true, 100, 0, new List<Soulseek.File> {
                TestHelpers.CreateSlFile(@"ELO - Blue Sky  .mp3", length: 180) // With extra whitespace
            }));

            var client = CreateMockClient(index);
            var config = TestHelpers.CreateDefaultSettings().Download;
            config.Search.MinGroupShares = 1;

            var registry = TestHelpers.CreatePeerFailureTracker();
            var searcher = new Searcher(client, registry, new DownloadEvents(), 10, 10);
            var job = new SongGroupsJob(new SongQuery { Artist = "ELO", Title = "Blue Sky" });

            await searcher.SearchSongGroups(job, config.Search, CancellationToken.None);

            // Should all three group into one job after inference handles the name variations.
            var songs = job.Songs!;
            Assert.AreEqual(1, songs.Count, "Should group all name variations into a single SongJob.");
            Assert.AreEqual(3, songs.Single().Candidates!.Count);
        }
        [TestMethod]
        public async Task SearchGroup_ResultsSortedByPopularity()
        {
            var index = new List<SearchResponse>();
            
            // 3 peers have Version A (Low Bitrate)
            for (int i = 1; i <= 3; i++)
                index.Add(new SearchResponse($"User{i}", 1, true, 100, 0, new List<Soulseek.File> {
                    TestHelpers.CreateSlFile(@"ELO - Blue Sky.mp3", length: 180, bitrate: 128)
                }));
            // 2 peers have Version B (High Bitrate)
            for (int i = 4; i <= 5; i++)
                index.Add(new SearchResponse($"User{i}", 1, true, 100, 0, new List<Soulseek.File> {
                    TestHelpers.CreateSlFile(@"ELO - Blue Sky.mp3", length: 300, bitrate: 320)
                }));

            var client = CreateMockClient(index);
            var config = TestHelpers.CreateDefaultSettings().Download;
            config.Search.MinGroupShares = 1;

            var registry = TestHelpers.CreatePeerFailureTracker();
            var searcher = new Searcher(client, registry, new DownloadEvents(), 10, 10);
            var job = new SongGroupsJob(new SongQuery { Artist = "ELO", Title = "Blue Sky" });

            await searcher.SearchSongGroups(job, config.Search, CancellationToken.None);

            // Version A has more shares (3) so it should be first, even though bitrate is lower.
            var songs = job.Songs!;
            Assert.AreEqual(2, songs.Count);
            Assert.AreEqual(3, songs.ElementAt(0).Candidates!.Count);
            Assert.AreEqual(2, songs.ElementAt(1).Candidates!.Count);
        }

        [TestMethod]
        public async Task AlbumGroup_ResultsSortedByPopularity()
        {
            var index = new List<SearchResponse>();
            
            // 2 peers have album
            for (int i = 1; i <= 2; i++) {
                var files = new List<Soulseek.File>();
                for (int j = 1; j <= 5; j++) files.Add(TestHelpers.CreateSlFile($@"ELO\Time\Track {j}.mp3", length: 200));
                index.Add(new SearchResponse($"User{i}", 1, true, 100, 0, files));
            }
            // 1 peer has different version
            var files3 = new List<Soulseek.File>();
            for (int j = 1; j <= 5; j++) files3.Add(TestHelpers.CreateSlFile($@"ELO\Time (Alt)\Track {j}.mp3", length: 300));
            index.Add(new SearchResponse("User3", 1, true, 100, 0, files3));

            var client = CreateMockClient(index);
            var config = TestHelpers.CreateDefaultSettings().Download;
            config.Search.MinGroupShares = 1;

            var registry = TestHelpers.CreatePeerFailureTracker();
            var searcher = new Searcher(client, registry, new DownloadEvents(), 10, 10);
            var job = new AlbumGroupsJob(new AlbumQuery { Artist = "ELO" });

            await searcher.SearchAlbumGroups(job, config.Search, CancellationToken.None);
            var results = job.Albums;

            // First result should be the one with 2 shares.
            Assert.AreEqual(2, results.Count);
            Assert.AreEqual(2, results[0].Results.Count);
            Assert.AreEqual(1, results[1].Results.Count);
        }

        [TestMethod]
        public async Task AlbumGroup_SingleTrackAlbumsWithDifferentTitles_DoNotMergeByLengthOnly()
        {
            var index = new List<SearchResponse>
            {
                new("User1", 1, true, 100, 0,
                [
                    TestHelpers.CreateSlFile(@"ELO\Blue Sky\01. ELO - Blue Sky.mp3", length: 180),
                ]),
                new("User2", 1, true, 100, 0,
                [
                    TestHelpers.CreateSlFile(@"ELO\Telephone Line\01. ELO - Telephone Line.mp3", length: 180),
                ]),
            };

            var client = CreateMockClient(index);
            var config = TestHelpers.CreateDefaultSettings().Download;
            config.Search.MinGroupShares = 1;

            var registry = TestHelpers.CreatePeerFailureTracker();
            var searcher = new Searcher(client, registry, new DownloadEvents(), 10, 10);
            var job = new AlbumGroupsJob(new AlbumQuery { Artist = "ELO" });

            await searcher.SearchAlbumGroups(job, config.Search, CancellationToken.None);
            var results = job.Albums;

            Assert.AreEqual(2, results.Count, "Single-track album versions should not merge just because lengths match.");
            Assert.IsTrue(results.Any(r => r.Results[0].Files.Any(f => f.Query.Title.Contains("Blue Sky"))));
            Assert.IsTrue(results.Any(r => r.Results[0].Files.Any(f => f.Query.Title.Contains("Telephone Line"))));
        }

        [TestMethod]
        public async Task SearchSong_WhenRateLimitExhausted_RaisesSearchRateLimitedEvent()
        {
            var client = CreateMockClient([]);
            var settings = TestHelpers.CreateDefaultSettings().Download;
            var events = new DownloadEvents();
            var searchEvents = new SearchEvents();
            var registry = TestHelpers.CreatePeerFailureTracker();

            // 1 search per 10 seconds — second search will block immediately
            var searcher = new Searcher(client, registry, events, searchesPerTime: 1, searchRenewTime: 10, searchEvents: searchEvents);

            var song1 = new SongJob(new SongQuery { Artist = "A", Title = "B" });
            await searcher.SearchSong(song1, settings.Search, CancellationToken.None);

            bool fired = false;
            searchEvents.SearchRateLimited += _ => fired = true;

            var song2 = new SongJob(new SongQuery { Artist = "C", Title = "D" });
            using var cts = new CancellationTokenSource();
            var task2 = searcher.SearchSong(song2, settings.Search, cts.Token);

            // onWaiting fires synchronously before WaitAsync yields, so fired is already true
            Assert.IsTrue(fired, "SearchRateLimited should fire when the rate semaphore is exhausted.");
            Assert.AreEqual(JobActivityPhase.SearchRateLimited, song2.ActivityPhase);
            Assert.IsTrue(song2.ActivityUntilUtc.HasValue);

            cts.Cancel();
            await Assert.ThrowsExactlyAsync<OperationCanceledException>(async () => await task2);
        }

        private static void AssertPhaseOrder(IReadOnlyList<JobActivityPhase> phases, params JobActivityPhase[] expected)
        {
            var nextSearchIndex = 0;
            foreach (var phase in phases)
            {
                if (nextSearchIndex < expected.Length && phase == expected[nextSearchIndex])
                    nextSearchIndex++;
            }

            Assert.AreEqual(
                expected.Length,
                nextSearchIndex,
                $"Expected phases in order: {string.Join(", ", expected)}. Actual: {string.Join(", ", phases)}");
        }
    }
}
