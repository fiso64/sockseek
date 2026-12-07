using Sockseek.Api;
using Soulseek;
using System.Collections.Concurrent;
using File = Soulseek.File;

namespace Tests.ResultSorterTests
{
    [TestClass]
    public class SortKeyTests
    {
        private static ResultSorter.SortKey Key(
            bool peerBelowFailureThreshold = false,
            bool necessaryConditionsMet = false,
            bool notDownrankedUser = false,
            bool preferredUser = false,
            bool hasValidLength = false,
            bool strictTitleMatch = false,
            bool fuzzyTitleMatch = false,
            bool strictAlbumMatch = false,
            bool fuzzyAlbumMatch = false,
            bool strictArtistMatch = false,
            bool fuzzyArtistMatch = false,
            bool noUnrequestedVersionTag = false,
            bool lengthToleranceMatch = false,
            bool formatMatch = false,
            bool bitrateMatch = false,
            bool sampleRateMatch = false,
            bool bitDepthMatch = false,
            bool fileSatisfies = false,
            bool hasFreeUploadSlot = false,
            int uploadSpeedFast = 0,
            bool nonAlbumModeStrictString = false,
            bool albumModeStrictString = false,
            bool strictArtistString = false,
            int uploadSpeedMedium = 0,
            int bitRate = 0,
            int randomTiebreaker = 0)
            => new(
                peerBelowFailureThreshold,
                necessaryConditionsMet,
                notDownrankedUser,
                preferredUser,
                hasValidLength,
                strictTitleMatch,
                fuzzyTitleMatch,
                strictAlbumMatch,
                fuzzyAlbumMatch,
                strictArtistMatch,
                fuzzyArtistMatch,
                noUnrequestedVersionTag,
                lengthToleranceMatch,
                formatMatch,
                bitrateMatch,
                sampleRateMatch,
                bitDepthMatch,
                true, // These sort-key tests do not configure locked preferences.
                fileSatisfies,
                hasFreeUploadSlot,
                uploadSpeedFast,
                nonAlbumModeStrictString,
                albumModeStrictString,
                strictArtistString,
                uploadSpeedMedium,
                bitRate,
                randomTiebreaker,
                new SearchConditionFacts(necessaryConditionsMet ? ResultRejection.None : ResultRejection.Format, fileSatisfies));

        [TestMethod]
        public void CompareTo_NecessaryConditions_TrumpLowerCriteria()
        {
            var better = Key(necessaryConditionsMet: true);
            var worse = Key(
                hasFreeUploadSlot: true,
                uploadSpeedFast: 100,
                bitrateMatch: true,
                formatMatch: true);

            Assert.IsTrue(better.CompareTo(worse) > 0);
        }

        [TestMethod]
        public void CompareTo_PeerBelowFailureThreshold_IsHighestPriority()
        {
            var better = Key(peerBelowFailureThreshold: true);
            var worse = Key(necessaryConditionsMet: true, hasFreeUploadSlot: true);

            Assert.IsTrue(better.CompareTo(worse) > 0);
        }

        [TestMethod]
        public void CompareTo_FreeSlot_BeatsNoFreeSlot()
        {
            var withSlot = Key(hasFreeUploadSlot: true);
            var noSlot = Key(hasFreeUploadSlot: false);

            Assert.IsTrue(withSlot.CompareTo(noSlot) > 0);
        }

        [TestMethod]
        public void CompareTo_HighUploadSpeed_BeatsLow()
        {
            var fast = Key(uploadSpeedFast: 10);
            var slow = Key(uploadSpeedFast: 1);

            Assert.IsTrue(fast.CompareTo(slow) > 0);
        }

        [TestMethod]
        public void CompareTo_AllEqual_RandomTiebreakerDecides()
        {
            var a = Key(randomTiebreaker: 100);
            var b = Key(randomTiebreaker: 50);

            Assert.IsTrue(a.CompareTo(b) > 0);
            Assert.IsTrue(b.CompareTo(a) < 0);
        }

