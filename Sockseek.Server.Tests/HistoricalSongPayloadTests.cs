using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Sockseek.Persistence.Read;
using Sockseek.Api;
using Sockseek.Core;
using Sockseek.Core.Snapshots;
using Sockseek.Persistence;
using Sockseek.Persistence.Sqlite;
using Sockseek.Server.Persistence;

namespace Sockseek.Server.Tests;

[TestClass]
public sealed class HistoricalSongPayloadTests
{
    // Stored payloads are read strictly, so a member added to a persisted record
    // needs a migration. These rows have the shape written before the search
    // settings gained PreferCommonTrackCount.
    [TestMethod]
    public async Task PayloadsStoredBeforeASearchSettingWasAddedAreReadableAfterMigration()
    {
        const string storedSettings = """
            {"NecessaryFile":{"LengthTolerance":null,"MinBitrate":null,"MaxBitrate":null,"MinSampleRate":null,"MaxSampleRate":null,"MinBitDepth":null,"MaxBitDepth":null,"StrictTitle":false,"StrictArtist":false,"StrictAlbum":false,"Formats":[],"BannedUsers":[],"AllowedUsers":[],"AcceptNoLength":true,"AcceptMissingProps":true},"PreferredFile":{"LengthTolerance":null,"MinBitrate":null,"MaxBitrate":null,"MinSampleRate":null,"MaxSampleRate":null,"MinBitDepth":null,"MaxBitDepth":null,"StrictTitle":false,"StrictArtist":false,"StrictAlbum":false,"Formats":[],"BannedUsers":[],"AllowedUsers":[],"AcceptNoLength":true,"AcceptMissingProps":true},"NecessaryFolder":{"MinTrackCount":null,"MaxTrackCount":null,"RequiredTrackTitles":[]},"PreferredFolder":{"MinTrackCount":null,"MaxTrackCount":null,"RequiredTrackTitles":[]},"StrictAlbumQuality":false,"DownrankOn":1,"IgnoreOn":2,"MinGroupShares":2,"GroupLengthTolerance":3}
            """;
        string storedPayload = """{"QueryText":"query","DefaultFileProjection":null,"DefaultFolderProjection":null,"ResultCount":7,"Revision":9,"IsComplete":true,"Definition":{"SchemaVersion":1,"Baseline":"Generic","DefaultProjection":"GenericFile","NetworkQuery":"query","FileQuery":{"Artist":"","Title":"query","Album":"","Uri":"","Length":-1,"ArtistMaybeWrong":false},"AlbumQuery":null,"IncludeFullFileResults":false,"ProjectionSettings":"""
            + storedSettings.Trim() + ""","GroupResults":false}}""";
        // A specification holds a definition for the search and for commands at any depth.
        const string storedSpecification = """{"search":{"projectionSettings":{"strictAlbumQuality":false}},"command":{"searchDefinition":{"projectionSettings":{"strictAlbumQuality":false}},"children":[{"searchDefinition":{"projectionSettings":{"strictAlbumQuality":false}}}]}}""";
        // Some stored payloads separate members with spaces.
        string spacedPayload = storedPayload.Replace("\":", "\": ").Replace(",\"", ", \"");
        string currentPayload = storedPayload.Replace("\"ProjectionSettings\":{", "\"ProjectionSettings\":{\"PreferCommonTrackCount\":true,");

        string directory = Directory.CreateTempSubdirectory("sockseek-payload-migration-").FullName;
        var options = new SockseekSqliteOptions(Path.Combine(directory, "sockseek.db"));
        var factory = new SockseekDbContextFactory(SockseekDbContextOptions.Create(options));
        try
        {
            using var owner = SqliteDatabaseOwner.Acquire(options);
            await using var context = await factory.CreateDbContextAsync();
            await context.Database.MigrateAsync("20261124120000_TransferPhase");
            await context.Database.OpenConnectionAsync();
            await context.Database.ExecuteSqlRawAsync("PRAGMA foreign_keys = OFF;");
            int displayId = 0;
            foreach (var (id, payload) in new[] { ("stored", storedPayload), ("spaced", spacedPayload), ("current", currentPayload) })
                await context.Database.ExecuteSqlAsync($"""
                    INSERT INTO jobs (id, workflow_id, semantic_role, last_runtime_id, last_sequence, display_id, kind,
                        lifecycle_state, activity_phase, terminal_outcome, skip_reason, cancellation_source, failure_reason,
                        created_at_utc, updated_at_utc, completed_at_utc, revision, payload_schema_version, payload_json, print_option,
                        applied_profiles_json)
                    VALUES ({id}, {id}, 'UserRoot', 'runtime', 1, {++displayId}, 'Search', 'Terminal', 'None', 'Succeeded', 'None', 'None',
                        'None', 0, 0, 0, 1, 1, {payload}, 0, '[]');
                    """);
            await context.Database.ExecuteSqlAsync(
                $"INSERT INTO submission_specifications (submission_id, specification_json) VALUES ('submission', {storedSpecification});");

            await context.Database.MigrateAsync();

            foreach (var (id, expected) in new[] { ("stored", false), ("spaced", false), ("current", true) })
            {
                string json = await context.Database.SqlQuery<string>($"SELECT payload_json AS Value FROM jobs WHERE id = {id}").SingleAsync();
                var payload = (SearchJobSnapshotPayload)RetainedJobPayloadCodec.Read(
                    RetainedJobFixture.Create("Search") with { PayloadJson = json })!;
                Assert.AreEqual(expected, payload.Definition!.ProjectionSettings.PreferCommonTrackCount, id);
            }
            string specification = await context.Database.SqlQuery<string>(
                $"SELECT specification_json AS Value FROM submission_specifications").SingleAsync();
            Assert.AreEqual(3, specification.Split("\"preferCommonTrackCount\":false").Length - 1);
        }
        finally
        {
            global::Tests.TestDatabase.ClearPool(factory);
            Directory.Delete(directory, recursive: true);
        }
    }

