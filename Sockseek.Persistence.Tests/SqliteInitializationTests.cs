using Sockseek.Api;
using Sockseek.Persistence.Write;
using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Sockseek.Persistence;
using Sockseek.Persistence.Entities;
using Sockseek.Persistence.Sqlite;
using Sockseek.Persistence.Runtime;
using Sockseek.Persistence.Read;
using Sockseek.Core.Jobs;
using Sockseek.Core.Planning;
using Sockseek.Core.Settings;

namespace Sockseek.Persistence.Tests;

[TestClass]
public sealed class SqliteInitializationTests
{
    [TestMethod]
    public async Task FeatureReadConnectionsCannotBypassTheWriter()
    {
        await using var database = new TemporaryDatabase();
        await database.Initializer.InitializeAsync();
        var readers = new SockseekDbContextFactory(SockseekDbContextOptions.CreateReadOnly(database.Options));
        await using var context = await readers.CreateDbContextAsync();
        var failure = await Assert.ThrowsExactlyAsync<Microsoft.Data.Sqlite.SqliteException>(
            () => context.Database.ExecuteSqlRawAsync("DELETE FROM runtime_sessions"));
        Assert.AreEqual(8, failure.SqliteErrorCode, "SQLite must enforce the read-only boundary.");

        Guid id = Guid.NewGuid();
        await database.Writes.ExecuteAsync((writer, ct) =>
        {
            writer.RuntimeSessions.Add(new RuntimeSessionEntity { Id = id, Version = "writer" });
            return Task.FromResult(true);
        }, CancellationToken.None);
        Assert.AreEqual(id, (await context.RuntimeSessions.SingleAsync()).Id);

    }

    [TestMethod]
    public async Task RawSearchFactsPreserveExactIdentitiesAndCascadeWithTheirOwner()
    {
        await using var database = new TemporaryDatabase();
        await using var context = await database.Factory.CreateDbContextAsync();
        await context.Database.MigrateAsync();
        Guid runtime = Guid.NewGuid(), job = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;
        context.RuntimeSessions.Add(new RuntimeSessionEntity { Id = runtime, Version = "migration" });
        context.Jobs.Add(JobRow(job, runtime, 1, "Terminal", now, now, "Search"));
        context.SearchJobs.Add(new SearchJobEntity { JobId = job, Revision = 2, ResultCount = 1, LockedFileCount = 1 });
        foreach (int sequence in new[] { 1, 2 })
            await TestPersistenceWriter.SeedSearchResultAsync(context, new SearchResultEntity
        {
            SearchJobId = job, Sequence = sequence, Revision = 2,
            Username = "Péér", RemoteFilename = @"Share\曲\Track.flac", SizeBytes = long.MaxValue,
            BitRate = 320, BitDepth = 24, SampleRate = 96000, DurationSeconds = 123,
            ResponseFileCount = 2, Extension = "flac", UploadSpeed = 1234,
            HasFreeUploadSlot = false, QueueLength = 7,
            ObservedAtUtc = now.ToUnixTimeMilliseconds(), Visibility = sequence == 1 ? "Public" : "Locked",
        });
        await context.SaveChangesAsync();
        context.ChangeTracker.Clear();
        var reader = new SearchHistoryReader(database.Factory);
        string logicalRows = System.Text.Json.JsonSerializer.Serialize(
            await context.SearchResults.AsNoTracking().OrderBy(row => row.Sequence).ToArrayAsync());

        var page = (await reader.GetRawResultsAsync(job, 0, 500))!;
        Assert.AreEqual(2, page.Items.Count);
        Assert.AreEqual(long.MaxValue, page.Items[0].Size);
        Assert.AreEqual("Péér", page.Items[0].Username);
        Assert.AreEqual(@"Share\曲\Track.flac", page.Items[0].Filename);
        Assert.AreEqual(SearchResultVisibility.Public, page.Items[0].Visibility);
        Assert.AreEqual(SearchResultVisibility.Locked, page.Items[1].Visibility);
        Assert.AreEqual(System.Text.Json.JsonSerializer.Serialize(page.Items[0]),
            System.Text.Json.JsonSerializer.Serialize((await reader.GetResultAsync(job, "Péér", @"Share\曲\Track.flac"))!.Result));
        await Assert.ThrowsExactlyAsync<Microsoft.Data.Sqlite.SqliteException>(() =>
            context.Database.ExecuteSqlRawAsync("UPDATE search_observations SET source_sequence = 1 WHERE source_sequence = 2;"));
        await Assert.ThrowsExactlyAsync<Microsoft.Data.Sqlite.SqliteException>(() =>
            context.Database.ExecuteSqlRawAsync("UPDATE search_observations SET visibility = 'Public' WHERE source_sequence = 2;"));
        Assert.AreEqual(logicalRows, System.Text.Json.JsonSerializer.Serialize(
            await context.SearchResults.AsNoTracking().OrderBy(row => row.Sequence).ToArrayAsync()));
        await context.Database.OpenConnectionAsync();
        Assert.AreEqual("ok", Scalar(context, "PRAGMA integrity_check;"));
        Assert.AreEqual(0, QueryStrings(context, "PRAGMA foreign_key_check;").Count);
        await context.Database.ExecuteSqlRawAsync("DELETE FROM search_jobs;");
        Assert.AreEqual(0, await context.SearchResults.CountAsync());
        Assert.AreEqual("0", Scalar(context, "SELECT count(*) FROM search_observations;"));
        Assert.AreEqual("0", Scalar(context, "SELECT count(*) FROM search_observation_sources;"));
    }

    [TestMethod]
    public async Task CancelledAttemptsKeepTheirSourceWhenUpgradingHistory()
    {
        await using var database = new TemporaryDatabase();
        await using var context = await database.Factory.CreateDbContextAsync();
        await context.Database.MigrateAsync("20261121140000_NormalizeAttemptFailureReasons");
        var runtime = Guid.NewGuid();
        context.RuntimeSessions.Add(new() { Id = runtime });
        foreach (var (direction, storedReason, source) in new[] {
            ("Download", "ManualSkip", "User"), ("Upload", "None", "Peer"),
        })
        {
            var id = Guid.NewGuid();
            context.Transfers.Add(new() { Id = id, LastRuntimeId = runtime, Direction = direction,
                State = "Cancelled", TerminalOutcome = "Cancelled", AttemptCount = 1, CompletedAtUtc = 1, CancellationSource = source });
            await context.SaveChangesAsync();
            await context.Database.ExecuteSqlAsync($"""
                INSERT INTO transfer_attempts (id,transfer_id,last_runtime_id,last_sequence,attempt_number,
                    source,state,started_at_utc,failure_reason,revision)
                VALUES ({Guid.NewGuid()},{id},{runtime},1,1,'SoulseekPeer','Cancelled',0,{storedReason},1);
                """);
        }
        await database.Initializer.InitializeAsync();
        var attempts = await context.TransferAttempts.AsNoTracking().ToArrayAsync();
        CollectionAssert.AreEquivalent(new[] { "User", "Peer" }, attempts.Select(a => a.CancellationSource).ToArray());
        Assert.IsTrue(attempts.All(a => a.FailureReason == "None"));
    }

    [TestMethod]
    public async Task WishlistInputsKeepTheirTypeWhenUpgrading()
    {
        await using var database = new TemporaryDatabase();
        await using var context = await database.Factory.CreateDbContextAsync();
        await context.Database.MigrateAsync("20261221120000_CancelledJobsHaveNoFailureReason");
        await context.Database.ExecuteSqlRawAsync("""
            INSERT INTO wishlists (id,name,on_found,automatic,options_json,created_at_utc) VALUES ('w','W','Download',1,'{{}}',0);
            INSERT INTO wishlist_items (id,wishlist_id,is_source,state,added_at_utc,request_json)
            VALUES ('i','w',1,'Pending',0,'{{"Input":"slsk://peer/soulseek-link","InputType":"soulseek-link"}}');
            """);
        await database.Initializer.InitializeAsync();
        await context.Database.OpenConnectionAsync();
        Assert.AreEqual("""{"Input":"slsk://peer/soulseek-link","InputType":"SoulseekLink"}""",
            Scalar(context, "SELECT request_json FROM wishlist_items;"));
    }

