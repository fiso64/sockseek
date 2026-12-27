using Microsoft.Extensions.Logging.Abstractions;
using Sockseek.Api;
using Sockseek.Core.Jobs;
using Sockseek.Core;
using Sockseek.Core.Services;
using Sockseek.Core.Settings;
using Sockseek.Core.Transfers.Downloads;

namespace Tests.SkipEvaluationTests
{
    internal static class AudioTestFixtures
    {
        public static int ReadAudioBitrate(string path)
        {
            using var file = TagLib.File.Create(path);
            return file.Properties.AudioBitrate;
        }

        public static void WriteSilentWav(string path, int sampleRate = 44_100, short bitsPerSample = 16, short channels = 2)
        {
            int dataSize = sampleRate * channels * bitsPerSample / 8;
            int byteRate = sampleRate * channels * bitsPerSample / 8;
            short blockAlign = (short)(channels * bitsPerSample / 8);

            using var stream = new MemoryStream();
            using var writer = new BinaryWriter(stream);
            writer.Write(System.Text.Encoding.ASCII.GetBytes("RIFF"));
            writer.Write(36 + dataSize);
            writer.Write(System.Text.Encoding.ASCII.GetBytes("WAVE"));
            writer.Write(System.Text.Encoding.ASCII.GetBytes("fmt "));
            writer.Write(16);
            writer.Write((short)1);
            writer.Write(channels);
            writer.Write(sampleRate);
            writer.Write(byteRate);
            writer.Write(blockAlign);
            writer.Write(bitsPerSample);
            writer.Write(System.Text.Encoding.ASCII.GetBytes("data"));
            writer.Write(dataSize);
            writer.Write(new byte[dataSize]);

            File.WriteAllBytes(path, stream.ToArray());
        }
    }

    [TestClass]
    public class SkipEvaluationTests
    {
        private string _tempDir = "";
        private string _tempPath = "";

        [TestInitialize]
        public void Setup()
        {
            _tempDir = Path.Combine(Path.GetTempPath(), $"Sockseek_skip_test_{Guid.NewGuid()}");
            Directory.CreateDirectory(_tempDir);
            _tempPath = Path.Combine(_tempDir, "_index.csv");
        }

        [TestCleanup]
        public void Cleanup()
        {
            if (Directory.Exists(_tempDir))
                Directory.Delete(_tempDir, true);
            else if (File.Exists(_tempPath))
                File.Delete(_tempPath);
        }

        private DownloadOutputFile CreateEditorWithSong(SongJob song)
        {
            var slj = new JobList();
            slj.Add(song);
            var queue = new JobList();
            queue.Add(slj);
            File.WriteAllText(_tempPath, "");
            var editor = new DownloadOutputFile(_tempPath, queue, OutputFileKind.Index, true);
            editor.Refresh();

            // Load back via fresh editor so previousRunData is populated
            var slj2 = new JobList();
            slj2.Add(new SongJob(new SongQuery { Artist = song.Query.Artist, Title = song.Query.Title }));
            var queue2 = new JobList();
            queue2.Add(slj2);
            return new DownloadOutputFile(_tempPath, queue2, OutputFileKind.Index, true);
        }

        private DownloadOutputFile CreateEditorWithDoneSong(string artist, string title, string downloadPath)
        {
            var original = new SongJob(new SongQuery { Artist = artist, Title = title });
            original.SetDone();
            original.DownloadPath = downloadPath;
            return CreateEditorWithSong(original);
        }

        private DownloadOutputFile CreateEditorWithDoneAlbum(string artist, string album, string downloadPath)
        {
            var original = new AlbumJob(new AlbumQuery { Artist = artist, Album = album });
            original.SetDone(downloadPath);
            var queue = new JobList("albums", [original]);
            File.WriteAllText(_tempPath, "");
            var editor = new DownloadOutputFile(_tempPath, queue, OutputFileKind.Index, true);
            editor.NotifyJobDownloadPath(original.Id, downloadPath);
            editor.Refresh();

            var query = new AlbumJob(new AlbumQuery { Artist = artist, Album = album });
            var queue2 = new JobList("albums", [query]);
            return new DownloadOutputFile(_tempPath, queue2, OutputFileKind.Index, true);
        }