        [TestMethod]
        public void CompareTo_FullPriorityChain_EachLevelWins()
        {
            // Test that each successive criterion can win when all above are equal
            var fields = new (string name, Func<ResultSorter.SortKey> better)[]
            {
                ("PeerBelowFailureThreshold", () => Key(peerBelowFailureThreshold: true)),
                ("NecessaryConditionsMet", () => Key(necessaryConditionsMet: true)),
                ("NotDownrankedUser", () => Key(notDownrankedUser: true)),
                ("HasValidLength", () => Key(hasValidLength: true)),
                ("StrictTitleMatch", () => Key(strictTitleMatch: true)),
                ("FuzzyTitleMatch", () => Key(fuzzyTitleMatch: true)),
                ("StrictAlbumMatch", () => Key(strictAlbumMatch: true)),
                ("FuzzyAlbumMatch", () => Key(fuzzyAlbumMatch: true)),
                ("StrictArtistMatch", () => Key(strictArtistMatch: true)),
                ("FuzzyArtistMatch", () => Key(fuzzyArtistMatch: true)),
                ("NoUnrequestedVersionTag", () => Key(noUnrequestedVersionTag: true)),
                ("LengthToleranceMatch", () => Key(lengthToleranceMatch: true)),
                ("PreferredUser", () => Key(preferredUser: true)),
                ("FormatMatch", () => Key(formatMatch: true)),
                ("BitrateMatch", () => Key(bitrateMatch: true)),
                ("SampleRateMatch", () => Key(sampleRateMatch: true)),
                ("BitDepthMatch", () => Key(bitDepthMatch: true)),
                ("FileSatisfies", () => Key(fileSatisfies: true)),
                ("HasFreeUploadSlot", () => Key(hasFreeUploadSlot: true)),
                ("UploadSpeedFast", () => Key(uploadSpeedFast: 1)),
                ("NonAlbumModeStrictString", () => Key(nonAlbumModeStrictString: true)),
                ("AlbumModeStrictString", () => Key(albumModeStrictString: true)),
                ("StrictArtistString", () => Key(strictArtistString: true)),
                ("UploadSpeedMedium", () => Key(uploadSpeedMedium: 1)),
                ("BitRate", () => Key(bitRate: 1)),
                ("RandomTiebreaker", () => Key(randomTiebreaker: 1)),
            };

            for (int i = 0; i < fields.Length; i++)
            {
                var better = fields[i].better();
                var worse = Key();

                Assert.IsTrue(better.CompareTo(worse) > 0,
                    $"Field '{fields[i].name}' at priority {i} should make 'better' sort higher");
            }
        }
    }

    [TestClass]
    public class OrderedResultsTests
    {
        private static SearchResponse CreateResponse(string username, bool freeSlot = true, int uploadSpeed = 1000, int queueLen = 0, params File[] files)
        {
            return new SearchResponse(username, 1, freeSlot, uploadSpeed, queueLen, files.ToList());
        }

        [TestMethod]
        public void OrderedResults_EmptyResults_ReturnsEmpty()
        {
            var results = new List<(SearchResponse, File)>();
            var config = TestHelpers.CreateDefaultSettings().Download;
            var counts = new ConcurrentDictionary<string, int>();
            var track = TestHelpers.CreateQuery(artist: "A", title: "T");

            var ordered = TestHelpers.OrderResults(results, track, config.Search, counts).ToList();

            Assert.AreEqual(0, ordered.Count);
        }

        [TestMethod]
        public void OrderedResults_SingleResult_ReturnsThatResult()
        {
            var file = TestHelpers.CreateSlFile("Music\\Artist\\Track.mp3", bitrate: 320, length: 200);
            var response = CreateResponse("user1", files: file);
            var results = new List<(SearchResponse, File)> { (response, file) };
            var config = TestHelpers.CreateDefaultSettings().Download;
            var counts = new ConcurrentDictionary<string, int>();
            var track = TestHelpers.CreateQuery(artist: "Artist", title: "Track");

            var ordered = TestHelpers.OrderResults(results, track, config.Search, counts).ToList();

            Assert.AreEqual(1, ordered.Count);
            Assert.AreEqual("user1", ordered[0].Username);
        }

        [TestMethod]
        public void OrderedResults_DownranksPeersAtFailureThreshold()
        {
            var file1 = TestHelpers.CreateSlFile("Music\\Track.mp3", bitrate: 320, length: 200);
            var file2 = TestHelpers.CreateSlFile("Music\\Track.mp3", bitrate: 320, length: 200);
            var response1 = CreateResponse("loser", files: file1);
            var response2 = CreateResponse("winner", files: file2);
            var results = new List<(SearchResponse, File)> { (response1, file1), (response2, file2) };

            var config = TestHelpers.CreateDefaultSettings().Download;
            var counts = new ConcurrentDictionary<string, int>();
            counts["loser"] = config.Search.DownrankOn;

            var track = TestHelpers.CreateQuery(artist: "Artist", title: "Track");
            var ordered = TestHelpers.OrderResults(results, track, config.Search, counts).ToList();

            Assert.AreEqual(2, ordered.Count);
            Assert.AreEqual("winner", ordered[0].Username);
        }