    // Settings retained in a specification are a JSON string. Migrations that rewrite
    // them run on the daemon's SQLite, which must keep them a string; this rewrites the
    // skip settings into a list of folders and drops the album art settings.
    [TestMethod]
    public async Task SpecificationsStoredWithOldSkipAndAlbumArtSettingsAreReadableAfterMigration()
    {
        var settings = new Sockseek.Core.Settings.DownloadSettings();
        settings.Output.ParentDir = "/downloads";
        string current = Sockseek.Core.Planning.SubmissionSpecificationCodec.Serialize(
            Sockseek.Core.Planning.SubmissionSpecification.Create(new Sockseek.Core.Jobs.AlbumJob(new() { Album = "Album" }), settings));
        var specification = System.Text.Json.Nodes.JsonNode.Parse(current)!;
        var retained = System.Text.Json.Nodes.JsonNode.Parse(specification["effectiveSettingsJson"]!.ToJsonString())!;
        retained["skip"] = System.Text.Json.Nodes.JsonNode.Parse("""
            {"skipExisting":true,"skipNotFound":false,"skipMode":"Name","skipMusicDir":"/library","skipModeMusicDir":"Tag","skipCheckCond":false,"skipCheckPrefCond":true}
            """);
        retained["output"]!["albumArtOption"] = "Default";
        retained["output"]!["albumArtOnly"] = false;
        specification["effectiveSettingsJson"] = retained.ToJsonString();

        string directory = Directory.CreateTempSubdirectory("sockseek-specification-migration-").FullName;
        var options = new SockseekSqliteOptions(Path.Combine(directory, "sockseek.db"));
        var factory = new SockseekDbContextFactory(SockseekDbContextOptions.Create(options));
        try
        {
            using var owner = SqliteDatabaseOwner.Acquire(options);
            await using var context = await factory.CreateDbContextAsync();
            await context.Database.MigrateAsync("20261206120000_DesperateSearchIsFallbackLevelThree");
            await context.Database.OpenConnectionAsync();
            await context.Database.ExecuteSqlRawAsync("PRAGMA foreign_keys = OFF;");
            string stored = specification.ToJsonString();
            await context.Database.ExecuteSqlAsync(
                $"INSERT INTO submission_specifications (submission_id, specification_json) VALUES ('submission', {stored});");

            await context.Database.MigrateAsync();

            string migrated = await context.Database.SqlQuery<string>(
                $"SELECT specification_json AS Value FROM submission_specifications").SingleAsync();
            var restored = Sockseek.Core.Planning.SubmissionSpecificationCodec.Deserialize(migrated).MaterializeSettings();
            CollectionAssert.AreEqual(new[] { "/library", "/downloads" }, restored.Skip.SkipMusicDirs);
            Assert.AreEqual(SkipMatch.Tag, restored.Skip.SkipMatch);
            Assert.AreEqual(SkipCheck.Preferred, restored.Skip.SkipCheck);
        }
        finally
        {
            global::Tests.TestDatabase.ClearPool(factory);
            Directory.Delete(directory, recursive: true);
        }
    }