        private static async Task<bool> Skips(Job job, DownloadOutputFile index, SearchSettings? search = null,
            SkipCheck skipCheck = SkipCheck.Off, DownloadOutputFile? playlist = null)
        {
            using var cancellation = new CancellationTokenSource();
            job.Cts = cancellation;
            job.Config = new DownloadSettings { Search = search ?? new(), Skip = new() { SkipCheck = skipCheck } };
            var context = new JobContext { IndexEditor = index, PlaylistEditor = playlist };
            var evaluation = new SkipEvaluationCoordinator(_ => context, NullLogger<SkipEvaluationCoordinator>.Instance);
            return await evaluation.TryGetJobAlreadyExistsOutcomeAsync(job, context) != null;
        }

        private DownloadOutputFile CreatePlaylist() => new(Path.Combine(_tempDir, "list.m3u"), new JobList(), OutputFileKind.Playlist, false);

        [TestMethod]
        public async Task DownloadedTrack_ReturnsTrue()
        {
            var original = new SongJob(new SongQuery { Artist = "Artist1", Title = "Title1" });
            original.SetDone();
            original.DownloadPath = "fake/path/file.mp3";
            var editor = CreateEditorWithSong(original);

            var query = new SongJob(new SongQuery { Artist = "Artist1", Title = "Title1" });

            bool result = await Skips(query, editor);
            Assert.IsTrue(result);
        }

        [TestMethod]
        public async Task FailedTrack_ReturnsFalse()
        {
            var original = new SongJob(new SongQuery { Artist = "Artist2", Title = "Title2" });
            original.Fail(JobFailureReason.NoMatchingResults);
            original.DownloadPath = Path.Combine(_tempDir, "existing.wav");
            AudioTestFixtures.WriteSilentWav(original.DownloadPath);
            var editor = CreateEditorWithSong(original);

            var query = new SongJob(new SongQuery { Artist = "Artist2", Title = "Title2" });

            bool result = await Skips(query, editor);
            Assert.IsFalse(result);
            Assert.IsFalse(await Skips(query, editor, skipCheck: SkipCheck.Required));
        }

        [TestMethod]
        public async Task UnknownTrack_ReturnsFalse()
        {
            var slj = new JobList();
            var queue = new JobList();
            queue.Add(slj);
            File.WriteAllText(_tempPath, "");
            var editor = new DownloadOutputFile(_tempPath, queue, OutputFileKind.Index, true);

            var query = new SongJob(new SongQuery { Artist = "Nobody", Title = "Nothing" });

            bool result = await Skips(query, editor);
            Assert.IsFalse(result);
        }

        [TestMethod]
        public async Task SkipCheckRequired_MissingIndexedFile_SkipsWithoutFlagButNotWithFlag()
        {
            string missingPath = Path.Combine(_tempDir, "missing.mp3");
            var editor = CreateEditorWithDoneSong("Artist", "Title", missingPath);
            var query = new SongJob(new SongQuery { Artist = "Artist", Title = "Title" });
            var search = new SearchSettings();

            Assert.IsTrue(
                await Skips(query, editor, search),
                "Without skip-check, the index entry alone should skip the song even if the file is gone.");

            Assert.IsFalse(
                await Skips(query, editor, search, SkipCheck.Required),
                "With skip-check, a stale index entry must not skip the song when its file no longer exists.");
        }

        [TestMethod]
        public async Task SkipCheckRequired_FileFailingRequiredConditions_SkipsWithoutFlagButNotWithFlag()
        {
            string mp3Path = Path.Combine(_tempDir, "Artist - Title.mp3");
            File.WriteAllBytes(mp3Path, TestHelpers.EmptyMp3Bytes);
            var editor = CreateEditorWithDoneSong("Artist", "Title", mp3Path);
            var query = new SongJob(new SongQuery { Artist = "Artist", Title = "Title" });
            var search = new SearchSettings
            {
                NecessaryCond = new FileConditions { Formats = ["flac"] },
                PreferredCond = new FileConditions(),
            };

            Assert.IsTrue(
                await Skips(query, editor, search),
                "Without skip-check, the existing index entry should skip regardless of current required conditions.");

            Assert.IsFalse(
                await Skips(query, editor, search, SkipCheck.Required),
                "With skip-check, an indexed MP3 must not skip when the required condition only accepts FLAC.");
        }