        [TestMethod]
        public void OrderedResults_FiltersOutByIgnoreOn()
        {
            var file1 = TestHelpers.CreateSlFile("Music\\Track.mp3", bitrate: 320, length: 200);
            var response1 = CreateResponse("baduser", files: file1);
            var results = new List<(SearchResponse, File)> { (response1, file1) };

            var config = TestHelpers.CreateDefaultSettings().Download;
            config.Search.DownrankOn = 0;
            config.Search.IgnoreOn = 0;  // No peer is below this threshold
            var counts = new ConcurrentDictionary<string, int>();
            // "baduser" has 0 failures and therefore meets the exclusion threshold.

            var track = TestHelpers.CreateQuery(artist: "Artist", title: "Track");
            var ordered = TestHelpers.OrderResults(results, track, config.Search, counts).ToList();

            Assert.AreEqual(0, ordered.Count);
        }

        [TestMethod]
        public void OrderedResults_PrefersFreeUploadSlot()
        {
            var file1 = TestHelpers.CreateSlFile("Music\\Track.mp3", bitrate: 320, length: 200);
            var file2 = TestHelpers.CreateSlFile("Music\\Track.mp3", bitrate: 320, length: 200);
            var noSlot = CreateResponse("noslot", freeSlot: false, files: file1);
            var freeSlot = CreateResponse("freeslot", freeSlot: true, files: file2);
            var results = new List<(SearchResponse, File)> { (noSlot, file1), (freeSlot, file2) };

            var config = TestHelpers.CreateDefaultSettings().Download;
            var counts = new ConcurrentDictionary<string, int>();
            var track = TestHelpers.CreateQuery(artist: "Artist", title: "Track");

            var ordered = TestHelpers.OrderResults(results, track, config.Search, counts).ToList();

            Assert.AreEqual(2, ordered.Count);
            Assert.AreEqual("freeslot", ordered[0].Username);
        }

        [TestMethod]
        public void OrderedResults_DownranksUnrequestedVersions_BelowTitleMatch()
        {
            var paths = new[]
            {
                "Music\\Artist\\Live at Somewhere\\Track.mp3",
                "Music\\Artist\\Album\\Track (tommy hardcore REdrum).mp3",
                "Music\\Artist\\Album\\Track - Some Remix.mp3",
                "Music\\Artist\\Album\\Other Song.mp3",
                "Music\\Artist\\Album\\Track.mp3",
            };
            var results = paths.Select((path, i) =>
            {
                var file = TestHelpers.CreateSlFile(path, bitrate: 320, length: 200);
                return (CreateResponse($"user{i}", uploadSpeed: 1000 - i, files: file), file);
            }).ToList();
            var config = TestHelpers.CreateDefaultSettings().Download;
            var track = TestHelpers.CreateQuery(artist: "Artist", title: "Track");

            var ordered = TestHelpers.OrderResults(results, track, config.Search, new ConcurrentDictionary<string, int>());

            Assert.AreEqual("user4", ordered[0].Username);
            Assert.AreEqual("user3", ordered[^1].Username, "Another song ranks below every version of the requested one.");
        }

        [TestMethod]
        public void UnrequestedVersionTags_AllowsWhatTheQueryNames()
        {
            Assert.IsFalse(new ResultSorter.UnrequestedVersionTags(TestHelpers.CreateQuery(artist: "Artist", title: "Track (Remix)"))
                .Present("Music\\Artist\\Track (Remix).mp3"));
            Assert.IsFalse(new ResultSorter.UnrequestedVersionTags(TestHelpers.CreateQuery(artist: "Live", title: "Lightning Crashes"))
                .Present("Music\\Live\\Throwing Copper\\05 - Live - Lightning Crashes.mp3"));
            var track = new ResultSorter.UnrequestedVersionTags(TestHelpers.CreateQuery(artist: "Artist", title: "Track"));
            Assert.IsFalse(track.Present("Music\\Artist\\(01) Track.mp3"));
            Assert.IsFalse(track.Present("Music\\Artist\\[1-07] Track.mp3"));
            Assert.IsFalse(track.Present("Music\\Artist\\Track (feat. Guest).mp3"));
            Assert.IsFalse(track.Present("Music\\Artist\\Track [ft. Guest].mp3"));
        }