    // A folder interrupted by an unclean shutdown is recounted from its members'
    // retained outcomes, with the live folder's progress rules.
    [TestMethod]
    public void InterruptedFolderIsRecountedFromItsMembers()
    {
        var target = new Sockseek.Core.Models.PeerFileTarget(new("Peer", @"Disc\track.flac"), 100, ".flac");
        PersistedJob Member(string outcome, long bytes, bool reused = false, string lifecycle = "Terminal")
            => RetainedJobFixture.Create("RemoteFile", new RemoteFileJobSnapshotPayload(target,
                new Sockseek.Core.Models.RelativeOutputPath(["track.flac"]), new("/downloads/track.flac", bytes, 100, Reused: reused)))
                with { LifecycleState = lifecycle, TerminalOutcome = outcome, SkipReason = outcome == "Skipped" ? "AlreadyExists" : "None" };
        var folder = RetainedJobFixture.Create("RemoteDirectory", new RemoteDirectoryExecutionPayload(
            RemoteDirectorySourceSnapshotKind.Resolved, null, "Peer", "Disc", "Disc",
            new DirectoryDownloadStateSnapshot("transferring", 2, "/downloads", 4, 1, 1, 0, 100, 400, 0)));
        PersistedJob[] members = [Member("Succeeded", 100), Member("Skipped", 0), Member("Failed", 20), Member("Succeeded", 0, reused: true)];

        string? recounted = InterruptedDirectoryRecovery.Recount(new(folder, 400, 1, members), NullLogger.Instance);

        var state = ((RemoteDirectoryExecutionPayload)RetainedJobPayloadCodec.Read(folder with { PayloadJson = recounted })!).Directory;
        Assert.AreEqual(2, state.AttemptNumber);
        Assert.AreEqual((4, 4, 3, 1), (state.FileCount, state.TerminalFileCount, state.SuccessfulFileCount, state.FailedFileCount));
        Assert.AreEqual((1, 1, 1), (state.DownloadedFileCount, state.SkippedFileCount, state.ReusedFileCount));
        Assert.AreEqual((120L, 400L, 1), (state.BytesTransferred, state.TotalKnownBytes, state.UnknownFileSizeCount));
        Assert.AreEqual(0.8, state.Progress!.Value, 0.00001);
        Assert.IsNull(InterruptedDirectoryRecovery.Recount(
            new(folder, 400, 1, [.. members[..3], Member("None", 50, lifecycle: "Running")]), NullLogger.Instance),
            "A folder with an unfinished member keeps its saved progress.");
    }