        [TestMethod]
        public async Task SkipCheckRequired_FileFailingRequiredBitrateCondition_SkipsWithoutFlagButNotWithFlag()
        {
            string mp3Path = Path.Combine(_tempDir, "Artist - Title.mp3");
            File.WriteAllBytes(mp3Path, TestHelpers.EmptyMp3Bytes);
            int actualBitrate = AudioTestFixtures.ReadAudioBitrate(mp3Path);
            Assert.IsTrue(actualBitrate > 0, "The MP3 fixture must expose a bitrate for this test to exercise metadata conditions.");

            var editor = CreateEditorWithDoneSong("Artist", "Title", mp3Path);
            var query = new SongJob(new SongQuery { Artist = "Artist", Title = "Title" });
            var search = new SearchSettings
            {
                NecessaryCond = new FileConditions { MinBitrate = actualBitrate + 1 },
                PreferredCond = new FileConditions(),
            };

            Assert.IsTrue(
                await Skips(query, editor, search),
                "Without skip-check, the existing index entry should skip regardless of current bitrate conditions.");

            Assert.IsFalse(
                await Skips(query, editor, search, SkipCheck.Required),
                "With skip-check, an indexed file must not skip when it fails the required bitrate condition.");
        }

        [TestMethod]
        public async Task SkipCheckPrefCond_FileFailingPreferredConditions_SkipsWithRequiredOnlyButNotWithPreferred()
        {
            string mp3Path = Path.Combine(_tempDir, "Artist - Title.mp3");
            File.WriteAllBytes(mp3Path, TestHelpers.EmptyMp3Bytes);
            var editor = CreateEditorWithDoneSong("Artist", "Title", mp3Path);
            var query = new SongJob(new SongQuery { Artist = "Artist", Title = "Title" });
            var search = new SearchSettings
            {
                NecessaryCond = new FileConditions { Formats = ["mp3"] },
                PreferredCond = new FileConditions { Formats = ["flac"] },
            };

            Assert.IsTrue(
                await Skips(query, editor, search, SkipCheck.Required),
                "skip-check should still skip when the existing file satisfies the required conditions.");

            Assert.IsFalse(
                await Skips(query, editor, search, SkipCheck.Preferred),
                "skip-check preferred should keep searching when the existing file fails the preferred conditions.");

            search.NecessaryCond.MinLength = 600;
            query.Config = new DownloadSettings { Search = search, Skip = { SkipCheck = SkipCheck.Required } };
            Assert.IsFalse(DownloadedFiles.KeepExistingOutput(query, mp3Path, inFolder: false));
            Assert.IsTrue(DownloadedFiles.KeepExistingOutput(query, mp3Path, inFolder: true),
                "A song's length limits don't apply to a folder's tracks.");
            search.PreferredCond = new FileConditions { LengthTolerance = 1000 };
            Assert.IsFalse(await Skips(query, editor, search, SkipCheck.Preferred),
                "A preferred tolerance must not loosen a required length.");
        }

        [TestMethod]
        public async Task SkipCheckPrefCond_FileFailingPreferredBitrateCondition_SkipsWithRequiredOnlyButNotWithPreferred()
        {
            string mp3Path = Path.Combine(_tempDir, "Artist - Title.mp3");
            File.WriteAllBytes(mp3Path, TestHelpers.EmptyMp3Bytes);
            int actualBitrate = AudioTestFixtures.ReadAudioBitrate(mp3Path);
            Assert.IsTrue(actualBitrate > 0, "The MP3 fixture must expose a bitrate for this test to exercise metadata conditions.");

            var editor = CreateEditorWithDoneSong("Artist", "Title", mp3Path);
            var query = new SongJob(new SongQuery { Artist = "Artist", Title = "Title" });
            var search = new SearchSettings
            {
                NecessaryCond = new FileConditions { MinBitrate = actualBitrate },
                PreferredCond = new FileConditions { MinBitrate = actualBitrate + 1 },
            };

            Assert.IsTrue(
                await Skips(query, editor, search, SkipCheck.Required),
                "skip-check should still skip when the existing file satisfies the required bitrate condition.");

            Assert.IsFalse(
                await Skips(query, editor, search, SkipCheck.Preferred),
                "skip-check preferred should keep searching when the existing file fails the preferred bitrate condition.");
        }