        [TestMethod]
        [DataRow("Track (1960).mp3", false)]
        [DataRow("Track [THGO-009].mp3", false)]
        [DataRow("Track (TIRCD001) [M3-57].mp3", false)]
        [DataRow("Track (1960) (Live).mp3", true)]
        [DataRow("Track (Remastered 2011).mp3", true)]
        public void UnrequestedVersionTags_IgnoresBracketedNumbersAndCatalogueNumbers(string filename, bool present)
        {
            var track = new ResultSorter.UnrequestedVersionTags(TestHelpers.CreateQuery(artist: "Artist", title: "Track"));
            Assert.AreEqual(present, track.Present("Music\\Artist\\Album\\" + filename));
        }

        [TestMethod]
        [DataRow(@"Music\Artist\Live at Wembley (1986)\03 - Track.flac", true)]
        [DataRow(@"Music\Artist\Live at Wembley (1986)\CD1\03 - Track.flac", true)]
        [DataRow(@"Music\Artist\Album\Track - Some Remix.mp3", true)]
        [DataRow(@"Music\Artist\Track (Remixes)\01 - Track.mp3", false)]
        [DataRow(@"Music\goreshit (telemist remix)\Track (2020)\goreshit - Track.flac", false)]
        [DataRow(@"Music\Live\Artist\Album\03 - Track.flac", false)]
        public void UnrequestedVersionTags_ReadTheFileNameAndItsAlbumFolder(string path, bool present)
        {
            var track = new ResultSorter.UnrequestedVersionTags(TestHelpers.CreateQuery(artist: "Artist", title: "Track"));
            Assert.AreEqual(present, track.Present(path));
        }

        [TestMethod]
        public void OrderedResults_SelfTitledSong_RequiresFilenameToNameNothingElse()
        {
            var other = TestHelpers.CreateSlFile(
                "Music\\Black Sabbath\\Sabbath Bloody Sabbath\\Black Sabbath - Sabbath Bloody Sabbath - 02 - A National Acrobat.flac",
                bitrate: 1000, length: 376);
            var song = TestHelpers.CreateSlFile(
                "Music\\Black Sabbath\\Black Sabbath (1970)\\Black Sabbath - Black Sabbath - 01 - Black Sabbath.mp3", bitrate: 320, length: 378);
            var results = new List<(SearchResponse, File)>
            {
                (CreateResponse("other", uploadSpeed: 100000, files: other), other),
                (CreateResponse("song", uploadSpeed: 10, files: song), song),
            };
            var config = TestHelpers.CreateDefaultSettings().Download;
            var track = TestHelpers.CreateQuery(artist: "Black Sabbath", title: "Black Sabbath", length: 378);

            var ordered = TestHelpers.OrderResults(results, track, config.Search, new ConcurrentDictionary<string, int>());

            Assert.AreEqual("song", ordered[0].Username);
        }

        [TestMethod]
        public void OrderedResults_DoesNotUseInferenceForTrackRanking()
        {
            var results = new List<(SearchResponse, File)>();
            const int cheapWinnerCount = 250;

            for (int i = 0; i < cheapWinnerCount; i++)
            {
                var file = TestHelpers.CreateSlFile($"Music\\Artist\\Album {i}\\Artist - Track.mp3", bitrate: 320, length: i + 1);
                var response = CreateResponse($"cheap-top-{i}", uploadSpeed: 500 * 1024, files: file);
                results.Add((response, file));
            }

            for (int i = 0; i < 5; i++)
            {
                var file = TestHelpers.CreateSlFile($"Music\\Artist\\Outside Album\\Artist - Track.mp3", bitrate: 320, length: 999);
                var response = CreateResponse($"outside-{i}", uploadSpeed: 100 * 1024, files: file);
                results.Add((response, file));
            }

            var config = TestHelpers.CreateDefaultSettings().Download;
            var counts = new ConcurrentDictionary<string, int>();
            var track = TestHelpers.CreateQuery(artist: "Artist", title: "Track");

            var ordered = TestHelpers.OrderResults(
                results,
                track,
                config.Search,
                counts).ToList();

            CollectionAssert.DoesNotContain(
                ordered.Take(cheapWinnerCount).Select(x => x.Username).ToList(),
                "outside-0");
        }