    // Non-audio files were stored as songs, such as an album's cover. They become
    // remote files of the same peer file; audio stays a song.
    [TestMethod]
    public async Task NonAudioFilesStoredAsSongsAreRemoteFilesAfterMigration()
    {
        SongJobSnapshotPayload Stored(string filename) => new(new("Artist", "Title", "Album", null, null, false), 1,
            new FileCandidateSnapshot("Peer", filename, new("Peer", true, 1000), 2048, null, 24, null, null, ""),
            null, SongDownloadSource.Soulseek, new("/downloads/Album/x", 2048, 2048), null);
        string cover = RetainedJobPayloadCodec.Capture(Stored(@"Music\Album\Cover.JPG")).Value!;
        string track = RetainedJobPayloadCodec.Capture(Stored(@"Music\Album\01. Title.FLAC")).Value!;
        // A file hand-picked from a music search holds its exact target.
        var pickedTarget = new Sockseek.Core.Models.PeerFileTarget(new("Peer", @"Shared/notes.txt"), 64, "txt");
        string picked = RetainedJobPayloadCodec.Capture(Stored(@"Shared/notes.txt") with { ExactTarget = pickedTarget }).Value!;

        string directory = Directory.CreateTempSubdirectory("sockseek-album-file-migration-").FullName;
        var options = new SockseekSqliteOptions(Path.Combine(directory, "sockseek.db"));
        var factory = new SockseekDbContextFactory(SockseekDbContextOptions.Create(options));
        try
        {
            using var owner = SqliteDatabaseOwner.Acquire(options);
            await using var context = await factory.CreateDbContextAsync();
            await context.Database.MigrateAsync("20261206150000_DirectoriesHaveOnlyPlannedFiles");
            await context.Database.OpenConnectionAsync();
            await context.Database.ExecuteSqlRawAsync("PRAGMA foreign_keys = OFF;");
            int displayId = 0;
            foreach (var (id, parent, kind, payload) in new[]
                { ("album", (string?)null, "Album", (string?)null), ("cover", "album", "Song", cover), ("track", "album", "Song", track),
                    ("picked", null, "Song", picked) })
                await context.Database.ExecuteSqlAsync($"""
                    INSERT INTO jobs (id, workflow_id, semantic_role, parent_job_id, last_runtime_id, last_sequence, display_id, kind,
                        lifecycle_state, activity_phase, terminal_outcome, skip_reason, cancellation_source, failure_reason,
                        item_name, created_at_utc, updated_at_utc, completed_at_utc, revision, payload_schema_version, payload_json,
                        print_option, applied_profiles_json)
                    VALUES ({id}, 'workflow', 'ExecutionChild', {parent}, 'runtime', 1, {++displayId}, {kind}, 'Terminal', 'None',
                        'Succeeded', 'None', 'None', 'None', 'Artist — Title', 0, 0, 0, 1, 1, {payload}, 0, '[]');
                    """);

            await context.Database.MigrateAsync();

            var rows = await context.Database.SqlQuery<MigratedJob>(
                $"SELECT id AS Id, kind AS Kind, item_name AS ItemName, payload_json AS PayloadJson FROM jobs WHERE kind <> 'Album'")
                .ToDictionaryAsync(row => row.Id);
            Assert.AreEqual("Song", rows["track"].Kind);
            Assert.IsInstanceOfType<SongJobSnapshotPayload>(RetainedJobPayloadCodec.Read(
                RetainedJobFixture.Create("Song") with { PayloadJson = rows["track"].PayloadJson }));
            Assert.AreEqual("RemoteFile", rows["cover"].Kind);
            Assert.AreEqual("Cover.JPG", rows["cover"].ItemName);
            var file = (RemoteFileJobSnapshotPayload)RetainedJobPayloadCodec.Read(
                RetainedJobFixture.Create("RemoteFile") with { PayloadJson = rows["cover"].PayloadJson })!;
            Assert.AreEqual(new Sockseek.Core.Models.PeerFileIdentity("Peer", @"Music\Album\Cover.JPG"), file.Target.Identity);
            Assert.AreEqual(2048, file.Target.Size);
            Assert.AreEqual(24, file.Target.BitDepth);
            CollectionAssert.AreEqual(new[] { "Cover.JPG" }, file.OutputPath.Components.ToArray());
            Assert.AreEqual("/downloads/Album/x", file.File.DownloadPath);
            Assert.AreEqual("RemoteFile", rows["picked"].Kind);
            var pickedFile = (RemoteFileJobSnapshotPayload)RetainedJobPayloadCodec.Read(
                RetainedJobFixture.Create("RemoteFile") with { PayloadJson = rows["picked"].PayloadJson })!;
            Assert.AreEqual(pickedTarget, pickedFile.Target);
            CollectionAssert.AreEqual(new[] { "notes.txt" }, pickedFile.OutputPath.Components.ToArray());
        }
        finally
        {
            global::Tests.TestDatabase.ClearPool(factory);
            Directory.Delete(directory, recursive: true);
        }
    }

    private sealed record MigratedJob(string Id, string Kind, string? ItemName, string? PayloadJson);