    [TestMethod]
    public async Task WishlistArtistsKeepWhatTheyDownloadWhenUpgrading()
    {
        const string artist = "https://musicbrainz.org/artist/0a000000-0000-0000-0000-000000000000";
        await using var database = new TemporaryDatabase();
        await using var context = await database.Factory.CreateDbContextAsync();
        await context.Database.MigrateAsync("20261227200000_WishlistNewSince");
        await context.Database.ExecuteSqlRawAsync("INSERT INTO wishlists (id,name,on_found,automatic,options_json,created_at_utc) VALUES ('w','W','Download',1,'{{}}',0), "
            + "('songs','S','Download',1,'{{\"DownloadSettings\":{{\"Extraction\":{{\"RequestedMode\":\"Song\"}}}}}}',0);");
        foreach (var (id, wishlist, input, extraction) in new[]
        {
            ("1-songs", "w", artist, """{"RequestedMode":"Song"}"""), ("2-appearances", "w", artist, """{"Appearances":true}"""),
            ("3-text", "w", "Artist - Song", """{"RequestedMode":"Song"}"""), ("4-defaults", "w", artist, null), ("5-list-songs", "songs", artist, null),
        })
        {
            string request = $$"""{"Job":{"kind":"Extract","Input":"{{input}}","DownloadSettings":""" + (extraction == null ? "null" : $$"""{"Extraction":{{extraction}}}""") + "}}";
            await context.Database.ExecuteSqlAsync($"INSERT INTO wishlist_items (id,wishlist_id,is_source,state,added_at_utc,request_json,new_since) VALUES ({id},{wishlist},1,'Waiting',0,{request},'2026-12-01');");
        }
        var submission = Guid.NewGuid();
        string songs = """{"extraction":{"requestedMode":"Song","appearances":false,"offset":0}}""";
        context.Submissions.Add(new() { Id = submission, SpecificationSchemaVersion = 5, Revision = 1, Specification = new()
        {
            Json = $$"""{"command":{"input":"{{artist}}"},"effectiveSettingsJson":{{songs}},"sharedSettings":[{"json":{{songs}}}]}""",
        } });
        await context.SaveChangesAsync();
        await database.Initializer.InitializeAsync();
        await context.Database.OpenConnectionAsync();
        CollectionAssert.AreEqual(new[]
            {
                """{"Appearances":"Songs","ReleaseTypes":{"Replace":["Albums","Eps","Singles"]}}""",
                """{"Appearances":"Releases","ReleaseTypes":{"Replace":["Albums","Eps"]}}""", """{"RequestedMode":"Song"}""",
                """{"ReleaseTypes":{"Replace":["Albums","Eps"]}}""", """{"Appearances":"Songs","ReleaseTypes":{"Replace":["Albums","Eps","Singles"]}}""",
            }, QueryStrings(context, "SELECT json_extract(request_json, '$.Job.DownloadSettings.Extraction') FROM wishlist_items ORDER BY id;"));
        Assert.AreEqual("1-songs, 5-list-songs", Scalar(context, "SELECT group_concat(id, ', ' ORDER BY id) FROM wishlist_items WHERE new_only;"),
            "Those that list other releases now leave out the ones that are out already.");
        string migrated = """{"extraction":{"requestedMode":null,"appearances":"Songs","offset":0,"releaseTypes":["Albums","Eps","Singles"]}}""";
        Assert.AreEqual(migrated + migrated, Scalar(context,
            "SELECT json_extract(specification_json, '$.effectiveSettingsJson') || json_extract(specification_json, '$.sharedSettings[0].json') FROM submission_specifications;"));
    }

    [TestMethod]
    public async Task SourcesWantedForNewReleasesStaySoSinceTheyWereAdded()
    {
        await using var database = new TemporaryDatabase();
        await using var context = await database.Factory.CreateDbContextAsync();
        await context.Database.MigrateAsync("20261226190000_SkipSettingsHaveNoMusicFolders");
        await context.Database.ExecuteSqlRawAsync("""
            INSERT INTO wishlists (id,name,on_found,automatic,options_json,created_at_utc) VALUES ('w','W','Download',1,'{{}}',0);
            INSERT INTO wishlist_items (id,wishlist_id,is_source,state,added_at_utc,request_json,parent_id,member_key,excluded,new_only) VALUES
                ('new','w',1,'Waiting',1766836800000,'{{}}',NULL,NULL,0,0), ('n1','w',0,'Waiting',0,'{{}}','new','1',1,0),
                ('n2','w',0,'Waiting',0,'{{}}','new','2',1,0), ('n3','w',0,'Waiting',0,'{{}}','new','3',0,0),
                ('all','w',1,'Waiting',1766836800000,'{{}}',NULL,NULL,0,0), ('a1','w',0,'Waiting',0,'{{}}','all','1',1,0),
                ('a2','w',0,'Waiting',0,'{{}}','all','2',0,0), ('unread','w',1,'Waiting',1766836800000,'{{}}',NULL,NULL,0,1);
            """);
        await database.Initializer.InitializeAsync();
        await context.Database.OpenConnectionAsync();
        Assert.AreEqual("new 2025-12-27, unread 2025-12-27",
            Scalar(context, "SELECT group_concat(id || ' ' || new_since, ', ' ORDER BY id) FROM wishlist_items WHERE new_since IS NOT NULL;"));
    }

    [TestMethod]
    public async Task RemovingChatArchiveKeepsDeletedThreadsOutOfTheSidebar()
    {
        await using var database = new TemporaryDatabase();
        await using var context = await database.Factory.CreateDbContextAsync();
        await context.Database.MigrateAsync("20261119113556_InitialPersistence");
        var archivedWithHistory = Guid.NewGuid();
        foreach (string peer in new[] { "Deleted", "Archived", "Empty" })
            context.ChatConversations.Add(new ChatConversationEntity
            {
                Id = peer == "Archived" ? archivedWithHistory : Guid.NewGuid(),
                LocalAccountKey = "Listener", PeerKey = peer, DisplayUsername = peer,
            });
        context.ChatMessages.Add(new ChatMessageEntity
        {
            Id = Guid.NewGuid(), Sequence = 1, LocalAccountKey = "Listener",
            TargetId = archivedWithHistory, TargetKind = "Direct", Body = "Keep this message",
        });
        await context.SaveChangesAsync();
        await context.Database.ExecuteSqlRawAsync(
            "UPDATE chat_conversations SET archived_at_utc = 1 WHERE peer_key IN ('Deleted', 'Archived')");
        await database.Initializer.InitializeAsync();
        CollectionAssert.AreEquivalent(new[] { "Archived", "Empty" },
            await context.ChatConversations.Select(c => c.PeerKey).ToArrayAsync());
        Assert.AreEqual("Keep this message", await context.ChatMessages.Select(m => m.Body).SingleAsync());
    }