        [TestMethod]
        public void OrderedResults_PrefersMatchingFormat()
        {
            var flacFile = TestHelpers.CreateSlFile("Music\\Track.flac", bitrate: 900, length: 200);
            var mp3File = TestHelpers.CreateSlFile("Music\\Track.mp3", bitrate: 320, length: 200);
            var response1 = CreateResponse("flacuser", files: flacFile);
            var response2 = CreateResponse("mp3user", files: mp3File);
            var results = new List<(SearchResponse, File)> { (response1, flacFile), (response2, mp3File) };

            var config = TestHelpers.CreateDefaultSettings().Download;
            config.Search.PreferredCond = new FileConditions { Formats = new[] { "flac" } };
            var counts = new ConcurrentDictionary<string, int>();
            var track = TestHelpers.CreateQuery(artist: "Artist", title: "Track");

            var ordered = TestHelpers.OrderResults(results, track, config.Search, counts).ToList();

            Assert.AreEqual(2, ordered.Count);
            Assert.AreEqual("flacuser", ordered[0].Username);
        }

        [TestMethod]
        public void OrderedResults_PrefersMatchingFormatOverMuchFasterUpload()
        {
            var flacFile = TestHelpers.CreateSlFile("Music\\Track.flac", bitrate: 900, length: 200);
            var mp3File = TestHelpers.CreateSlFile("Music\\Track.mp3", bitrate: 320, length: 200);
            var flacResponse = CreateResponse("flacuser", uploadSpeed: 100 * 1024, files: flacFile);
            var mp3Response = CreateResponse("mp3user", uploadSpeed: 5_000 * 1024, files: mp3File);
            var results = new List<(SearchResponse, File)> { (mp3Response, mp3File), (flacResponse, flacFile) };

            var config = TestHelpers.CreateDefaultSettings().Download;
            config.Search.PreferredCond.Formats = ["flac"];
            config.Search.PreferredCond.MinBitrate = 0;
            var counts = new ConcurrentDictionary<string, int>();
            var track = TestHelpers.CreateQuery(artist: "Artist", title: "Track");

            var ordered = TestHelpers.OrderResults(results, track, config.Search, counts).ToList();

            Assert.AreEqual(2, ordered.Count);
            Assert.AreEqual("flacuser", ordered[0].Username);
        }

        [TestMethod]
        public void OrderedResults_PrefersStrictArtistMatch_WhenPreferred()
        {
            var matchingArtist = TestHelpers.CreateSlFile("Music\\Right Artist\\Track.mp3", bitrate: 320, length: 200);
            var titleOnly = TestHelpers.CreateSlFile("Music\\Wrong Artist\\Track.mp3", bitrate: 320, length: 200);
            var matchingResponse = CreateResponse("artist-match", uploadSpeed: 100 * 1024, files: matchingArtist);
            var titleOnlyResponse = CreateResponse("title-only", uploadSpeed: 800 * 1024, files: titleOnly);
            var results = new List<(SearchResponse, File)> { (titleOnlyResponse, titleOnly), (matchingResponse, matchingArtist) };

            var config = TestHelpers.CreateDefaultSettings().Download;
            config.Search.PreferredCond = new FileConditions { StrictArtist = true, StrictAlbum = true };
            var counts = new ConcurrentDictionary<string, int>();
            var track = TestHelpers.CreateQuery(artist: "Right Artist", title: "Track", album: "Missing Album");

            var ordered = TestHelpers.OrderResults(results, track, config.Search, counts).ToList();

            Assert.AreEqual(2, ordered.Count);
            Assert.AreEqual("artist-match", ordered[0].Username);
        }

        [TestMethod]
        public void OrderedResults_PrefersStrictArtistMatch_WithSlashInArtist()
        {
            var matchingArtist = TestHelpers.CreateSlFile(@"music\AC_DC\1979 - Highway to Hell\01 - Highway to Hell.flac", bitrate: 900, length: 208);
            var fuzzyArtist = TestHelpers.CreateSlFile(@"music\AC-DC\1979 - Highway to Hell\01 - Highway to Hell.flac", bitrate: 900, length: 208);
            var matchingResponse = CreateResponse("artist-match", uploadSpeed: 100 * 1024, files: matchingArtist);
            var fuzzyResponse = CreateResponse("fuzzy-artist", uploadSpeed: 600 * 1024, files: fuzzyArtist);
            var results = new List<(SearchResponse, File)> { (fuzzyResponse, fuzzyArtist), (matchingResponse, matchingArtist) };

            var config = TestHelpers.CreateDefaultSettings().Download;
            var counts = new ConcurrentDictionary<string, int>();
            var track = TestHelpers.CreateQuery(artist: "AC/DC", title: "Highway to Hell");
            config.Search.PreferredCond.StrictArtist = true;

            var ordered = TestHelpers.OrderResults(results, track, config.Search, counts).ToList();

            Assert.AreEqual(2, ordered.Count);
            Assert.AreEqual("artist-match", ordered[0].Username);
            var inputs = TestHelpers.ProjectionInputs(results);
            var incremental = new IncrementalResultSorter(track, config.Search, counts);
            var projected = incremental.AddRangeAndGetProjected(inputs);
            Assert.IsTrue(projected.Single(row => row.Input.Username == "artist-match")
                .ConditionFacts.SatisfiedPreferredConditions!.Contains(SearchPreferenceCondition.Artist));
            Assert.IsTrue(projected.Single(row => row.Input.Username == "fuzzy-artist")
                .ConditionFacts.UnsatisfiedPreferredConditions.Contains(SearchPreferenceCondition.Artist));
        }

