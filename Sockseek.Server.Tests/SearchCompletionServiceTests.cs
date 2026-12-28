using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Sockseek.Api;
using Sockseek.Core.Jobs;
using Sockseek.Server.SearchCompletions;

namespace Sockseek.Server.Tests;

[TestClass]
public sealed class SearchCompletionServiceTests
{
    [TestMethod]
    public async Task RanksByHowWellTheTextNamesAReleaseThenByListeners()
    {
        string directory = Directory.CreateTempSubdirectory().FullName;
        try
        {
            // Rowids follow popularity, as in a built index.
            CreateIndex(Path.Combine(directory, "index.db"), "album",
                ("Radiohead", "OK Computer", 26_000, 12, 23),
                ("Radiohead", "Kid A", 18_000, 10, 10),
                ("Radiohead", "OK Computer", 50, 12, 12),
                ("Sigur Rós", "Ágætis byrjun", 8_000, 10, 10),
                ("Radiohead", "Radiohead", 1_000, 4, 4),
                ("P!nk", "Funhouse", 5_000, 12, 12),
                ("Led Zeppelin", "[Led Zeppelin IV]", 9_000, 8, 8),
                ("Nirvana", "Nevermind", 20_000, 12, 12),
                ("Mogwai", "Rave Tapes Volume 04", 700, 8, 8),
                ("!!!", "Myth Takes", 900, 10, 10),
                ("Hi-Tek", "Beatbox Studios 2", 40, 10, 10),
                ("Various Artists", "03-BEATBOX-002", 0, 8, 8),
                ("fromis_9", "Unlock My World", 600, 10, 10));
            var service = new SearchCompletionService(NullLogger<SearchCompletionService>.Instance, directory);

            var artistOnly = await service.CompleteAsync(SearchCompletionKind.Album, "radiohead", null, covers: false, 0, CancellationToken.None);
            CollectionAssert.AreEqual(new[] { "OK Computer", "Kid A", "Radiohead" }, artistOnly.Items.Select(item => item.Title).ToArray(),
                "Typing only the artist orders by listeners, without favouring a self-titled release; editions appear once.");
            Assert.AreEqual((12, 23), (artistOnly.Items[0].MinTrackCount, artistOnly.Items[0].MaxTrackCount));

            CollectionAssert.AreEqual(new[] { "Kid A" },
                (await service.CompleteAsync(SearchCompletionKind.Album, "radiohead k", null, covers: false, 0, CancellationToken.None)).Items.Select(item => item.Title).ToArray(),
                "A lone last letter narrows the suggestions rather than emptying them.");

            var split = await service.CompleteAsync(SearchCompletionKind.Album, "radiohead", "radiohe", covers: false, 0, CancellationToken.None);
            Assert.AreEqual("Radiohead", split.Items[0].Title,
                "With an artist field, the title field's words rank the title: here the self-titled album.");

            var folded = await service.CompleteAsync(SearchCompletionKind.Album, "sigur ros agae", null, covers: false, 0, CancellationToken.None);
            Assert.AreEqual("Ágætis byrjun", folded.Items.Single().Title);

            // Names are found however they are spelled: symbols as letters or as typed, numbers by value,
            // abbreviations, words run together, and names of symbols alone.
            foreach (var (text, title) in new[]
            {
                ("pink funhouse", "Funhouse"), ("p!nk", "Funhouse"), ("led zeppelin 4", "[Led Zeppelin IV]"),
                ("nirvana never mind", "Nevermind"), ("rave tapes vol 4", "Rave Tapes Volume 04"), ("!!!", "Myth Takes"),
                ("beatbox-002", "03-BEATBOX-002"), ("fromis_9", "Unlock My World"), ("fromis 9 unlock", "Unlock My World"),
            })
            {
                var spelled = await service.CompleteAsync(SearchCompletionKind.Album, text, null, covers: false, 0, CancellationToken.None);
                Assert.AreEqual(title, spelled.Items.FirstOrDefault()?.Title, text);
            }
            Assert.AreEqual(0, (await service.CompleteAsync(SearchCompletionKind.Album, "kid-04", null, covers: false, 0, CancellationToken.None)).Items.Count,
                "A number joined to a word by a hyphen needs the word too.");

            using (var connection = new SqliteConnection($"Data Source={Path.Combine(directory, "index.db")}"))
            {
                connection.Open();
                using var command = connection.CreateCommand();
                command.CommandText = """
                    CREATE TABLE artist (rank INTEGER PRIMARY KEY, name TEXT NOT NULL, comment TEXT, listeners INT NOT NULL, mbid BLOB, deezer INT);
                    CREATE VIRTUAL TABLE artist_fts USING fts5(text, content='', tokenize='unicode61 remove_diacritics 2', detail=none);
                    INSERT INTO artist VALUES (1, 'Michael Jackson', NULL, 26000, NULL, NULL), (2, 'Wolfgang Amadeus Mozart', NULL, 1800, NULL, NULL);
                    INSERT INTO artist_fts (rowid, text) VALUES (1, 'michael jackson micheal w a mozart'), (2, 'wolfgang amadeus mozart');
                    """;
                command.ExecuteNonQuery();
            }
            CollectionAssert.AreEqual(new[] { "Wolfgang Amadeus Mozart", "Michael Jackson" },
                (await service.CompleteAsync(SearchCompletionKind.Artist, "mozart", null, covers: false, 0, CancellationToken.None)).Items.Select(item => item.Artist).ToArray(),
                "An artist matched only by an alias follows one whose name matches, however well known.");

            Assert.AreEqual(0, (await service.CompleteAsync(SearchCompletionKind.Track, "ok comp", null, covers: false, 0, CancellationToken.None)).Items.Count,
                "An index without tracks yields no track suggestions.");
            CreateIndex(Path.Combine(directory, "long-tail.db"), "track", ("Fortran Ash feat. Guest", "Lunar Lander", 2, 0, 0));
            Execute(Path.Combine(directory, "long-tail.db"), """
                INSERT INTO credit VALUES (2, 'Fortran Ash');
                INSERT INTO album (rank, title, credit, min_tracks, max_tracks) VALUES (1, 'Moon Shots', 2, 9, 11);
                UPDATE track SET album = 1;
                """);
            var track = (await service.CompleteAsync(SearchCompletionKind.Track, "fortran lu", null, covers: false, 0, CancellationToken.None)).Items.Single();
            Assert.AreEqual("Lunar Lander", track.Title, "The optional long tail adds its tracks.");
            Assert.AreEqual(("Moon Shots", "Fortran Ash", 9, 11), (track.Album, track.AlbumArtist, track.MinTrackCount, track.MaxTrackCount),
                "A track names its album as a search for the album needs it.");

            CreateIndex(Path.Combine(directory, "recent.db"), "track", ("Britney Spears", "Baby One More Time", 30_000, 0, 0), ("Max Martin", "Lunar Lander", 1_000, 0, 0));
            using (var connection = new SqliteConnection($"Data Source={Path.Combine(directory, "recent.db")}"))
            {
                connection.Open();
                using var command = connection.CreateCommand();
                // The index's text of a track holds its writers, which it does not show.
                command.CommandText = $"""
                    INSERT INTO track_fts (track_fts, rowid, text) VALUES ('delete', 1, '{SearchCompletionText.IndexText("Britney Spears Baby One More Time")}');
                    INSERT INTO track_fts (rowid, text) VALUES (1, '{SearchCompletionText.IndexText("Britney Spears Baby One More Time Max Martin")}');
                    """;
                command.ExecuteNonQuery();
            }
            CollectionAssert.AreEqual(new[] { "Max Martin", "Britney Spears" },
                (await service.CompleteAsync(SearchCompletionKind.Track, "max martin", null, covers: false, 0, CancellationToken.None)).Items.Select(item => item.Artist).ToArray(),
                "A track found only through its writer follows a track nearly as well known that shows the words typed.");
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(directory, recursive: true);
        }
    }