    [TestMethod]
    public async Task FreshFile_MigratesAllTables_AndConfiguresWalFullAndForeignKeys()
    {
        await using var database = new TemporaryDatabase();

        var result = await database.Initializer.InitializeAsync();

        Assert.AreEqual("wal", result.JournalMode.ToLowerInvariant());
        Assert.AreEqual("2", result.SynchronousMode);

        await using var context = await database.Factory.CreateDbContextAsync();
        await context.Database.OpenConnectionAsync();
        Assert.AreEqual((await context.Database.GetAppliedMigrationsAsync()).Last(), result.SchemaVersion);
        Assert.AreEqual("1", Scalar(context, "PRAGMA foreign_keys;"));
        Assert.AreEqual("2", Scalar(context, "PRAGMA synchronous;"));
        Assert.IsFalse(context.Database.HasPendingModelChanges());
        CollectionAssert.AreEqual(context.Database.GetMigrations().ToArray(),
            (await context.Database.GetAppliedMigrationsAsync()).ToArray());
        Assert.AreEqual("0", Scalar(context,
            "SELECT COUNT(*) FROM sqlite_master WHERE name GLOB 'search_view*' OR name GLOB 'search_directory_observation*';"));
        Assert.AreEqual("1", Scalar(context,
            "SELECT COUNT(*) FROM sqlite_master WHERE type = 'index' AND name = 'IX_transfers_group_ref_username_direction_removed_at_utc';"));
        Assert.AreEqual("1", Scalar(context,
            "SELECT COUNT(*) FROM pragma_table_info('jobs') WHERE name = 'source_detail';"));

        var tables = QueryStrings(context,
            "SELECT name FROM sqlite_master WHERE type = 'table' AND name NOT LIKE 'sqlite_%' ORDER BY name;");
        CollectionAssert.IsSubsetOf(
            new[]
            {
                "runtime_sessions", "jobs", "search_jobs", "search_observations", "transfers", "transfer_attempts",
                "chat_conversations", "chat_room_subscriptions", "chat_messages", "notifications", "chat_sequences",
                "submissions", "submission_specifications",
                "transfer_accounting_checkpoints", "transfer_byte_buckets", "transfer_accounting_state",
                "input_artifacts",
                "search_observation_sources",
                "directory_manifests", "directory_manifest_entries",
            },
            tables.ToArray());
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task SubmissionIdentityAndPayloadHaveTheSameForeignKeysInMigrationAndModel(bool generatedModel)
    {
        await using var database = new TemporaryDatabase();
        await using var context = await database.Factory.CreateDbContextAsync();
        if (generatedModel) await context.Database.EnsureCreatedAsync();
        else await context.Database.MigrateAsync();
        await context.Database.OpenConnectionAsync();
        Assert.AreEqual("submissions:id:RESTRICT", Scalar(context,
            "SELECT \"table\" || ':' || \"to\" || ':' || on_delete FROM pragma_foreign_key_list('submissions') WHERE \"from\" = 'rerun_of_submission_id';"));
        Assert.AreEqual("submissions:id:CASCADE", Scalar(context,
            "SELECT \"table\" || ':' || \"to\" || ':' || on_delete FROM pragma_foreign_key_list('submission_specifications');"));

        Guid original = Guid.NewGuid(), rerun = Guid.NewGuid();
        context.Submissions.Add(new SubmissionEntity
        {
            Id = original, SpecificationSchemaVersion = 5, Revision = 1,
            Specification = new() { Json = "{\"input\":\"original\"}" },
        });
        await context.SaveChangesAsync();
        context.Submissions.Add(new SubmissionEntity
        {
            Id = rerun, RerunOfSubmissionId = original, SpecificationSchemaVersion = 5, Revision = 1,
            Specification = new() { Json = "{\"input\":\"rerun\"}" },
        });
        await context.SaveChangesAsync();
        context.ChangeTracker.Clear();
        await Assert.ThrowsExactlyAsync<Microsoft.Data.Sqlite.SqliteException>(
            () => context.Submissions.Where(row => row.Id == original).ExecuteDeleteAsync());
        Assert.AreEqual(2, await context.Submissions.CountAsync());
        Assert.AreEqual(2, await context.Set<SubmissionSpecificationEntity>().CountAsync());
        await context.Submissions.Where(row => row.Id == rerun).ExecuteDeleteAsync();
        Assert.AreEqual(original, (await context.Set<SubmissionSpecificationEntity>().SingleAsync()).SubmissionId);
        await context.Submissions.Where(row => row.Id == original).ExecuteDeleteAsync();
        Assert.AreEqual(0, await context.Set<SubmissionSpecificationEntity>().CountAsync());
        Assert.HasCount(0, QueryStrings(context, "PRAGMA foreign_key_check;"));
    }

    [TestMethod]
    public async Task DatabaseWithUnknownAppliedMigration_IsRejectedWithoutReplacingData()
    {
        const string unknownMigration = "20990101000000_FutureSchema";
        await using var database = new TemporaryDatabase();
        await database.Initializer.InitializeAsync();
        await using (var context = await database.Factory.CreateDbContextAsync())
        {
            await context.Database.ExecuteSqlAsync($"""
                CREATE TABLE operator_data(value TEXT);
                INSERT INTO operator_data VALUES ('keep me');
                INSERT INTO __EFMigrationsHistory (MigrationId, ProductVersion)
                VALUES ({unknownMigration}, '99.0.0');
                """);
        }

        var exception = await Assert.ThrowsExactlyAsync<PersistenceSchemaCompatibilityException>(
            () => database.Initializer.InitializeAsync());

        StringAssert.Contains(exception.Message, unknownMigration);
        await using var preserved = await database.Factory.CreateDbContextAsync();
        await preserved.Database.OpenConnectionAsync();
        Assert.AreEqual("keep me", Scalar(preserved, "SELECT value FROM operator_data;"));
        CollectionAssert.AreEquivalent(preserved.Database.GetMigrations().Append(unknownMigration).ToArray(),
            (await preserved.Database.GetAppliedMigrationsAsync()).ToArray());
    }

    [TestMethod]
    public async Task NewlyOpenedContext_EnforcesForeignKeys()
    {
        await using var database = new TemporaryDatabase();
        await database.Initializer.InitializeAsync();

        await using var context = await database.Factory.CreateDbContextAsync();
        context.Jobs.Add(new JobEntity
        {
            Id = Guid.NewGuid(),
            WorkflowId = Guid.NewGuid(),
            LastRuntimeId = Guid.NewGuid(),
            LastSequence = 1,
            DisplayId = 1,
            Kind = "Search",
            LifecycleState = "Pending",
            ActivityPhase = "None",
            TerminalOutcome = "None",
            SkipReason = "None",
            CancellationSource = "None",
            FailureReason = "None",
            CreatedAtUtc = 1,
            UpdatedAtUtc = 1,
            Revision = 1,
            PayloadSchemaVersion = 1,
        });

        await Assert.ThrowsExactlyAsync<DbUpdateException>(() => context.SaveChangesAsync());
    }

    [TestMethod]
    public async Task SecondOwnerForSameDatabase_IsRejectedClearly()
    {
        await using var database = new TemporaryDatabase();

        var exception = Assert.ThrowsExactly<InvalidOperationException>(
            () => SqliteDatabaseOwner.Acquire(database.Options));

        StringAssert.Contains(exception.Message, "already owned");
    }

    [TestMethod]
    public async Task RuntimeStopPropagatesCallerCancellationAndReleasesOwnership()
    {
        string directory = Path.Combine(
            Path.GetTempPath(),
            "sockseek-runtime-stop-tests",
            Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var options = new SockseekSqliteOptions(Path.Combine(directory, "sockseek.db"));
        var host = new PersistenceRuntimeHost(
            options,
            new Persistence.Write.PersistenceWriterOptions(),
            new PersistenceRetentionOptions(),
            "test");
        try
        {
            await host.StartAsync();
            using var cancellation = new CancellationTokenSource();
            cancellation.Cancel();

            await Assert.ThrowsExactlyAsync<TaskCanceledException>(() =>
                host.StopAsync(TimeSpan.FromSeconds(1), cancellation.Token));

            Assert.IsFalse(host.IsStarted);
            using SqliteDatabaseOwner reacquired = SqliteDatabaseOwner.Acquire(options);
        }
        finally
        {
            if (Directory.Exists(directory))
                Directory.Delete(directory, recursive: true);
        }
    }

    [TestMethod]
    public async Task Restart_ReconcilesUnfinishedRuntime_AndCleanRestartDoesNotReinterruptRows()
    {
        await using var database = new TemporaryDatabase();
        await database.Initializer.InitializeAsync();
        var clock = new MutableTimeProvider(new DateTimeOffset(2035, 1, 2, 3, 4, 5, TimeSpan.Zero));
        var firstRuntime = new PersistenceRuntimeSession(database.Factory, clock);
        var first = await firstRuntime.StartAsync("test-1");

        Guid jobId = Guid.NewGuid();
        Guid transferId = Guid.NewGuid();
        Guid attemptId = Guid.NewGuid();
        Guid cleanStop = Guid.NewGuid();
        await using (var context = await database.Factory.CreateDbContextAsync())
        {
            context.Jobs.Add(new JobEntity
            {
                Id = jobId,
                WorkflowId = Guid.NewGuid(),
                LastRuntimeId = first.Runtime.RuntimeId,
                LastSequence = 10,
                DisplayId = 1,
                Kind = "Search",
                LifecycleState = "Running",
                ActivityPhase = "Searching",
                TerminalOutcome = "None",
                SkipReason = "None",
                CancellationSource = "None",
                FailureReason = "None",
                CreatedAtUtc = clock.GetUtcNow().ToUnixTimeMilliseconds(),
                StartedAtUtc = clock.GetUtcNow().ToUnixTimeMilliseconds(),
                UpdatedAtUtc = clock.GetUtcNow().ToUnixTimeMilliseconds(),
                Revision = 1,
                PayloadSchemaVersion = 1,
            });
            context.SearchJobs.Add(new SearchJobEntity
            {
                JobId = jobId,
                Query = "unfinished",
                Revision = 1,
                ResultPersistenceState = "Incomplete",
            });
            context.Transfers.Add(new TransferEntity
            {
                Id = transferId,
                JobId = jobId,
                LastRuntimeId = first.Runtime.RuntimeId,
                LastSequence = 11,
                Direction = "Download",
                Username = "owner", GroupRef = jobId.ToString("D"), RemotePath = @"Library\queued.flac", LocalPath = "/music/queued.flac",
                Source = "SoulseekPeer",
                State = "InProgress",
                TerminalOutcome = "None",
                FailureReason = "None",
                CreatedAtUtc = clock.GetUtcNow().ToUnixTimeMilliseconds(),
                StartedAtUtc = clock.GetUtcNow().ToUnixTimeMilliseconds(),
                Revision = 1,
            });
            foreach (string outcome in new[] { "Failed", "Succeeded", "Cancelled", "Interrupted" })
            {
                context.Transfers.Add(new TransferEntity
                {
                    Id = Guid.NewGuid(), JobId = jobId, LastRuntimeId = first.Runtime.RuntimeId,
                    Direction = "Download", Source = "SoulseekPeer", Username = "owner",
                    GroupRef = jobId.ToString("D"), RemotePath = @"Library\old.flac", LocalPath = "/music/old.flac", State = outcome,
                    CompletedAtUtc = 1, TerminalOutcome = outcome, CancellationSource = outcome == "Interrupted" ? "DaemonShutdown" : "Requested",
                });
            }
            context.TransferAttempts.Add(new TransferAttemptEntity
            {
                Id = attemptId,
                TransferId = transferId,
                LastRuntimeId = first.Runtime.RuntimeId,
                LastSequence = 12,
                AttemptNumber = 1,
                Source = "SoulseekPeer",
                State = "InProgress",
                FailureReason = "None",
                StartedAtUtc = clock.GetUtcNow().ToUnixTimeMilliseconds(),
                Revision = 1,
            });
            await context.SaveChangesAsync();
        }

        clock.Advance(TimeSpan.FromMinutes(1));
        var secondRuntime = new PersistenceRuntimeSession(database.Factory, clock);
        var reconciled = await secondRuntime.StartAsync("test-2");

        Assert.AreEqual(1, reconciled.UnfinishedRuntimeCount);
        Assert.AreEqual(1, reconciled.InterruptedJobCount);
        Assert.AreEqual(1, reconciled.InterruptedSearchCount);
        Assert.AreEqual(1, reconciled.InterruptedTransferCount);
        Assert.AreEqual(1, reconciled.InterruptedAttemptCount);

        await using (var context = await database.Factory.CreateDbContextAsync())
        {
            var job = await context.Jobs.SingleAsync(x => x.Id == jobId);
            var search = await context.SearchJobs.SingleAsync(x => x.JobId == jobId);
            var transfer = await context.Transfers.SingleAsync(x => x.Id == transferId);
            var attempt = await context.TransferAttempts.SingleAsync(x => x.Id == attemptId);
            var priorRuntime = await context.RuntimeSessions.SingleAsync(x => x.Id == first.Runtime.RuntimeId);
            var accounting = await context.TransferAccountingStates.SingleAsync(x => x.Id == 1);

            Assert.AreEqual("Terminal", job.LifecycleState);
            Assert.AreEqual("Interrupted", job.FailureReason);
            Assert.AreEqual(2L, job.Revision);
            Assert.AreEqual(secondRuntime.Current!.RuntimeId, job.LastRuntimeId);
            Assert.AreEqual(0L, job.LastSequence);
            Assert.AreEqual("Interrupted", search.ResultPersistenceState);
            Assert.AreEqual("Ended", transfer.State);
            Assert.AreEqual("Interrupted", transfer.TerminalOutcome);
            Assert.AreEqual("Interrupted", attempt.State);
            Assert.AreEqual("Unclean", priorRuntime.ShutdownKind);
            Assert.AreEqual(clock.GetUtcNow().ToUnixTimeMilliseconds(), accounting.CompleteFromUtc);
        }

        long coverageAfterUncleanRestart = clock.GetUtcNow().ToUnixTimeMilliseconds();
        clock.Advance(TimeSpan.FromMinutes(1));
        await secondRuntime.StopAsync();
        // A previously clean publisher database can still contain a nonterminal upload.
        var oldUpload = Guid.NewGuid();
        // A second stop returns a file to recovery only if the job that took it over had not requested any file yet.
        var (untouched, replaced) = (Guid.NewGuid(), Guid.NewGuid());
        await using (var context = await database.Factory.CreateDbContextAsync())
        {
            foreach (var (file, started) in new[] { (untouched, false), (replaced, true) })
            {
                var retry = JobRow(Guid.NewGuid(), reconciled.Runtime.RuntimeId, started ? 902 : 901, "Terminal", clock.GetUtcNow(), clock.GetUtcNow(), "Album");
                (retry.TerminalOutcome, retry.FailureReason) = ("Failed", "Interrupted");
                context.Jobs.Add(retry);
                TransferEntity Transfer(Guid id, string group, string outcome) => new()
                {
                    Id = id, LastRuntimeId = reconciled.Runtime.RuntimeId, Direction = "Download", Source = "SoulseekPeer", Username = "owner",
                    GroupRef = group, RemotePath = @"Album\1.flac", LocalPath = "/music/1.flac", State = "Ended", TerminalOutcome = outcome, CompletedAtUtc = 1,
                };
                var original = Transfer(file, "album", "Interrupted");
                original.RetryJobId = retry.Id;
                context.Transfers.Add(original);
                if (started) context.Transfers.Add(Transfer(Guid.NewGuid(), retry.Id.ToString("D"), "Failed"));
            }
            context.Transfers.Add(new TransferEntity
            {
                Id = cleanStop, JobId = jobId, LastRuntimeId = reconciled.Runtime.RuntimeId,
                Direction = "Download", Source = "SoulseekPeer", Username = "owner",
                GroupRef = jobId.ToString("D"), RemotePath = @"Library\active.flac", LocalPath = "/music/active.flac", State = "Cancelled",
                CompletedAtUtc = 1, TerminalOutcome = "Cancelled", CancellationSource = "DaemonShutdown",
            });
            context.Transfers.Add(new TransferEntity
            {
                Id = oldUpload, LastRuntimeId = reconciled.Runtime.RuntimeId,
                Direction = "Upload", Source = "SoulseekPeer", State = "Uploading", TerminalOutcome = "None",
                FailureReason = "None", CreatedAtUtc = clock.GetUtcNow().ToUnixTimeMilliseconds(), Revision = 3,
            });
            await context.SaveChangesAsync();
        }
        clock.Advance(TimeSpan.FromMinutes(1));
        var thirdRuntime = new PersistenceRuntimeSession(database.Factory, clock);
        var cleanRestart = await thirdRuntime.StartAsync("test-3");
        Assert.AreEqual(0, cleanRestart.UnfinishedRuntimeCount);
        Assert.AreEqual(0, cleanRestart.InterruptedJobCount);
        await using (var context = await database.Factory.CreateDbContextAsync())
        {
            Assert.AreEqual(2, cleanRestart.InterruptedTransferCount);
            CollectionAssert.AreEquivalent(new[] { transferId, cleanStop, untouched },
                await context.Transfers.Where(t => t.RecoveryPending).Select(t => t.Id).ToArrayAsync());
            Assert.AreEqual("Interrupted", (await context.Transfers.SingleAsync(t => t.Id == oldUpload)).TerminalOutcome);
            Assert.AreEqual(2L, (await context.Transfers.SingleAsync(t => t.Id == transferId)).Revision);
            Assert.AreEqual(
                coverageAfterUncleanRestart,
                (await context.TransferAccountingStates.SingleAsync(x => x.Id == 1)).CompleteFromUtc);
        }
        var history = new Sockseek.Persistence.Read.TransferHistoryReader(database.Factory);
        CollectionAssert.AreEquivalent(new[] { @"Library\queued.flac", @"Library\active.flac" },
            await history.GetPendingDirectoryFilesAsync(jobId, [jobId], CancellationToken.None));
        await thirdRuntime.StopAsync();
    }

    [TestMethod]
    public async Task Restart_MarksIncompleteSearchInterruptedEvenWhenItsJobWasAlreadyTerminal()
    {
        await using var database = new TemporaryDatabase();
        await database.Initializer.InitializeAsync();
        var clock = new MutableTimeProvider(new DateTimeOffset(2035, 2, 1, 0, 0, 0, TimeSpan.Zero));
        var firstRuntime = new PersistenceRuntimeSession(database.Factory, clock);
        var first = await firstRuntime.StartAsync("test-1");
        Guid searchId = Guid.NewGuid();

        await using (var context = await database.Factory.CreateDbContextAsync())
        {
            context.Jobs.Add(JobRow(
                searchId,
                first.Runtime.RuntimeId,
                1,
                "Terminal",
                clock.GetUtcNow(),
                clock.GetUtcNow(),
                "Search"));
            context.SearchJobs.Add(new SearchJobEntity
            {
                JobId = searchId,
                Query = "partially persisted",
                Revision = 2,
                ResultCount = 1,
                IsComplete = false,
                ResultPersistenceState = "Incomplete",
            });
            await context.SaveChangesAsync();
        }

        clock.Advance(TimeSpan.FromMinutes(1));
        var secondRuntime = new PersistenceRuntimeSession(database.Factory, clock);
        StartupReconciliationResult result = await secondRuntime.StartAsync("test-2");

        Assert.AreEqual(0, result.InterruptedJobCount);
        Assert.AreEqual(1, result.InterruptedSearchCount);
        await using (var context = await database.Factory.CreateDbContextAsync())
        {
            var search = await context.SearchJobs.SingleAsync(row => row.JobId == searchId);
            Assert.IsTrue(search.IsComplete);
            Assert.AreEqual("Interrupted", search.ResultPersistenceState);
        }
        await secondRuntime.StopAsync();
    }

    [TestMethod]
    public async Task Restart_ReconcilesUnfinishedRowsWithConstantDatabaseCommands()
    {
        await using var database = new TemporaryDatabase(countCommands: true);
        await database.Initializer.InitializeAsync();
        var clock = new MutableTimeProvider(new DateTimeOffset(2035, 1, 2, 3, 4, 5, TimeSpan.Zero));
        var firstRuntime = new PersistenceRuntimeSession(database.Factory, clock);
        var first = await firstRuntime.StartAsync("test-1");

        await using (var context = await database.Factory.CreateDbContextAsync())
        {
            for (int index = 0; index < 50; index++)
            {
                Guid jobId = Guid.NewGuid();
                Guid transferId = Guid.NewGuid();
                context.Jobs.Add(new JobEntity
                {
                    Id = jobId,
                    WorkflowId = Guid.NewGuid(),
                    LastRuntimeId = first.Runtime.RuntimeId,
                    LastSequence = index + 1,
                    DisplayId = index + 1,
                    Kind = "Search",
                    LifecycleState = "Running",
                    ActivityPhase = "Searching",
                    TerminalOutcome = "None",
                    SkipReason = "None",
                    CancellationSource = "None",
                    FailureReason = "None",
                    CreatedAtUtc = clock.GetUtcNow().ToUnixTimeMilliseconds(),
                    StartedAtUtc = clock.GetUtcNow().ToUnixTimeMilliseconds(),
                    UpdatedAtUtc = clock.GetUtcNow().ToUnixTimeMilliseconds(),
                    Revision = 1,
                    PayloadSchemaVersion = 1,
                });
                context.SearchJobs.Add(new SearchJobEntity
                {
                    JobId = jobId,
                    Query = $"unfinished-{index}",
                    Revision = 1,
                    ResultPersistenceState = "Incomplete",
                });
                context.Transfers.Add(new TransferEntity
                {
                    Id = transferId,
                    JobId = jobId,
                    LastRuntimeId = first.Runtime.RuntimeId,
                    LastSequence = index + 1,
                    Direction = "Download",
                    Source = "SoulseekPeer",
                    State = "InProgress",
                    TerminalOutcome = "None",
                    FailureReason = "None",
                    CreatedAtUtc = clock.GetUtcNow().ToUnixTimeMilliseconds(),
                    StartedAtUtc = clock.GetUtcNow().ToUnixTimeMilliseconds(),
                    Revision = 1,
                });
                context.TransferAttempts.Add(new TransferAttemptEntity
                {
                    Id = Guid.NewGuid(),
                    TransferId = transferId,
                    LastRuntimeId = first.Runtime.RuntimeId,
                    LastSequence = index + 1,
                    AttemptNumber = 1,
                    Source = "SoulseekPeer",
                    State = "InProgress",
                    FailureReason = "None",
                    StartedAtUtc = clock.GetUtcNow().ToUnixTimeMilliseconds(),
                    Revision = 1,
                });
            }
            await context.SaveChangesAsync();
        }

        clock.Advance(TimeSpan.FromMinutes(1));
        database.CommandCounter!.Reset();
        var secondRuntime = new PersistenceRuntimeSession(database.Factory, clock);
        StartupReconciliationResult reconciled = await secondRuntime.StartAsync("test-2");

        Assert.AreEqual(50, reconciled.InterruptedJobCount);
        Assert.AreEqual(50, reconciled.InterruptedSearchCount);
        Assert.AreEqual(50, reconciled.InterruptedTransferCount);
        Assert.AreEqual(50, reconciled.InterruptedAttemptCount);
        Assert.IsTrue(
            database.CommandCounter.Executed <= 12,
            $"Startup reconciliation executed {database.CommandCounter.Executed} database commands.");
    }

    [TestMethod]
    public async Task Backup_OpensIndependently_AndPassesIntegrityCheck()
    {
        await using var database = new TemporaryDatabase();
        string directory = Path.GetDirectoryName(database.Options.DatabasePath)!;
        const UnixFileMode privateFile = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        const UnixFileMode privateDirectory = privateFile | UnixFileMode.UserExecute;
        const UnixFileMode sharedDirectory = privateDirectory | UnixFileMode.GroupRead | UnixFileMode.GroupExecute;
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(directory, sharedDirectory);
        await database.Initializer.InitializeAsync();
        string backupDirectory = Path.Combine(directory, "backup");
        string backupPath = Path.Combine(backupDirectory, "sockseek-backup.db");
        var maintenance = new SqliteMaintenanceService(database.Factory, database.Options);

        var result = await maintenance.BackupAsync(backupPath);

        Assert.IsTrue(result.SizeBytes > 0);
        Assert.IsTrue(result.Integrity.IsHealthy);
        Assert.IsFalse(File.Exists(backupPath + "-wal"));
        Assert.IsFalse(File.Exists(backupPath + "-shm"));
        await using var connection = new Microsoft.Data.Sqlite.SqliteConnection(
            new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder
            {
                DataSource = backupPath,
                Mode = Microsoft.Data.Sqlite.SqliteOpenMode.ReadOnly,
                Pooling = false,
            }.ToString());
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT COUNT(*) FROM sqlite_master
            WHERE type = 'table'
              AND name IN ('jobs', 'input_artifacts', 'search_observations');
            """;
        Assert.AreEqual(3L, Convert.ToInt64(await command.ExecuteScalarAsync()));

        if (!OperatingSystem.IsWindows())
        {
            Assert.AreEqual(sharedDirectory, File.GetUnixFileMode(directory));
            Assert.AreEqual(privateDirectory, File.GetUnixFileMode(backupDirectory));
            Assert.AreEqual(privateFile, File.GetUnixFileMode(database.Options.DatabasePath));
            Assert.AreEqual(privateFile, File.GetUnixFileMode(backupPath));
            File.SetUnixFileMode(backupDirectory, sharedDirectory);
        }

        // A copied backup must include the rotated contents without any sidecars.
        using var previousGeneration = OperatingSystem.IsWindows() ? null : connection.BeginTransaction(deferred: true);
        if (previousGeneration is null)
            await connection.CloseAsync(); // SQLite on Windows holds the file against rename.
        else
        {
            command.Transaction = previousGeneration;
            command.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE name = 'rotation_marker'";
            Assert.AreEqual(0L, (long)(await command.ExecuteScalarAsync())!);
        }
        await using (var context = await database.Factory.CreateDbContextAsync())
            await context.Database.ExecuteSqlRawAsync("CREATE TABLE rotation_marker(value INTEGER)");
        await maintenance.BackupAsync(backupPath);
        if (!OperatingSystem.IsWindows())
            Assert.AreEqual(sharedDirectory, File.GetUnixFileMode(backupDirectory));
        string copiedPath = backupPath + ".copy";
        File.Copy(backupPath, copiedPath);
        if (previousGeneration is not null)
            Assert.AreEqual(0L, (long)(await command.ExecuteScalarAsync())!);

        string restorePath = Path.Combine(Path.GetDirectoryName(database.Options.DatabasePath)!, "restored-app-data", "sockseek.db");
        var restored = await SqliteMaintenanceService.RestoreOfflineAsync(copiedPath, restorePath);
        Assert.IsTrue(restored.Integrity.IsHealthy);
        Assert.IsTrue(restored.SizeBytes > 0);
        Assert.AreEqual(0, Directory.GetFiles(
            Path.GetDirectoryName(restorePath)!,
            Path.GetFileName(restorePath) + ".restore-*",
            SearchOption.TopDirectoryOnly).Length);
        await using var restoredConnection = new Microsoft.Data.Sqlite.SqliteConnection(
            new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder
            {
                DataSource = restorePath,
                Mode = Microsoft.Data.Sqlite.SqliteOpenMode.ReadOnly,
                Pooling = false,
            }.ToString());
        await restoredConnection.OpenAsync();
        await using var restoredCommand = restoredConnection.CreateCommand();
        restoredCommand.CommandText = """
            SELECT COUNT(*) FROM sqlite_master
            WHERE type = 'table'
              AND name IN ('jobs', 'input_artifacts', 'search_observations');
            """;
        Assert.AreEqual(3L, Convert.ToInt64(await restoredCommand.ExecuteScalarAsync()));
        restoredCommand.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE name = 'rotation_marker'";
        Assert.AreEqual(1L, (long)(await restoredCommand.ExecuteScalarAsync())!);
        await restoredConnection.CloseAsync();

        string registryPath = Path.Combine(Path.GetDirectoryName(backupPath)!, "resources.sqlite");
        await using (var registry = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={registryPath};Pooling=False"))
        {
            await registry.OpenAsync();
            await using var create = registry.CreateCommand();
            create.CommandText = "CREATE TABLE peer_browses(id INTEGER PRIMARY KEY)";
            await create.ExecuteNonQueryAsync();
        }
        byte[] original = await File.ReadAllBytesAsync(restorePath);
        await Assert.ThrowsExactlyAsync<PersistenceSchemaCompatibilityException>(
            () => SqliteMaintenanceService.RestoreOfflineAsync(registryPath, restorePath));
        CollectionAssert.AreEqual(original, await File.ReadAllBytesAsync(restorePath));
    }

    [TestMethod]
    public async Task Retention_DefaultsPreserveHistory_AndExplicitAgesPruneOnlyTerminalRows()
    {
        await using var database = new TemporaryDatabase();
        await database.Initializer.InitializeAsync();
        var now = new DateTimeOffset(2035, 6, 1, 0, 0, 0, TimeSpan.Zero);
        var runtimeId = Guid.NewGuid();
        Guid oldTerminalId = Guid.NewGuid();
        Guid activeId = Guid.NewGuid();
        Guid searchId = Guid.NewGuid();
        Guid oldTransferId = Guid.NewGuid();
        Guid activeTransferId = Guid.NewGuid();
        await using (var context = await database.Factory.CreateDbContextAsync())
        {
            context.RuntimeSessions.Add(new RuntimeSessionEntity { Id = runtimeId, StartedAtUtc = now.AddDays(-120).ToUnixTimeMilliseconds(), Version = "test" });
            context.Jobs.Add(JobRow(oldTerminalId, runtimeId, 1, "Terminal", now.AddDays(-100), now.AddDays(-100)));
            context.Jobs.Add(JobRow(activeId, runtimeId, 2, "Running", now.AddDays(-100), null));
            context.Jobs.Add(JobRow(searchId, runtimeId, 3, "Terminal", now.AddDays(-40), now.AddDays(-40), "Search"));
            context.SearchJobs.Add(new SearchJobEntity
            {
                JobId = searchId,
                Query = "retained parent",
                Revision = 2,
                ResultCount = 1,
                IsComplete = true,
                CompletedAtUtc = now.AddDays(-40).ToUnixTimeMilliseconds(),
                ResultPersistenceState = "Complete",
            });
            await TestPersistenceWriter.SeedSearchResultAsync(context, new SearchResultEntity
            {
                SearchJobId = searchId,
                Sequence = 1,
                Revision = 1,
                Username = "user",
                RemoteFilename = "file.mp3",
                SizeBytes = 1,
                Extension = ".mp3",
                ObservedAtUtc = now.AddDays(-40).ToUnixTimeMilliseconds(),
            });
            context.Transfers.Add(new TransferEntity
            {
                Id = oldTransferId,
                LastRuntimeId = runtimeId,
                LastSequence = 4,
                Direction = "Download",
                Source = "SoulseekPeer",
                State = "Completed",
                TerminalOutcome = "Succeeded",
                FailureReason = "None",
                CreatedAtUtc = now.AddDays(-100).ToUnixTimeMilliseconds(),
                CompletedAtUtc = now.AddDays(-100).ToUnixTimeMilliseconds(),
                Revision = 2,
            });
            context.TransferAttempts.Add(new TransferAttemptEntity
            {
                Id = Guid.NewGuid(),
                TransferId = oldTransferId,
                LastRuntimeId = runtimeId,
                LastSequence = 5,
                AttemptNumber = 1,
                Source = "SoulseekPeer",
                State = "Completed",
                FailureReason = "None",
                StartedAtUtc = now.AddDays(-100).ToUnixTimeMilliseconds(),
                CompletedAtUtc = now.AddDays(-100).ToUnixTimeMilliseconds(),
                Revision = 2,
            });
            context.Transfers.Add(new TransferEntity
            {
                Id = activeTransferId,
                LastRuntimeId = runtimeId,
                LastSequence = 6,
                Direction = "Download",
                Source = "SoulseekPeer",
                State = "InProgress",
                TerminalOutcome = "None",
                FailureReason = "None",
                CreatedAtUtc = now.AddDays(-100).ToUnixTimeMilliseconds(),
                Revision = 1,
            });
            context.TransferByteBuckets.Add(new TransferByteBucketEntity
            {
                BucketStartUtc = now.AddDays(-100).ToUnixTimeMilliseconds(),
                Direction = "Download",
                Username = "peer",
                Bytes = 123,
            });
            await context.SaveChangesAsync();
        }

        var defaults = await new RetentionService(database.Writes, new(), new FixedTimeProvider(now)).RunBatchAsync();
        Assert.AreEqual(new RetentionResult(0, 1, 1, 0, 0), defaults);
        await using (var context = await database.Factory.CreateDbContextAsync())
        {
            Assert.AreEqual(3, await context.Jobs.CountAsync());
            Assert.AreEqual(2, await context.Transfers.CountAsync());
            Assert.AreEqual(1, await context.TransferAttempts.CountAsync());
            Assert.AreEqual(123L, await context.TransferByteBuckets.SumAsync(bucket => bucket.Bytes));
            while (!(await TransferDailyRollups.AdvanceAsync(context, now, CancellationToken.None)).CaughtUp) { }
            Assert.AreNotEqual(0, await SummarizedPeerDaysAsync(context));
        }
        var retention = new RetentionService(database.Writes, new PersistenceRetentionOptions
        {
            CompletedJobHistoryAge = TimeSpan.FromDays(90),
            UnsuccessfulJobHistoryAge = TimeSpan.FromDays(180),
            TransferHistoryAge = TimeSpan.FromDays(90), BatchSize = 10,
        }, new FixedTimeProvider(now));
        var result = await retention.RunBatchAsync();

        Assert.AreEqual(1, result.PrunedJobs);
        Assert.AreEqual(0, result.PrunedSearchResults);
        Assert.AreEqual(0, result.SearchesMarkedPruned);
        Assert.AreEqual(1, result.PrunedTransfers);
        Assert.AreEqual(1, result.PrunedTransferAttempts);
        await using (var context = await database.Factory.CreateDbContextAsync())
        {
            Assert.IsFalse(await context.Jobs.AnyAsync(job => job.Id == oldTerminalId));
            Assert.IsTrue(await context.Jobs.AnyAsync(job => job.Id == activeId));
            Assert.IsTrue(await context.Jobs.AnyAsync(job => job.Id == searchId));
            Assert.AreEqual("Pruned", (await context.SearchJobs.SingleAsync(search => search.JobId == searchId)).ResultPersistenceState);
            Assert.AreEqual(0, await context.SearchResults.CountAsync());
            Assert.IsFalse(await context.Transfers.AnyAsync(transfer => transfer.Id == oldTransferId));
            Assert.IsTrue(await context.Transfers.AnyAsync(transfer => transfer.Id == activeTransferId));
            Assert.AreEqual(0, await context.TransferByteBuckets.CountAsync());
            Assert.AreEqual(0, await SummarizedPeerDaysAsync(context));
            Assert.AreEqual(
                now.AddDays(-90).ToUnixTimeMilliseconds(),
                (await context.TransferAccountingStates.SingleAsync(state => state.Id == 1)).CompleteFromUtc);
        }
    }

    private static Task<int> SummarizedPeerDaysAsync(SockseekDbContext context)
        => context.Database.SqlQueryRaw<int>("SELECT count(*) AS Value FROM transfer_daily_peers").SingleAsync();

    [TestMethod]
    public async Task DeletingSearchParent_CascadesSearchMetadataAndRawResultsExplicitly()
    {
        await using var database = new TemporaryDatabase();
        await database.Initializer.InitializeAsync();
        Guid runtimeId = Guid.NewGuid();
        Guid searchId = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;
        await using (var context = await database.Factory.CreateDbContextAsync())
        {
            context.RuntimeSessions.Add(new RuntimeSessionEntity
            {
                Id = runtimeId,
                StartedAtUtc = now.ToUnixTimeMilliseconds(),
                Version = "test",
            });
            context.Jobs.Add(JobRow(searchId, runtimeId, 1, "Terminal", now, now, "Search"));
            context.SearchJobs.Add(new SearchJobEntity
            {
                JobId = searchId,
                Query = "query",
                Revision = 2,
                ResultCount = 1,
                IsComplete = true,
                CompletedAtUtc = now.ToUnixTimeMilliseconds(),
                ResultPersistenceState = "Complete",
            });
            await TestPersistenceWriter.SeedSearchResultAsync(context, new SearchResultEntity
            {
                SearchJobId = searchId,
                Sequence = 1,
                Revision = 1,
                Username = "peer",
                RemoteFilename = "file.mp3",
                SizeBytes = 1,
                Extension = ".mp3",
                ObservedAtUtc = now.ToUnixTimeMilliseconds(),
            });
            await context.SaveChangesAsync();
        }

        await using (var context = await database.Factory.CreateDbContextAsync())
            await context.Jobs.Where(job => job.Id == searchId).ExecuteDeleteAsync();

        await using (var verify = await database.Factory.CreateDbContextAsync())
        {
            Assert.AreEqual(0, await verify.SearchJobs.CountAsync());
            Assert.AreEqual(0, await verify.SearchResults.CountAsync());
        }
    }

    [TestMethod]
    public async Task RetentionCleansOnlySubmissionsWhoseLastJobWasPruned()
    {
        await using var database = new TemporaryDatabase();
        await database.Initializer.InitializeAsync();
        var now = new DateTimeOffset(2035, 7, 1, 0, 0, 0, TimeSpan.Zero);
        Guid runtime = Guid.NewGuid(), expired = Guid.NewGuid(), partial = Guid.NewGuid(), pending = Guid.NewGuid();
        Guid succeeded = Guid.NewGuid(), failed = Guid.NewGuid(), active = Guid.NewGuid(), transfer = Guid.NewGuid();
        await using (var context = await database.Factory.CreateDbContextAsync())
        {
            context.RuntimeSessions.Add(new() { Id = runtime, Version = "test" });
            foreach (Guid id in new[] { expired, partial, pending })
                context.Submissions.Add(new() { Id = id, SpecificationSchemaVersion = 1,
                    Specification = new() { Json = "{}" }, CommitFingerprint = "fingerprint",
                    CommitReceiptJson = "{}", Revision = 1, RerunOfSubmissionId = id == partial ? expired : null });
            var oldSuccess = JobRow(succeeded, runtime, 1, "Terminal", now.AddDays(-200), now.AddDays(-200));
            oldSuccess.SubmissionId = expired;
            var oldFailure = JobRow(failed, runtime, 2, "Terminal", now.AddDays(-200), now.AddDays(-200));
            oldFailure.TerminalOutcome = "Failed";
            oldFailure.SubmissionId = partial;
            var running = JobRow(active, runtime, 3, "Running", now.AddDays(-200), null);
            running.SubmissionId = partial;
            context.Jobs.AddRange(oldSuccess, oldFailure, running);
            context.Transfers.Add(new() { Id = transfer, JobId = succeeded, LastRuntimeId = runtime,
                Direction = "Download", Source = "SoulseekPeer", State = "Completed", TerminalOutcome = "Succeeded",
                CompletedAtUtc = now.AddDays(-200).ToUnixTimeMilliseconds(), FailureReason = "None", Revision = 1 });
            await context.SaveChangesAsync();
        }
        var defaults = await new RetentionService(database.Writes, new(), new FixedTimeProvider(now)).RunBatchAsync();
        Assert.AreEqual(0, defaults.PrunedJobs);
        var result = await new RetentionService(database.Writes, new()
        {
            CompletedJobHistoryAge = TimeSpan.FromDays(90), UnsuccessfulJobHistoryAge = TimeSpan.FromDays(180),
        }, new FixedTimeProvider(now)).RunBatchAsync();
        Assert.AreEqual(2, result.PrunedJobs);
        await using var verify = await database.Factory.CreateDbContextAsync();
        Assert.IsFalse(await verify.Submissions.AnyAsync(row => row.Id == expired));
        Assert.IsFalse(await verify.Set<SubmissionSpecificationEntity>().AnyAsync(row => row.SubmissionId == expired));
        Assert.AreEqual(2, await verify.Submissions.CountAsync());
        Assert.AreEqual(2, await verify.Set<SubmissionSpecificationEntity>().CountAsync());
        var retained = await verify.Submissions.SingleAsync(row => row.Id == partial);
        Assert.IsNull(retained.RerunOfSubmissionId);
        Assert.IsNotNull(retained.CommitReceiptJson);
        Assert.AreEqual(active, (await verify.Jobs.SingleAsync()).Id);
        Assert.IsNull((await verify.Transfers.SingleAsync(row => row.Id == transfer)).JobId);
    }

    [TestMethod]
    public async Task Retention_PreservesRawSearchResultsUntilTheirIndependentAgeExpires()
    {
        await using var database = new TemporaryDatabase();
        await database.Initializer.InitializeAsync();
        var now = new DateTimeOffset(2035, 7, 1, 0, 0, 0, TimeSpan.Zero);
        Guid runtimeId = Guid.NewGuid();
        Guid searchId = Guid.NewGuid();
        Guid albumId = Guid.NewGuid();
        await using (var context = await database.Factory.CreateDbContextAsync())
        {
            context.RuntimeSessions.Add(new RuntimeSessionEntity
            {
                Id = runtimeId,
                StartedAtUtc = now.AddDays(-100).ToUnixTimeMilliseconds(),
                Version = "test",
            });
            DateTimeOffset completed = now.AddDays(-40);
            // The search is a step of an album job: both leave history together.
            var album = JobRow(albumId, runtimeId, 2, "Terminal", completed, completed, "Album");
            var search = JobRow(searchId, runtimeId, 1, "Terminal", completed, completed, "Search");
            search.WorkflowId = album.WorkflowId;
            search.ParentJobId = albumId;
            search.SemanticRole = "ExecutionChild";
            context.Jobs.AddRange(album, search);
            context.SearchJobs.Add(new SearchJobEntity
            {
                JobId = searchId,
                Query = "query",
                Revision = 2,
                ResultCount = 1,
                IsComplete = true,
                CompletedAtUtc = completed.ToUnixTimeMilliseconds(),
                ResultPersistenceState = "Complete",
            });
            await TestPersistenceWriter.SeedSearchResultAsync(context, new SearchResultEntity
            {
                SearchJobId = searchId,
                Sequence = 1,
                Revision = 1,
                Username = "peer",
                RemoteFilename = "file.mp3",
                SizeBytes = 1,
                Extension = ".mp3",
                ObservedAtUtc = completed.ToUnixTimeMilliseconds(),
            });
            await context.SaveChangesAsync();
        }

        var options = new PersistenceRetentionOptions
        {
            CompletedJobHistoryAge = TimeSpan.FromDays(30),
            UnsuccessfulJobHistoryAge = TimeSpan.FromDays(30),
            SearchResultAge = TimeSpan.FromDays(90),
            TransferHistoryAge = null,
            BatchSize = 10,
        };
        RetentionResult first = await new RetentionService(
            database.Writes,
            options,
            new FixedTimeProvider(now)).RunBatchAsync();

        Assert.AreEqual(0, first.PrunedJobs);
        await using (var context = await database.Factory.CreateDbContextAsync())
        {
            Assert.AreEqual(2, await context.Jobs.CountAsync(), "The album keeps its search step.");
            Assert.AreEqual(1, await context.SearchResults.CountAsync(row => row.SearchJobId == searchId));
        }

        RetentionResult second = await new RetentionService(
            database.Writes,
            options,
            new FixedTimeProvider(now.AddDays(60))).RunBatchAsync();
        Assert.AreEqual(2, second.PrunedJobs);
        Assert.AreEqual(1, second.PrunedSearchResults);
        await using var verify = await database.Factory.CreateDbContextAsync();
        Assert.AreEqual(0, await verify.Jobs.CountAsync());
    }

    [TestMethod]
    public async Task RetentionPrunesSearchBatchWithConstantDatabaseCommands()
    {
        await using var database = new TemporaryDatabase(countCommands: true);
        await database.Initializer.InitializeAsync();
        var now = new DateTimeOffset(2035, 8, 1, 0, 0, 0, TimeSpan.Zero);
        Guid runtimeId = Guid.NewGuid();
        await using (var context = await database.Factory.CreateDbContextAsync())
        {
            context.RuntimeSessions.Add(new RuntimeSessionEntity
            {
                Id = runtimeId,
                StartedAtUtc = now.AddDays(-60).ToUnixTimeMilliseconds(),
                Version = "test",
            });
            for (int index = 0; index < 50; index++)
            {
                Guid searchId = Guid.NewGuid();
                context.Jobs.Add(JobRow(
                    searchId,
                    runtimeId,
                    index + 1,
                    "Terminal",
                    now.AddDays(-40),
                    now.AddDays(-40),
                    "Search"));
                context.SearchJobs.Add(new SearchJobEntity
                {
                    JobId = searchId,
                    Query = $"query-{index}",
                    Revision = 2,
                    ResultCount = 1,
                    IsComplete = true,
                    CompletedAtUtc = now.AddDays(-40).ToUnixTimeMilliseconds(),
                    ResultPersistenceState = "Complete",
                });
                await TestPersistenceWriter.SeedSearchResultAsync(context, new SearchResultEntity
                {
                    SearchJobId = searchId,
                    Sequence = 1,
                    Revision = 1,
                    Username = "peer",
                    RemoteFilename = $"file-{index}.mp3",
                    SizeBytes = 1,
                    Extension = ".mp3",
                    ObservedAtUtc = now.AddDays(-40).ToUnixTimeMilliseconds(),
                });
            }
            await context.SaveChangesAsync();
        }

        database.CommandCounter!.Reset();
        var retention = new RetentionService(database.Writes, new PersistenceRetentionOptions
        {
            CompletedJobHistoryAge = null,
            UnsuccessfulJobHistoryAge = null,
            SearchResultAge = TimeSpan.FromDays(30),
            TransferHistoryAge = null,
            BatchSize = 50,
        }, new FixedTimeProvider(now));

        RetentionResult result = await retention.RunBatchAsync();

        Assert.AreEqual(50, result.PrunedSearchResults);
        Assert.AreEqual(50, result.SearchesMarkedPruned);
        Assert.IsTrue(
            database.CommandCounter.Executed <= 8,
            $"Search retention executed {database.CommandCounter.Executed} database commands.");
    }

    private static string Scalar(SockseekDbContext context, string sql)
    {
        using var command = context.Database.GetDbConnection().CreateCommand();
        command.CommandText = sql;
        return Convert.ToString(command.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture) ?? "";
    }

    private static List<string> QueryStrings(SockseekDbContext context, string sql)
    {
        using var command = context.Database.GetDbConnection().CreateCommand();
        command.CommandText = sql;
        using var reader = command.ExecuteReader();
        var values = new List<string>();
        while (reader.Read())
            values.Add(reader.GetString(0));
        return values;
    }

    private static JobEntity JobRow(
        Guid id,
        Guid runtimeId,
        long displayId,
        string lifecycle,
        DateTimeOffset created,
        DateTimeOffset? completed,
        string kind = "Song")
        => new()
        {
            Id = id,
            WorkflowId = Guid.NewGuid(),
            LastRuntimeId = runtimeId,
            LastSequence = 1,
            DisplayId = displayId,
            Kind = kind,
            LifecycleState = lifecycle,
            ActivityPhase = lifecycle == "Terminal" ? "None" : "Downloading",
            TerminalOutcome = lifecycle == "Terminal" ? "Succeeded" : "None",
            SkipReason = "None",
            CancellationSource = "None",
            FailureReason = "None",
            CreatedAtUtc = created.ToUnixTimeMilliseconds(),
            StartedAtUtc = created.ToUnixTimeMilliseconds(),
            UpdatedAtUtc = (completed ?? created).ToUnixTimeMilliseconds(),
            CompletedAtUtc = completed?.ToUnixTimeMilliseconds(),
            Revision = 1,
            PayloadSchemaVersion = 1,
        };

    private sealed class TemporaryDatabase : IAsyncDisposable
    {
        private readonly string directory = Path.Combine(Path.GetTempPath(), "sockseek-persistence-tests", Guid.NewGuid().ToString("N"));

        public TemporaryDatabase(bool countCommands = false)
        {
            Directory.CreateDirectory(directory);
            var options = new SockseekSqliteOptions(Path.Combine(directory, "sockseek.db"));
            Options = options;
            Owner = SqliteDatabaseOwner.Acquire(options);
            DbContextOptions<SockseekDbContext> contextOptions = SockseekDbContextOptions.Create(options);
            if (countCommands)
            {
                CommandCounter = new CountingCommandInterceptor();
                contextOptions = new DbContextOptionsBuilder<SockseekDbContext>(contextOptions)
                    .AddInterceptors(CommandCounter)
                    .Options;
            }
            Factory = new SockseekDbContextFactory(contextOptions);
            Initializer = new SqliteInitializer(Factory, options, Owner);
        }

        public SockseekSqliteOptions Options { get; }
        public SqliteDatabaseOwner Owner { get; }
        public SockseekDbContextFactory Factory { get; }
        public SqliteInitializer Initializer { get; }
        public CountingCommandInterceptor? CommandCounter { get; }
        private TestPersistenceWriter? writer;
        public PersistenceInbox Writes => (writer ??= new TestPersistenceWriter(Factory)).Inbox;

        public async ValueTask DisposeAsync()
        {
            if (writer != null) await writer.DisposeAsync();
            Owner.Dispose();
            Sockseek.Persistence.Sqlite.SqliteConnectionPool.Clear(Options);
            if (Directory.Exists(directory))
                Directory.Delete(directory, recursive: true);
        }
    }

    private sealed class CountingCommandInterceptor : DbCommandInterceptor
    {
        private int executed;

        public int Executed => Volatile.Read(ref executed);

        public void Reset() => Volatile.Write(ref executed, 0);

        public override InterceptionResult<DbDataReader> ReaderExecuting(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<DbDataReader> result)
        {
            Interlocked.Increment(ref executed);
            return result;
        }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref executed);
            return ValueTask.FromResult(result);
        }

        public override InterceptionResult<int> NonQueryExecuting(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<int> result)
        {
            Interlocked.Increment(ref executed);
            return result;
        }

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref executed);
            return ValueTask.FromResult(result);
        }

        public override InterceptionResult<object> ScalarExecuting(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<object> result)
        {
            Interlocked.Increment(ref executed);
            return result;
        }

        public override ValueTask<InterceptionResult<object>> ScalarExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<object> result,
            CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref executed);
            return ValueTask.FromResult(result);
        }
    }

    private sealed class MutableTimeProvider(DateTimeOffset utcNow) : TimeProvider
    {
        private DateTimeOffset current = utcNow;

        public override DateTimeOffset GetUtcNow() => current;

        public void Advance(TimeSpan amount) => current += amount;
    }

    private sealed class FixedTimeProvider(DateTimeOffset utcNow) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => utcNow;
    }
}