        [TestMethod]
        public async Task SkipCheckRequired_MissingIndexedAlbumDirectory_SkipsWithoutFlagButNotWithFlag()
        {
            string missingAlbumDir = Path.Combine(_tempDir, "Missing Album");
            var editor = CreateEditorWithDoneAlbum("Artist", "Album", missingAlbumDir);
            var album = new AlbumJob(new AlbumQuery { Artist = "Artist", Album = "Album" });
            var search = new SearchSettings();

            Assert.IsTrue(
                await Skips(album, editor, search),
                "Without skip-check, the index entry alone should skip the album even if the folder is gone.");

            Assert.IsFalse(
                await Skips(album, editor, search, SkipCheck.Required),
                "With skip-check, a stale album index entry must not skip when its folder no longer exists.");
        }

        [TestMethod]
        public async Task SkipCheckRequired_AlbumFailingFormatCondition_SkipsWithoutFlagButNotWithFlag()
        {
            string albumDir = Path.Combine(_tempDir, "Artist", "Album");
            Directory.CreateDirectory(albumDir);
            File.WriteAllBytes(Path.Combine(albumDir, "01. Artist - Track.mp3"), TestHelpers.EmptyMp3Bytes);

            var editor = CreateEditorWithDoneAlbum("Artist", "Album", albumDir);
            var album = new AlbumJob(new AlbumQuery { Artist = "Artist", Album = "Album" });
            var search = new SearchSettings
            {
                NecessaryCond = new FileConditions { Formats = ["wav"] },
                PreferredCond = new FileConditions(),
            };

            Assert.IsTrue(
                await Skips(album, editor, search),
                "Without skip-check, the existing album index entry should skip regardless of current format conditions.");

            Assert.IsFalse(
                await Skips(album, editor, search, SkipCheck.Required),
                "With skip-check, an album with no matching audio files must not skip when the required format is WAV.");
        }

        [TestMethod]
        public async Task SkipCheckRequired_MixedAlbumFormatAndBitrateUsesCoverageForSkipping()
        {
            string albumDir = Path.Combine(_tempDir, "Artist", "Custom output name");
            Directory.CreateDirectory(albumDir);
            string mp3Path = Path.Combine(albumDir, "01. Artist - Low.mp3");
            string wavPath = Path.Combine(albumDir, "02. Artist - High.wav");
            File.WriteAllBytes(mp3Path, TestHelpers.EmptyMp3Bytes);
            AudioTestFixtures.WriteSilentWav(wavPath);
            int mp3Bitrate = AudioTestFixtures.ReadAudioBitrate(mp3Path);
            int wavBitrate = AudioTestFixtures.ReadAudioBitrate(wavPath);
            Assert.IsTrue(wavBitrate > mp3Bitrate, "The WAV fixture must expose a higher bitrate than the MP3 fixture.");

            var editor = CreateEditorWithDoneAlbum("Artist", "Album", albumDir);
            var album = new AlbumJob(new AlbumQuery { Artist = "Artist", Album = "Album" });
            var nonStrictSearch = new SearchSettings
            {
                NecessaryCond = new FileConditions { Formats = ["wav"], MinBitrate = wavBitrate },
                PreferredCond = new FileConditions(),
            };
            var strictSearch = new SearchSettings
            {
                NecessaryCond = new FileConditions { Formats = ["wav"], MinBitrate = wavBitrate },
                PreferredCond = new FileConditions(),
                StrictAlbumQuality = true,
            };

            Assert.IsTrue(
                await Skips(album, editor, nonStrictSearch, SkipCheck.Required),
                "Non-strict album quality should skip when coverage finds at least one file satisfying the active format and bitrate conditions.");

            Assert.IsTrue(await Skips(album, editor, nonStrictSearch, SkipCheck.Required, CreatePlaylist()),
                "Playlist output must not require matching album tags in a custom output directory.");

            Assert.IsFalse(
                await Skips(album, editor, strictSearch, SkipCheck.Required),
                "Strict album quality should not skip unless every audio file satisfies the active format and bitrate conditions.");
        }