        // Matching the requested album is more important than matching a preferred quality.
        // Otherwise --pref-format flac can promote unrelated high-quality files over the right album.
        [TestMethod]
        public void OrderedResults_PrefersFuzzyStrictAlbumMatchOverFormat_WhenPreferred()
        {
            var matchingAlbum = TestHelpers.CreateSlFile(@"Music\Artist\AD：PIANO X\Track.mp3", bitrate: 320, length: 200);
            var preferredFormat = TestHelpers.CreateSlFile(@"Music\Artist\Other Album\Track.flac", bitrate: 900, length: 200);
            var matchingResponse = CreateResponse("album-match", uploadSpeed: 100 * 1024, files: matchingAlbum);
            var formatResponse = CreateResponse("format-match", uploadSpeed: 5_000 * 1024, files: preferredFormat);
            var results = new List<(SearchResponse, File)> { (formatResponse, preferredFormat), (matchingResponse, matchingAlbum) };

            var config = TestHelpers.CreateDefaultSettings().Download;
            config.Search.PreferredCond = new FileConditions { Formats = ["flac"], StrictAlbum = true };
            var counts = new ConcurrentDictionary<string, int>();
            var track = TestHelpers.CreateQuery(artist: "Artist", title: "Track", album: "AD:PIANO X");

            var ordered = TestHelpers.OrderResults(results, track, config.Search, counts).ToList();

            Assert.AreEqual(2, ordered.Count);
            Assert.AreEqual("album-match", ordered[0].Username);
        }

        [TestMethod]
        public void OrderedResults_DownranksUsersNotInNecessaryAllowedUsers()
        {
            var file1 = TestHelpers.CreateSlFile("Music\\Track.mp3", bitrate: 320, length: 200);
            var file2 = TestHelpers.CreateSlFile("Music\\Track.mp3", bitrate: 320, length: 200);
            var blocked = CreateResponse("blocked", files: file1);
            var allowed = CreateResponse("allowed", files: file2);
            var results = new List<(SearchResponse, File)> { (blocked, file1), (allowed, file2) };

            var config = TestHelpers.CreateDefaultSettings().Download;
            config.Search.NecessaryCond.AllowedUsers = ["allowed"];
            var counts = new ConcurrentDictionary<string, int>();
            var track = TestHelpers.CreateQuery(artist: "Artist", title: "Track");

            var ordered = TestHelpers.OrderResults(results, track, config.Search, counts).ToList();

            Assert.AreEqual(2, ordered.Count);
            Assert.AreEqual("allowed", ordered[0].Username);
        }

        [TestMethod]
        public void OrderedResults_PrefersUsersInPreferredAllowedUsers()
        {
            var file1 = TestHelpers.CreateSlFile("Music\\Track.mp3", bitrate: 320, length: 200);
            var file2 = TestHelpers.CreateSlFile("Music\\Track.mp3", bitrate: 320, length: 200);
            var fallback = CreateResponse("fallback", files: file1);
            var preferred = CreateResponse("preferred", files: file2);
            var results = new List<(SearchResponse, File)> { (fallback, file1), (preferred, file2) };

            var config = TestHelpers.CreateDefaultSettings().Download;
            config.Search.PreferredCond.AllowedUsers = ["preferred"];
            var counts = new ConcurrentDictionary<string, int>();
            var track = TestHelpers.CreateQuery(artist: "Artist", title: "Track");

            var ordered = TestHelpers.OrderResults(results, track, config.Search, counts).ToList();

            Assert.AreEqual(2, ordered.Count);
            Assert.AreEqual("preferred", ordered[0].Username);
        }