    [TestMethod]
    public void RetainedSongPreservesSelectedIdentityAndUnknownMetadata()
    {
        var song = new SongJobSnapshotPayload(new(null, "Track", null, null, null, false),
            null, null, null, SongDownloadSource.None, new(null, 0, null), null);
        var candidate = new FileCandidateSnapshot("Peer Name", @"Music\Mix CASE.flac",
            new("Peer Name", false, 1_000_000), 128, null, 24, 48000, null, "flac");
        var selected = Read(song with { CandidateCount = 3, ResolvedTarget = candidate });
        Assert.AreEqual("Peer Name", selected.Resolved?.Target.Username);
        Assert.AreEqual(@"Music\Mix CASE.flac", selected.Resolved?.Target.Filename);
        Assert.AreEqual(3, selected.CandidateCount);
        Assert.AreEqual(false, selected.Resolved?.Peer.HasFreeUploadSlot);
        Assert.AreEqual(1_000_000, selected.Resolved?.Peer.UploadSpeed);
        Assert.AreEqual(128L, selected.Resolved?.Target.Size);
        Assert.AreEqual(24, selected.Resolved?.Target.BitDepth);

        var printJob = RetainedJobFixture.Create("Song", song) with { PrintOption = (int)(PrintOption.Results | PrintOption.Full) };
        Assert.AreEqual(ServerPrintOption.Results | ServerPrintOption.Full, HistoricalJobDtoMapper.ToSummary(printJob).Display.PrintOption);
        Assert.AreEqual(PrintOption.Results | PrintOption.Full, HistoricalJobDtoMapper.ReadSnapshot(printJob).PrintOption);

        var unresolved = Read(song);
        Assert.IsNull(unresolved.Resolved?.Target.Username);
        Assert.IsNull(unresolved.Resolved?.Peer.HasFreeUploadSlot);
        Assert.IsNull(unresolved.Resolved?.Target.Size);
        Assert.IsNull(unresolved.CandidateCount);
        Assert.IsNull(unresolved.LastAttemptedFile);

        var attempted = Read(song with
        {
            CandidateCount = 2, File = new(null, 64, 128),
            LastAttemptedCandidate = candidate with { Username = " Peer CASE ", Extension = ".flac",
                BitRate = 320, Peer = new(" Peer CASE ", false, 1000) },
        });
        Assert.IsNull(attempted.Resolved?.Target.Username);
        Assert.IsNull(attempted.ExactTarget);
        Assert.IsNotNull(attempted.LastAttemptedFile);
        Assert.AreEqual(" Peer CASE ", attempted.LastAttemptedFile.Target.Username);
        Assert.AreEqual(@"Music\Mix CASE.flac", attempted.LastAttemptedFile.Target.Filename);
        Assert.AreEqual(24, attempted.LastAttemptedFile.Target.BitDepth);
        Assert.AreEqual(false, attempted.LastAttemptedFile.Peer.HasFreeUploadSlot);
        Assert.AreEqual(1000, attempted.LastAttemptedFile.Peer.UploadSpeed);
        Assert.AreEqual(50d, attempted.File.ProgressPercent);
    }

    [TestMethod]
    public void RetainedGroupPreservesOutcomeCountsAndInvalidRowsDoNotHideNeighbors()
    {
        var job = RetainedJobFixture.Create("SongGroups", new SongGroupsExecutionPayload(new(null, null, null, null, null, false), null, new(7, 7, 5, 2)));
        var payload = (SongGroupsJobPayloadDto)HistoricalJobDtoMapper.ToPayload(job);
        Assert.AreEqual(7, payload.SongCount);
        Assert.AreEqual(7, payload.CompletedSongCount);
        Assert.AreEqual(5, payload.SucceededSongCount);
        Assert.AreEqual(2, payload.FailedSongCount);
        JobSummaryStatsDto stats = HistoricalJobDtoMapper.ToSummary(job).Stats!;
        Assert.AreEqual(7, stats.MemberCount);
        Assert.AreEqual(7, stats.CompletedMemberCount);
        Assert.AreEqual(2, stats.FailedMemberCount);
        var invalid = job with { PayloadJson = "{invalid" };
        var unsupported = job with { PayloadSchemaVersion = RetainedJobPayloadCodec.SchemaVersion + 1 };
        var summaries = new[] { invalid, unsupported, job }.Select(HistoricalJobDtoMapper.ToSummary).ToArray();
        Assert.IsNull(summaries[0].Stats);
        Assert.IsNull(summaries[1].Stats);
        Assert.AreEqual(stats, summaries[2].Stats);
        Assert.ThrowsExactly<System.Text.Json.JsonException>(() => HistoricalJobDtoMapper.ToPayload(invalid));
        Assert.ThrowsExactly<InvalidDataException>(() => HistoricalJobDtoMapper.ToPayload(unsupported));
    }

    private static SongJobPayloadDto Read(SongJobSnapshotPayload payload)
        => (SongJobPayloadDto)HistoricalJobDtoMapper.ToPayload(RetainedJobFixture.Create("Song", payload));

}