    [TestMethod]
    public async Task ReadsAnArtistsAlbumsAppearancesAndSongs()
    {
        string directory = Directory.CreateTempSubdirectory().FullName;
        try
        {
            var artists = new ArtistIndex(directory);
            var mira = Guid.Parse("0a000000-0000-0000-0000-000000000000");
            await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => artists.ReadAsync(mira, new()));

            const string schema = """
                CREATE TABLE credit (id INTEGER PRIMARY KEY, name TEXT NOT NULL);
                CREATE TABLE album_type (id INTEGER PRIMARY KEY, name TEXT NOT NULL);
                CREATE TABLE album (rank INTEGER PRIMARY KEY, title TEXT NOT NULL, credit INT NOT NULL, date INT, type INT, secondary TEXT,
                    bootleg INT NOT NULL, min_tracks INT, max_tracks INT, listeners INT NOT NULL, mbid BLOB NOT NULL, cover_release BLOB, cover_image INT, deezer INT);
                CREATE TABLE artist (rank INTEGER PRIMARY KEY, name TEXT NOT NULL, comment TEXT, listeners INT NOT NULL, mbid BLOB, deezer INT);
                CREATE TABLE track (rank INTEGER PRIMARY KEY, title TEXT NOT NULL, credit INT NOT NULL, date INT, album INT, length INT, shorter INT, longer INT, listeners INT NOT NULL);
                INSERT INTO credit VALUES (1, 'Mira'), (2, 'Various Artists'), (3, 'Someone Else'), (5, 'Mira feat. Someone Else'), (6, 'Mira & Someone Else');
                INSERT INTO album_type VALUES (1, 'Album'), (2, 'EP'), (3, 'Single');
                """;
            Execute(Path.Combine(directory, "index.db"), schema + """
                INSERT INTO artist VALUES (1, 'Mira', NULL, 900, NULL, NULL);
                INSERT INTO album (rank, title, credit, date, type, secondary, bootleg, min_tracks, max_tracks, listeners, mbid) VALUES
                    (1, 'Own Album', 1, 20100000, 1, NULL, 0, 10, 12, 500, x'01000000000000000000000000000000'), (2, 'Own Live', 1, 20120000, 1, 'Live', 0, 9, 9, 400, x'02000000000000000000000000000000'),
                    (3, 'Sampler', 2, 20180000, 1, 'Compilation', 0, 20, 20, 50, x'03000000000000000000000000000000'), (4, 'Reworks', 3, 20140000, 1, NULL, 0, 8, 8, 40, x'04000000000000000000000000000000');
                INSERT INTO track (rank, title, credit, date, album, length, listeners) VALUES
                    (1, 'Song', 1, 20100000, 1, 200, 100), (2, 'Rare', 1, 20180000, 3, NULL, 10), (3, 'Song (Someone Else remix)', 1, 20140000, 4, 300, 5),
                    (4, 'Rare (feat. Someone Else)', 6, 20180000, 3, NULL, 9), (5, 'Song', 5, 20180000, 3, 200, 8), (6, 'Söng!', 1, 20140000, 4, 200, 7);
                """);
            Execute(Path.Combine(directory, "long-tail.db"), schema + """
                INSERT INTO album (rank, title, credit, type, secondary, bootleg, listeners, mbid) VALUES (1, 'Obscure EP', 1, 2, NULL, 0, 0, x'05000000000000000000000000000000');
                INSERT INTO track (rank, title, credit, album, listeners) VALUES (1, 'Deep Cut', 1, 1, 0);
                """);
            // A reference is twice the rank in index.db, or twice the rank in long-tail.db plus one.
            Execute(Path.Combine(directory, "relations.db"), """
                CREATE TABLE base (file INTEGER PRIMARY KEY, artists INT NOT NULL, albums INT NOT NULL, tracks INT NOT NULL);
                CREATE TABLE artist (mbid BLOB PRIMARY KEY, ref INT NOT NULL) WITHOUT ROWID;
                CREATE TABLE artist_album (artist INT NOT NULL, album INT NOT NULL, PRIMARY KEY (artist, album)) WITHOUT ROWID;
                CREATE TABLE artist_track (artist INT NOT NULL, track INT NOT NULL, PRIMARY KEY (artist, track)) WITHOUT ROWID;
                INSERT INTO base VALUES (0, 1, 4, 6), (1, 0, 1, 1);
                INSERT INTO artist VALUES (x'0a000000000000000000000000000000', 2);
                INSERT INTO artist_album VALUES (2, 2), (2, 4), (2, 3);
                INSERT INTO artist_track VALUES (2, 2), (2, 4), (2, 6), (2, 8), (2, 10), (2, 12), (2, 3);
                """);

            Assert.IsNull(await artists.ReadAsync(Guid.NewGuid(), new()));
            var albums = await artists.ReadAsync(mira, new());
            Assert.AreEqual("Mira", albums!.Name);
            CollectionAssert.AreEqual(new[] { new Core.Extractors.CatalogueAlbum("Mira", "Own Album", 20100000, 10, 12), new Core.Extractors.CatalogueAlbum("Mira", "Obscure EP", null, null, null) },
                albums.Albums.ToArray(), "The artist's studio albums and EPs from both files, best known first.");
            CollectionAssert.AreEqual(new[] { "Own Album", "Sampler", "Obscure EP" },
                (await artists.ReadAsync(mira, new(ArtistAppearances.Releases)))!.Albums.Select(album => album.Title).ToArray(),
                "An appearance is the release of a song found on none of the artist's own, but not of someone else's remix.");
            Assert.IsNull((await artists.ReadAsync(mira, new(ArtistAppearances.Releases)))!.Albums[1].Artist, "A various artists release is searched by its title.");
            var appearances = await artists.ReadAsync(mira, new(ArtistAppearances.Songs));
            CollectionAssert.AreEqual(albums.Albums.ToArray(), appearances!.Albums.ToArray());
            Assert.AreEqual(("Rare", "Sampler"), appearances.Tracks.Select(track => (track.Title, track.Album)).Single(), "Only the song, not the release it is on, and once however it is spelled.");

            // What came out since the base was built names its artists itself, also one the base has never heard of.
            var nova = Guid.Parse("0b000000-0000-0000-0000-000000000000");
            Execute(Path.Combine(directory, "recent.db"), schema + """
                INSERT INTO credit VALUES (4, 'Nova');
                INSERT INTO artist VALUES (1, 'Nova', NULL, 0, x'0b000000000000000000000000000000', NULL);
                INSERT INTO album (rank, title, credit, date, type, secondary, bootleg, listeners, mbid) VALUES
                    (1, 'New Album', 1, 20260114, 1, NULL, 0, 900, x'06000000000000000000000000000000'), (2, 'Debut', 4, 20260000, 1, NULL, 0, 0, x'07000000000000000000000000000000'),
                    (3, 'Newest Album', 1, 20260302, 1, NULL, 0, 900, x'08000000000000000000000000000000'), (4, 'Mixtape', 1, 20250000, 1, 'Mixtape/Street', 0, 900, x'09000000000000000000000000000000'),
                    (5, 'Single', 1, 20240000, 3, NULL, 0, 900, x'10000000000000000000000000000000'), (6, 'Single Remixed', 1, 20230000, 3, 'Remix', 0, 900, x'11000000000000000000000000000000'),
                    (7, 'Album Remixed', 1, 20220000, 1, 'Remix', 0, 900, x'12000000000000000000000000000000'), (8, 'Interview', 1, 20210000, 1, 'Interview', 0, 900, x'13000000000000000000000000000000'),
                    (9, 'Bootleg', 1, 20200000, 1, NULL, 1, 900, x'14000000000000000000000000000000'), (10, 'Own Album', 1, 20110000, 3, NULL, 0, 900, x'15000000000000000000000000000000'),
                    (11, 'Single', 1, 20190000, 1, 'Live', 0, 900, x'16000000000000000000000000000000'),
                    (12, 'Guest Single', 3, 20170000, 3, NULL, 0, 900, x'17000000000000000000000000000000');
                INSERT INTO track (rank, title, credit, date, album, listeners) VALUES (1, 'New Song', 1, 20260114, 1, 900), (2, 'Newest Song', 1, 20260302, 3, 900), (3, 'Guest Verse', 1, 20170000, 12, 900);
                CREATE TABLE artist_album (artist BLOB NOT NULL, album INT NOT NULL, PRIMARY KEY (artist, album)) WITHOUT ROWID;
                CREATE TABLE artist_track (artist BLOB NOT NULL, track INT NOT NULL, PRIMARY KEY (artist, track)) WITHOUT ROWID;
                INSERT INTO artist_album VALUES (x'0a000000000000000000000000000000', 1), (x'0b000000000000000000000000000000', 2), (x'0a000000000000000000000000000000', 3),
                    (x'0a000000000000000000000000000000', 4), (x'0a000000000000000000000000000000', 5), (x'0a000000000000000000000000000000', 6), (x'0a000000000000000000000000000000', 7),
                    (x'0a000000000000000000000000000000', 8), (x'0a000000000000000000000000000000', 9), (x'0a000000000000000000000000000000', 10), (x'0a000000000000000000000000000000', 11);
                INSERT INTO artist_track VALUES (x'0a000000000000000000000000000000', 1), (x'0a000000000000000000000000000000', 2), (x'0a000000000000000000000000000000', 3);
                """);
            CollectionAssert.AreEqual(new[] { "Own Album", "Obscure EP", "Newest Album", "New Album", "Mixtape", "Single" },
                (await artists.ReadAsync(mira, new()))!.Albums.Select(album => album.Title).ToArray(),
                "New releases carry the artist's listeners, not their own, so they follow the rest, newest first.");
            async Task<List<Job>> Import(Core.Settings.ExtractionSettings settings)
                => ((JobList)await new Core.Extractors.MusicBrainzExtractor().ExtractAsync($"https://musicbrainz.org/artist/{mira}",
                    settings, Core.Extractors.ExtractorContext.Recording([], artists))).Jobs.ToList();
            CollectionAssert.AreEqual(new[] { "Newest Album", "New Album", "Mixtape", "Single", "Own Album", "Obscure EP" },
                (await Import(new())).Cast<AlbumJob>().Select(job => job.Query.Album).ToArray(), "An artist's albums are downloaded newest first, undated last.");
            CollectionAssert.AreEqual(new[] { "Newest Album", "New Album", "Mixtape", "Single", "Sampler", "Guest Single", "Own Album", "Obscure EP" },
                (await Import(new() { Appearances = ArtistAppearances.Releases })).Cast<AlbumJob>().Select(job => job.Query.Album).ToArray(), "Appearances are sorted in among them.");
            async Task<string> Of(params ArtistReleaseType[] types)
                => string.Join(", ", (await Import(new() { ReleaseTypes = [.. types] })).Cast<AlbumJob>().Select(job => job.Query.Album));
            Assert.AreEqual("Single, Own Album", await Of(ArtistReleaseType.Singles));
            Assert.AreEqual("Newest Album, New Album, Mixtape, Single, Own Album", await Of(ArtistReleaseType.Albums, ArtistReleaseType.Singles),
                "The single of a title track does not take its album's place.");
            Assert.AreEqual("Newest Album, New Album, Mixtape, Album Remixed, Own Album", await Of(ArtistReleaseType.Albums, ArtistReleaseType.Remixes),
                "A release needs its format chosen as well as its kind.");
            Assert.AreEqual("Newest Album, New Album, Mixtape, Single Remixed, Album Remixed, Interview, Single, Own Live, Own Album, Obscure EP",
                await Of(ArtistReleaseType.All), "Everything official, and the live album rather than the single it shares its name with.");
            CollectionAssert.AreEqual(new[] { "Single", "Sampler", "Guest Single", "Own Album" },
                (await Import(new() { ReleaseTypes = [ArtistReleaseType.Singles], Appearances = ArtistAppearances.Releases })).Cast<AlbumJob>().Select(job => job.Query.Album).ToArray(),
                "Someone else's compilation appears whatever formats are chosen.");
            await Assert.ThrowsExactlyAsync<ArgumentException>(() => Of(ArtistReleaseType.Remixes));
            CollectionAssert.AreEqual(new[] { "Newest Album", "New Album", "Mixtape", "Rare", "Guest Verse", "Own Album" },
                (await Import(new() { ReleaseTypes = [ArtistReleaseType.Albums], Appearances = ArtistAppearances.Songs })).Select(job => job is SongJob song ? song.Query.Title : ((AlbumJob)job).Query.Album).ToArray(),
                "Songs are sorted in among the albums, whatever the format they came out in.");
            Assert.IsTrue((await Import(new() { RequestedMode = ExtractionMode.Song })).All(job => job is AlbumJob), "Song mode is for text: an artist stays releases.");
            Assert.AreEqual("Debut", (await artists.ReadAsync(nova, new()))!.Albums.Single().Title);

            Execute(Path.Combine(directory, "relations.db"), "UPDATE base SET tracks = 9 WHERE file = 0");
            await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => artists.ReadAsync(mira, new()),
                "Relations built for other index files are not followed.");
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(directory, recursive: true);
        }
    }

    private static void Execute(string path, string sql)
    {
        using var connection = new SqliteConnection($"Data Source={path}");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    [TestMethod]
    public async Task InstallsTheChosenIndexKeepsItWhenADownloadFailsAndRemovesItWhenOff()
    {
        string directory = Directory.CreateTempSubdirectory().FullName;
        try
        {
            var github = new FakeReleases();
            github.Publish("2026-12", ("index.db", "standard", "standard v1"u8.ToArray()), ("long-tail.db", "full", "tail v1"u8.ToArray()),
                ("relations.db", "relations", "relations v1"u8.ToArray()));
            var options = Options.Create(new ServerOptions());
            var state = new EngineStateStore();
            var index = new SearchCompletionIndex(options, state, NullLogger<SearchCompletionIndex>.Instance, directory, github);
            SearchCompletionsStateDto? Current() => state.GetDaemonSnapshot().Daemon!.SearchCompletions;

            await index.SyncAsync(CancellationToken.None);
            Assert.AreEqual(0, github.Requests, "Nothing is downloaded before an index is chosen.");
            Assert.IsNull(index.GetStatus());
            Assert.AreEqual(new SearchCompletionsStateDto(false, null, false), Current());

            options.Value.WebUi = options.Value.WebUi with { SearchCompletionIndex = "full" };
            await index.SyncAsync(CancellationToken.None);
            Assert.AreEqual("standard v1", File.ReadAllText(Path.Combine(directory, "index.db")));
            Assert.AreEqual("tail v1", File.ReadAllText(Path.Combine(directory, "long-tail.db")));
            Assert.IsFalse(File.Exists(Path.Combine(directory, "relations.db")), "Relations are downloaded only when asked for.");
            Assert.AreEqual(new SearchCompletionsStateDto(false, "full", true), Current());
            Assert.AreEqual(new SearchIndexStatusDto("full", "2026-12", null, "standard v1".Length + "tail v1".Length),
                index.GetStatus());

            // A newer release whose file arrives damaged: the installed index stays, and the failure shows.
            github.Publish("2027-01", ("index.db", "standard", "standard v2"u8.ToArray()), ("long-tail.db", "full", "tail v1"u8.ToArray()));
            github.Damage("2027-01/index.db.br");
            await index.SyncAsync(CancellationToken.None);
            Assert.AreEqual("standard v1", File.ReadAllText(Path.Combine(directory, "index.db")));
            Assert.IsNotNull(Current()!.Download?.Error);
            Assert.IsFalse(File.Exists(Path.Combine(directory, "index.db.part")));

            github.Publish("2027-01", ("index.db", "standard", "standard v2"u8.ToArray()), ("long-tail.db", "full", "tail v1"u8.ToArray()));
            options.Value.WebUi = options.Value.WebUi with { SearchCompletionIndex = "standard" };
            await index.SyncAsync(CancellationToken.None);
            Assert.AreEqual("standard v2", File.ReadAllText(Path.Combine(directory, "index.db")));
            Assert.IsFalse(File.Exists(Path.Combine(directory, "long-tail.db")), "The standard index drops the long tail.");
            Assert.AreEqual(new SearchCompletionsStateDto(false, "standard", true), Current());

            // A release of new releases adds their file; the unchanged base is not downloaded again.
            github.Publish("2027-02", ("index.db", "standard", "standard v2"u8.ToArray()), ("recent.db", "standard", "recent v1"u8.ToArray()));
            int requests = github.Requests;
            await index.SyncAsync(CancellationToken.None);
            Assert.AreEqual("recent v1", File.ReadAllText(Path.Combine(directory, "recent.db")));
            Assert.AreEqual(2, github.Requests - requests, "Only the manifest and the new file are downloaded.");
            Assert.AreEqual(("standard", "2027-02"), (index.GetStatus()!.Index, index.GetStatus()!.RecentRelease));

            // Relations bring the full index with them. Suggestions have it before the relations arrive, and do not fail with them.
            github.Publish("2027-02", ("index.db", "standard", "standard v2"u8.ToArray()), ("long-tail.db", "full", "tail v1"u8.ToArray()),
                ("relations.db", "relations", "relations v1"u8.ToArray()));
            github.Damage("2027-02/relations.db.br");
            options.Value.IndexRelations = true;
            await index.SyncAsync(CancellationToken.None);
            Assert.AreEqual("full", index.GetStatus()!.Index);
            Assert.AreEqual(new SearchCompletionsStateDto(false, "full", true), Current());
            Assert.IsNotNull(state.GetDaemonSnapshot().Daemon!.IndexRelations!.Download?.Error);

            // They are kept also while suggestions are off.
            github.Publish("2027-02", ("index.db", "standard", "standard v2"u8.ToArray()), ("long-tail.db", "full", "tail v1"u8.ToArray()),
                ("relations.db", "relations", "relations v1"u8.ToArray()));
            options.Value.WebUi = options.Value.WebUi with { SearchCompletions = false };
            await index.SyncAsync(CancellationToken.None);
            Assert.IsTrue(File.Exists(Path.Combine(directory, "long-tail.db")) && File.Exists(Path.Combine(directory, "relations.db")));
            Assert.IsFalse(File.Exists(Path.Combine(directory, "recent.db")), "A file the release no longer has is removed.");
            Assert.IsTrue(state.GetDaemonSnapshot().Daemon!.IndexRelations!.Ready);

            // A release replaces its files together: while one of them fails, none of the old ones gives way.
            github.Publish("2027-03", ("index.db", "standard", "standard v3"u8.ToArray()), ("long-tail.db", "full", "tail v2"u8.ToArray()),
                ("relations.db", "relations", "relations v2"u8.ToArray()));
            github.Damage("2027-03/relations.db.br");
            await index.SyncAsync(CancellationToken.None);
            Assert.AreEqual("standard v2", File.ReadAllText(Path.Combine(directory, "index.db")));
            Assert.AreEqual(0, Directory.GetFiles(directory, "*.part").Length);
            Assert.IsTrue(state.GetDaemonSnapshot().Daemon!.IndexRelations!.Ready, "The relations still match the files they were installed with.");

            // Files on disk that were not installed as a set, as after a swap cut short, are not ready relations.
            File.Delete(Path.Combine(directory, "installed.json"));
            await index.SyncAsync(CancellationToken.None);
            Assert.IsFalse(state.GetDaemonSnapshot().Daemon!.IndexRelations!.Ready);
            github.Publish("2027-03", ("index.db", "standard", "standard v3"u8.ToArray()), ("long-tail.db", "full", "tail v2"u8.ToArray()),
                ("relations.db", "relations", "relations v2"u8.ToArray()));
            await index.SyncAsync(CancellationToken.None);
            Assert.AreEqual("standard v3", File.ReadAllText(Path.Combine(directory, "index.db")));
            Assert.AreEqual("relations v2", File.ReadAllText(Path.Combine(directory, "relations.db")));
            Assert.IsTrue(state.GetDaemonSnapshot().Daemon!.IndexRelations!.Ready);

            // Suggestions turned on while relations keep the index show at once: there are no files to wait for.
            var previous = new ServerOptions { WebUi = options.Value.WebUi, IndexRelations = true };
            options.Value.WebUi = options.Value.WebUi with { SearchCompletions = true };
            index.OptionsChanged(previous, options.Value);
            Assert.AreEqual(new SearchCompletionsStateDto(false, "full", true), Current());
            options.Value.WebUi = previous.WebUi;

            options.Value.IndexRelations = false;
            await index.SyncAsync(CancellationToken.None);
            Assert.IsFalse(File.Exists(Path.Combine(directory, "index.db")) || File.Exists(Path.Combine(directory, "recent.db")),
                "Turning suggestions off frees the disk.");
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    // GitHub release downloads: the latest manifest and each release's compressed files.
    private sealed class FakeReleases : HttpMessageHandler
    {
        private readonly Dictionary<string, byte[]> assets = [];
        private string manifest = "";
        public int Requests { get; private set; }

        public void Publish(string version, params (string Name, string Index, byte[] Content)[] files)
        {
            var entries = new List<object>();
            foreach (var (name, index, content) in files)
            {
                using var packed = new MemoryStream();
                using (var brotli = new BrotliStream(packed, CompressionLevel.Fastest, leaveOpen: true))
                    brotli.Write(content);
                assets[$"{version}/{name}.br"] = packed.ToArray();
                entries.Add(new { name, index, release = version, asset = $"{name}.br", downloadBytes = packed.Length, diskBytes = content.Length,
                    sha256 = Convert.ToHexStringLower(SHA256.HashData(content)) });
            }
            manifest = JsonSerializer.Serialize(new { version, files = entries });
        }

        public void Damage(string key)
        {
            using var packed = new MemoryStream();
            using (var brotli = new BrotliStream(packed, CompressionLevel.Fastest, leaveOpen: true))
                brotli.Write("damaged"u8);
            assets[key] = packed.ToArray();
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests++;
            string path = request.RequestUri!.AbsolutePath;
            byte[]? body = path.EndsWith($"/latest/download/manifest-{SearchCompletionIndex.Format}.json", StringComparison.Ordinal)
                ? System.Text.Encoding.UTF8.GetBytes(manifest)
                : assets.GetValueOrDefault(path[(path.IndexOf("/download/", StringComparison.Ordinal) + "/download/".Length)..]);
            return Task.FromResult(body is null
                ? new HttpResponseMessage(HttpStatusCode.NotFound)
                : new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(body) });
        }
    }

    // A table of the built layout, numbers being track counts or a length's shortening and lengthening.
    private static void CreateIndex(string path, string table,
        params (string Artist, string Title, long Listeners, int First, int Second)[] rows)
    {
        using var connection = new SqliteConnection($"Data Source={path}");
        connection.Open();
        using var command = connection.CreateCommand();
        string numbers = table == "album" ? "min_tracks, max_tracks" : "shorter, longer";
        string albumColumns = table == "album" ? ", type INT, secondary TEXT, bootleg INT NOT NULL DEFAULT 0, mbid BLOB, deezer INT, cover_release BLOB, cover_image INT" : ", album INT";
        command.CommandText = $"""
            CREATE TABLE credit (id INTEGER PRIMARY KEY, name TEXT);
            CREATE TABLE album_type (id INTEGER PRIMARY KEY, name TEXT);
            {(table == "album" ? "" : "CREATE TABLE album (rank INTEGER PRIMARY KEY, title TEXT, credit INT, min_tracks INT, max_tracks INT, mbid BLOB, deezer INT, cover_release BLOB, cover_image INT);")}
            CREATE TABLE {table} (rank INTEGER PRIMARY KEY, title TEXT, credit INT, date INT, length INT, {numbers}, listeners INT{albumColumns});
            CREATE VIRTUAL TABLE {table}_fts USING fts5(text, content='', tokenize='unicode61 remove_diacritics 2', detail=none);
            """;
        command.ExecuteNonQuery();
        foreach (var (artist, title, listeners, first, second) in rows)
        {
            command.CommandText = $"""
                INSERT INTO credit (name) VALUES ($artist);
                INSERT INTO {table} (title, credit, length, {numbers}, listeners) VALUES ($title, last_insert_rowid(), 200, $first, $second, $listeners);
                INSERT INTO {table}_fts (rowid, text) VALUES (last_insert_rowid(), $text);
                """;
            command.Parameters.Clear();
            command.Parameters.AddWithValue("$title", title);
            command.Parameters.AddWithValue("$artist", artist);
            command.Parameters.AddWithValue("$listeners", listeners);
            command.Parameters.AddWithValue("$first", first);
            command.Parameters.AddWithValue("$second", second);
            command.Parameters.AddWithValue("$text", SearchCompletionText.IndexText($"{artist} {title}"));
            command.ExecuteNonQuery();
        }
    }
}