        [TestMethod]
        public void OrderedResults_MatchingBeatsPreferredUsersButNotDownrankedUsers()
        {
            var wrongTrack = TestHelpers.CreateSlFile("Music\\Other Song.mp3", bitrate: 320, length: 200);
            var match = TestHelpers.CreateSlFile("Music\\Track.mp3", bitrate: 320, length: 200);
            var downrankedMatch = TestHelpers.CreateSlFile("Music\\Track.mp3", bitrate: 320, length: 200);
            var results = new List<(SearchResponse, File)>
            {
                (CreateResponse("downranked", files: downrankedMatch), downrankedMatch),
                (CreateResponse("preferred", files: wrongTrack), wrongTrack),
                (CreateResponse("other", files: match), match),
            };

            var config = TestHelpers.CreateDefaultSettings().Download;
            config.Search.PreferredCond.AllowedUsers = ["preferred"];
            config.Search.PreferredCond.BannedUsers = ["downranked"];
            var track = TestHelpers.CreateQuery(artist: "Artist", title: "Track");

            var ordered = TestHelpers.OrderResults(results, track, config.Search, new ConcurrentDictionary<string, int>()).ToList();

            CollectionAssert.AreEqual(new[] { "other", "preferred", "downranked" }, ordered.Select(result => result.Username).ToArray());
        }

        [TestMethod]
        public void IncrementalResultSorter_MatchesOrderedResults_WhenFedInChunks()
        {
            var results = new List<(SearchResponse, File)>();
            for (int i = 0; i < 50; i++)
            {
                var file = TestHelpers.CreateSlFile(
                    $"Music\\Artist\\Album {i % 5}\\Artist - Track {(i % 7 == 0 ? "(Remix)" : "")}.{(i % 3 == 0 ? "flac" : "mp3")}",
                    bitrate: i % 3 == 0 ? 900 : 320,
                    length: 180 + i);
                var response = CreateResponse(
                    $"user-{i}",
                    freeSlot: i % 4 != 0,
                    uploadSpeed: (100 + i) * 1024,
                    files: file);
                results.Add((response, file));
            }

            var config = TestHelpers.CreateDefaultSettings().Download;
            config.Search.PreferredCond = new FileConditions { Formats = ["flac"], StrictTitle = true };
            var counts = new ConcurrentDictionary<string, int>();
            counts["user-3"] = 4;
            config.Search.IgnoreOn = 3;
            var track = TestHelpers.CreateQuery(artist: "Artist", title: "Track");

            var expected = TestHelpers.OrderResults(results, track, config.Search, counts).ToList();
            var incremental = new IncrementalResultSorter(track, config.Search, counts);

            foreach (var chunk in results.Chunk(7))
                incremental.AddRange(TestHelpers.ProjectionInputs(chunk));

            var actual = incremental.SnapshotInputs();

            CollectionAssert.AreEqual(
                expected.Select(x => x.Username + "\\" + x.Filename).ToList(),
                actual.Select(x => x.Username + "\\" + x.Filename).ToList());
        }

        [TestMethod]
        [TestCategory("Load")]
        public void IncrementalResultSorter_CollectsTenThousandSingleArrivalsWithoutCopyingTheirPrefixes()
        {
            var results = Enumerable.Range(0, 10_000).Select(i =>
            {
                var file = TestHelpers.CreateSlFile($@"Music\Artist - Track {i:D5}.mp3",
                    bitrate: i % 3 == 0 ? 192 : 320, length: 180 + i % 10);
                return (Response: CreateResponse($"user-{i}", uploadSpeed: (100 + i % 100) * 1024, files: file), File: file);
            }).ToArray();
            var settings = TestHelpers.CreateDefaultSettings().Download.Search;
            var counts = new ConcurrentDictionary<string, int>();
            var query = TestHelpers.CreateQuery(artist: "Artist", title: "Track");
            var expected = TestHelpers.OrderResults(results, query, settings, counts)
                .Select(item => item.Username + "\\" + item.Filename).ToArray();
            var inputs = TestHelpers.ProjectionInputs(results).ToArray();
            var sorter = new IncrementalResultSorter(query, settings, counts);

            long before = GC.GetAllocatedBytesForCurrentThread();
            foreach (var result in inputs.Take(500)) sorter.Add(result);
            var prefix = sorter.SnapshotInputs();
            var prefixNames = prefix.Select(item => item.Filename).ToArray();
            foreach (var result in inputs.Skip(500)) sorter.Add(result);
            var final = sorter.SnapshotInputs();
            long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

            Assert.AreEqual(results.Length, sorter.Count);
            CollectionAssert.AreEqual(expected,
                final.Select(item => item.Username + "\\" + item.Filename).ToArray());
            CollectionAssert.AreEqual(prefixNames, prefix.Select(item => item.Filename).ToArray());
            Assert.IsLessThan(100_000_000L, allocated,
                $"Single arrivals allocated {allocated:N0} bytes; collection must not repeatedly copy the ordered prefix.");

            sorter.Clear();
            sorter.Add(inputs[^1]);
            Assert.AreEqual(1, sorter.Count);
            Assert.AreEqual(results[^1].File.Filename, sorter.SnapshotInputs().Single().Filename);
        }