        [TestMethod]
        public async Task SkipCheckRequired_AlbumMissingRequiredTrackTitle_SkipsWithoutFlagButNotWithFlag()
        {
            string albumDir = Path.Combine(_tempDir, "Artist", "Album");
            Directory.CreateDirectory(albumDir);
            File.WriteAllBytes(Path.Combine(albumDir, "01. Artist - Track One.mp3"), TestHelpers.EmptyMp3Bytes);

            var editor = CreateEditorWithDoneAlbum("Artist", "Album", albumDir);
            var album = new AlbumJob(new AlbumQuery { Artist = "Artist", Album = "Album" });
            var search = new SearchSettings
            {
                NecessaryCond = new FileConditions(),
                PreferredCond = new FileConditions(),
                NecessaryFolderCond = new FolderConditions { RequiredTrackTitles = ["Track Two"] },
            };

            Assert.IsTrue(
                await Skips(album, editor, search),
                "Without skip-check, the existing album index entry should skip without inspecting folder title coverage.");

            Assert.IsFalse(
                await Skips(album, editor, search, SkipCheck.Required),
                "With skip-check, an indexed album must not skip when required source tracks are missing from the folder.");
        }

        [TestMethod]
        public async Task SkipCheckPrefCond_AlbumMissingPreferredRequiredTrackTitle_SkipsWithRequiredOnlyButNotWithPreferred()
        {
            string albumDir = Path.Combine(_tempDir, "Artist", "Album");
            Directory.CreateDirectory(albumDir);
            File.WriteAllBytes(Path.Combine(albumDir, "01. Artist - Track One.mp3"), TestHelpers.EmptyMp3Bytes);

            var editor = CreateEditorWithDoneAlbum("Artist", "Album", albumDir);
            var album = new AlbumJob(new AlbumQuery { Artist = "Artist", Album = "Album" });
            var search = new SearchSettings
            {
                NecessaryCond = new FileConditions(),
                PreferredCond = new FileConditions(),
                NecessaryFolderCond = new FolderConditions { RequiredTrackTitles = ["Track One"] },
                PreferredFolderCond = new FolderConditions { RequiredTrackTitles = ["Track Two"] },
            };

            Assert.IsTrue(
                await Skips(album, editor, search, SkipCheck.Required),
                "skip-check should still skip when the indexed album satisfies required folder title coverage.");

            Assert.IsFalse(
                await Skips(album, editor, search, SkipCheck.Preferred),
                "skip-check preferred should keep searching when the indexed album fails preferred folder title coverage.");
        }

        [TestMethod]
        public async Task AlbumPlaylist_UsesBothDiscsOfTheNamedFolderWhenTheSamplerHasTheSameTags()
        {
            const string albumName = "Field Recordings";
            string[] folders = ["Sampler", Path.Combine(albumName, "Disc 1"), Path.Combine(albumName, "Disc 2")];
            foreach (string folder in folders)
            {
                string dir = Path.Combine(_tempDir, folder);
                Directory.CreateDirectory(dir);
                string path = Path.Combine(dir, "Opening.mp3");
                File.WriteAllBytes(path, TestHelpers.EmptyMp3Bytes);
                using var tagged = TagLib.File.Create(path);
                tagged.Tag.Performers = ["Night Transit"];
                tagged.Tag.Album = albumName;
                tagged.Save();
            }
            var job = new AlbumJob(new AlbumQuery { Artist = "Night Transit", Album = albumName });
            Assert.IsTrue(await Skips(job, CreateEditorWithDoneAlbum("Night Transit", albumName, _tempDir), playlist: CreatePlaylist()));
            CollectionAssert.AreEquivalent(folders[1..].Select(folder => Path.Combine(_tempDir, folder, "Opening.mp3")).ToArray(),
                job.ExistingPlaylistTracks!.ToArray());
        }
    }
}