        [TestMethod]
        [DataRow(true)]
        [DataRow(false)]
        public void IncrementalResultSorter_SingleAndBatchAdmissionPreserveConditionsAndOrdering(bool retain)
        {
            var settings = TestHelpers.CreateDefaultSettings().Download.Search;
            settings.NecessaryCond.MinBitrate = 192;
            var counts = new ConcurrentDictionary<string, int>();
            counts["ignored"] = settings.IgnoreOn;
            var query = new SongQuery { Artist = "Artist", Title = "Track", Length = 180 };
            SearchProjectionInput Input(long sequence, string user, string path, int bitrate = 320,
                SearchResultVisibility visibility = SearchResultVisibility.Public) => new(
                    sequence, 1, user, 10, path, 1000, bitrate, null, null, 180, ".mp3",
                    1000, true, null, DateTimeOffset.UnixEpoch, Visibility: visibility);
            SearchProjectionInput[] inputs =
            [
                Input(1, "good", @"Music\Artist - Track.mp3"),
                Input(2, "good", @"Music\Artist - Track.mp3"),
                Input(3, "ignored", @"Music\Artist - Track.mp3"),
                Input(4, "good", @"Other\Artist - Track.mp3", 128),
                Input(5, "good", @"Music\Artist - Track.mp3", visibility: SearchResultVisibility.Locked),
                Input(6, "other", @"Music\Artist - Track.mp3", 256),
            ];
            var batch = new IncrementalResultSorter(query, settings, counts,
                requireFileSatisfies: true, retainProjectedRows: retain);
            var single = new IncrementalResultSorter(query, settings, counts,
                requireFileSatisfies: true, retainProjectedRows: retain);
            var expected = batch.AddRangeAndGetProjected(inputs);
            var actual = inputs.Select(single.Add).OfType<ProjectedFileCandidate>().ToArray();
            CollectionAssert.AreEqual(new long[] { 1, 5, 6 }, actual.Select(row => row.Input.Sequence).ToArray());
            Assert.AreEqual(expected.Count, actual.Length);
            for (int i = 0; i < actual.Length; i++)
            {
                Assert.AreEqual(expected[i].SortKey, actual[i].SortKey);
                Assert.AreEqual(expected[i].ConditionFacts.PreferenceTier, actual[i].ConditionFacts.PreferenceTier);
                CollectionAssert.AreEqual(expected[i].ConditionFacts.SatisfiedPreferredConditions!.ToArray(),
                    actual[i].ConditionFacts.SatisfiedPreferredConditions!.ToArray());
                CollectionAssert.AreEqual(expected[i].ConditionFacts.ConfiguredPreferredConditions!.ToArray(),
                    actual[i].ConditionFacts.ConfiguredPreferredConditions!.ToArray());
            }
            Assert.AreEqual(retain ? 3 : 0, single.Count);
            if (retain)
                CollectionAssert.AreEqual(batch.SnapshotInputs().Select(row => row.Sequence).ToArray(),
                    single.SnapshotInputs().Select(row => row.Sequence).ToArray());
        }

        [TestMethod]
        public void IncrementalResultSorter_DistinguishesSeparatorBearingIdentityComponents()
        {
            var firstFile = TestHelpers.CreateSlFile(@"beta\Artist - Track.mp3", length: 180);
            var secondFile = TestHelpers.CreateSlFile("Artist - Track.mp3", length: 181);
            var first = CreateResponse("alpha", files: firstFile);
            var second = CreateResponse(@"alpha\beta", files: secondFile);
            var config = TestHelpers.CreateDefaultSettings().Download;
            var sorter = new IncrementalResultSorter(
                TestHelpers.CreateQuery(artist: "Artist", title: "Track"),
                config.Search,
                new ConcurrentDictionary<string, int>());

            sorter.AddRange(TestHelpers.ProjectionInputs([(first, firstFile), (second, secondFile)]));

            Assert.AreEqual(2, sorter.Count);
        }
    }
}
