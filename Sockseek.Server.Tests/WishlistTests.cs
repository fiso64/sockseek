using Microsoft.Extensions.DependencyInjection;
using Sockseek.Api;
using Sockseek.Core.Settings;
using Sockseek.Server.Wishlists;

namespace Sockseek.Server.Tests;

[TestClass]
public sealed class WishlistTests
{
    [TestMethod]
    public Task ItemsAreCheckedUntilFound_AndAWrongDownloadIsSearchedForAgainWithoutItsPeer()
        // Scheduled checks are due at once, so the test sees one without waiting an interval.
        => RunAsync(TimeSpan.FromMilliseconds(200), async (client, changed, output) =>
        {
            async Task<WishlistItemDto> ItemAsync(Guid wishlistId, Guid itemId, Func<WishlistItemDto, bool> reached)
            {
                using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
                while (true)
                {
                    var item = (await client.GetWishlistItemsAsync(wishlistId)).Single(row => row.ItemId == itemId);
                    if (reached(item)) return item;
                    try { await changed.WaitAsync(deadline.Token); }
                    catch (OperationCanceledException)
                    {
                        // What it was instead says which step went wrong.
                        throw new AssertFailedException($"The item stayed {item.State}, checking: {item.Checking}, news: {item.HasNews}, "
                            + $"checked: {item.LastCheckedAtUtc:O}, job: {item.Job?.Lifecycle.TerminalOutcome} {item.Job?.Lifecycle.FailureReason} {item.Job?.Lifecycle.SkipReason}");
                    }
                }
            }

            var downloads = await client.CreateWishlistAsync(new WishlistSettingsDto("Downloads"));
            var wanted = await client.AddWishlistItemAsync(downloads.WishlistId,
                new WishlistItemRequestDto(new SongJobDraftDto(new SongQueryDto("Artist", "Wanted Track"))));
            wanted = await ItemAsync(downloads.WishlistId, wanted.ItemId, item => item.State == WishlistItemState.Fulfilled);
            Assert.IsTrue(wanted.HasNews);
            Assert.AreEqual(JobTerminalOutcome.Succeeded, wanted.Job!.Lifecycle.TerminalOutcome);
            string downloaded = Directory.EnumerateFiles(output, "*.mp3", SearchOption.AllDirectories).Single();

            // Another wishlist wanting the same song is told by the server's record, without a search.
            var second = await client.CreateWishlistAsync(new WishlistSettingsDto("Second"));
            var same = await client.AddWishlistItemAsync(second.WishlistId,
                new WishlistItemRequestDto(new SongJobDraftDto(new SongQueryDto("ARTIST", "wanted track"))));
            same = await ItemAsync(second.WishlistId, same.ItemId, item => item.State == WishlistItemState.Fulfilled);
            var skipped = ((SongJobPayloadDto)(await client.GetJobDetailAsync(same.Job!.JobId))!.Payload!).File;
            Assert.AreEqual((ServerExistingFileSource.DownloadRecord, downloaded), (skipped.ExistingFileSource, skipped.DownloadPath));
            Assert.IsNotNull(skipped.RecordedAtUtc);
            // Notes and settings are saved apart: neither save touches the other.
            await client.UpdateWishlistNotesAsync(second.WishlistId, "that mix\nfrom the radio\n");
            second = await client.UpdateWishlistAsync(second.WishlistId, second.Settings with { Automatic = false });
            Assert.AreEqual(("that mix\nfrom the radio", false), (second.Notes, second.Settings.Automatic));
            await client.DeleteWishlistAsync(second.WishlistId);

            // Nothing shares it: the item waits, keeps no run, and is checked again on the interval.
            var missing = await client.AddWishlistItemAsync(downloads.WishlistId,
                new WishlistItemRequestDto(new SongJobDraftDto(new SongQueryDto("Nobody", "Unshared Track"))));
            missing = await ItemAsync(downloads.WishlistId, missing.ItemId, item => item.LastCheckedAtUtc != null && !item.Checking);
            Assert.AreEqual(WishlistItemState.Waiting, missing.State);
            Assert.IsNull(missing.Job);
            var first = missing.LastCheckedAtUtc;
            missing = await ItemAsync(downloads.WishlistId, missing.ItemId, item => item.LastCheckedAtUtc > first);
            Assert.AreEqual(WishlistItemState.Waiting, missing.State);

            var listed = (await client.GetWishlistsAsync()).Single();
            Assert.AreEqual((2, 1, 1), (listed.ItemCount, listed.WaitingCount, listed.NewCount));

            // The only peer is excluded, so the item goes back to waiting and remembers why.
            var wrong = await client.MarkWrongDownloadAsync(wanted.Job.JobId, new WrongDownloadRequestDto(DeleteFiles: true));
            Assert.AreEqual("local", wrong.BannedUsername);
            Assert.AreEqual(1, wrong.DeletedFileCount);
            Assert.AreEqual(wanted.ItemId, wrong.WishlistItemId);
            Assert.IsFalse(File.Exists(downloaded));
            wanted = await ItemAsync(downloads.WishlistId, wanted.ItemId,
                item => item.State == WishlistItemState.Waiting && item.LastCheckedAtUtc > wanted.LastCheckedAtUtc && !item.Checking);
            CollectionAssert.Contains(wanted.Request.Job.DownloadSettings!.Search!.NecessaryCond!.BannedUsers!.Append!.ToArray(), "local");

            // Search-only results are one search, opened from the item and replaced by the next check that finds something.
            var searched = await client.CreateWishlistAsync(new WishlistSettingsDto("Searched", WishlistFoundAction.SearchOnly, Automatic: false));
            var entry = await client.AddWishlistItemAsync(searched.WishlistId,
                new WishlistItemRequestDto(new SongJobDraftDto(new SongQueryDto("Artist", "Wanted Track"))));
            entry = await ItemAsync(searched.WishlistId, entry.ItemId, item => item.State == WishlistItemState.Found);
            Assert.AreEqual(ServerJobKind.Search, entry.Job!.Display.Kind);
            Guid firstEntry = entry.Job.JobId;
            // The search history holds the user's own searches, not the wishlist's.
            Assert.IsFalse((await client.GetJobsAsync(new JobQuery(null, null, ServerJobKind.Search, null, IncludeAll: false)))
                .Any(job => job.JobId == firstEntry));
            // Running the item's job again is the wishlist's doing: the item follows the new run.
            Assert.IsNotNull(await client.RerunSubmissionAsync(entry.Job.Display.SubmissionId!.Value));
            entry = await ItemAsync(searched.WishlistId, entry.ItemId, item => item.Job?.JobId != firstEntry && !item.Checking);
            Assert.AreEqual(WishlistItemState.Found, entry.State);
            Assert.AreEqual(0, (await client.LookupJobsAsync(new JobLookupRequestDto([firstEntry]))).Count);
            await Assert.ThrowsExactlyAsync<SockseekApiRequestException>(() => client.AddWishlistItemAsync(searched.WishlistId,
                new WishlistItemRequestDto(new ExtractJobDraftDto("https://example.invalid/playlist", ServerInputType.YouTube))));

            // Found means results that pass the item's conditions, not any answer at all.
            var filtered = await client.AddWishlistItemAsync(searched.WishlistId,
                new WishlistItemRequestDto(new SongJobDraftDto(new SongQueryDto("Artist", "Wanted Track"),
                    DownloadSettings: new DownloadSettingsPatchDto(Search: new SearchSettingsPatchDto(NecessaryCond:
                        new FileConditionsPatchDto(BannedUsers: new CollectionPatchDto<string>(Replace: ["local"])))))));
            filtered = await ItemAsync(searched.WishlistId, filtered.ItemId, item => item.LastCheckedAtUtc != null && !item.Checking);
            Assert.IsTrue(filtered is { State: WishlistItemState.Waiting, HasNews: false, Job: null });
            await client.DeleteWishlistItemAsync(filtered.ItemId);

            // A wishlist can leave new items for the next check.
            await client.UpdateWishlistAsync(searched.WishlistId, searched.Settings with { SearchOnAdd = false });
            var later = await client.AddWishlistItemAsync(searched.WishlistId,
                new WishlistItemRequestDto(new SongJobDraftDto(new SongQueryDto("Artist", "Later Track"))));
            Assert.IsTrue(later is { Checking: false, LastCheckedAtUtc: null, Job: null, State: WishlistItemState.Waiting });
            later = await client.UpdateWishlistItemAsync(later.ItemId, later.Request);
            Assert.IsTrue(later is { Checking: false, LastCheckedAtUtc: null, Job: null, State: WishlistItemState.Waiting });
            // Only the schedule runs it once the wishlist is automatic; its results stay out of the search history too.
            await client.UpdateWishlistAsync(searched.WishlistId, searched.Settings with { SearchOnAdd = false, Automatic = true });
            later = await ItemAsync(searched.WishlistId, later.ItemId, item => item.State == WishlistItemState.Found);
            Assert.AreEqual(ServerJobKind.Search, later.Job!.Display.Kind);
            Assert.IsFalse((await client.GetJobsAsync(new JobQuery(null, null, ServerJobKind.Search, null, IncludeAll: false)))
                .Any(job => job.JobId == later.Job.JobId));
            // Clearing the search history leaves the wishlist's results; removing the item takes them along.
            await client.DeleteCompletedJobsAsync(CompletedJobCategory.Searches);
            Assert.AreEqual(1, (await client.LookupJobsAsync(new JobLookupRequestDto([later.Job.JobId]))).Count);
            await client.DeleteWishlistItemAsync(later.ItemId);
            Assert.AreEqual(0, (await client.LookupJobsAsync(new JobLookupRequestDto([later.Job.JobId]))).Count);

            await client.DeleteWishlistAsync(downloads.WishlistId);
            Assert.AreEqual(searched.WishlistId, (await client.GetWishlistsAsync()).Single().WishlistId);
        });

    [TestMethod]
    public Task ASourceIsReadForItsSongs_WhichAreCheckedAndExcludedOneByOne()
        => RunAsync(null, async (client, changed, output) =>
        {
            // A source is read for its songs, which are items of their own under it.
            var sourced = await client.CreateWishlistAsync(new WishlistSettingsDto("Sourced", Automatic: false));
            var source = await client.AddWishlistItemAsync(sourced.WishlistId, new WishlistItemRequestDto(
                new ExtractJobDraftDto("songs.txt", ServerInputType.List, InputText: "s:\"Artist - Wanted Track\"\ns:\"Nobody - Absent Track\"\ns:\"Artist - Later Track\"\n")));
            async Task<IReadOnlyList<WishlistItemDto>> MembersAsync(Func<IReadOnlyList<WishlistItemDto>, bool> reached)
            {
                using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
                while (true)
                {
                    var members = await client.GetWishlistItemMembersAsync(source.ItemId);
                    if (reached(members)) return members;
                    await changed.WaitAsync(deadline.Token);
                }
            }
            var songs = await MembersAsync(members => members.Count == 3 && members.All(member => member.LastCheckedAtUtc != null && !member.Checking));
            CollectionAssert.AreEqual(new[] { "Wanted Track", "Absent Track", "Later Track" },
                songs.Select(member => ((SongJobDraftDto)member.Request.Job).SongQuery.Title).ToArray());
            CollectionAssert.AreEqual(new[] { WishlistItemState.Fulfilled, WishlistItemState.Waiting, WishlistItemState.Fulfilled },
                songs.Select(member => member.State).ToArray());
            Assert.IsTrue(songs.All(member => member.ParentItemId == source.ItemId));
            // The three ran as one job of the source's list; the one that found nothing shows none, as any item.
            Assert.IsNull(songs[1].Job);
            Assert.AreEqual(1, songs.Where(member => member.Job != null).Select(member => member.Job!.Display.SubmissionId).Distinct().Count());
            source = (await client.GetWishlistItemsAsync(sourced.WishlistId)).Single();
            Assert.AreEqual((3, 1, 0, WishlistItemState.Waiting),
                (source.MemberCount, source.WaitingMemberCount, source.ExcludedMemberCount, source.State));
            // The wishlist holds one item, and what remains is counted through the source.
            Assert.AreEqual((1, 1), ((await client.GetWishlistsAsync()).Single(row => row.WishlistId == sourced.WishlistId) is var counted
                ? (counted.ItemCount, counted.WaitingCount) : default));

            // An export holds what is still wanted, follows changes, and leaves files alone that are not its own.
            string export = Path.Combine(output, "export.txt"), own = Path.Combine(output, "own.txt");
            Directory.CreateDirectory(output);
            await File.WriteAllTextAsync(own, "Artist - Album\n");
            foreach (string refused in new[] { own, "relative.txt" })
                await Assert.ThrowsExactlyAsync<SockseekApiRequestException>(() => client.UpdateWishlistAsync(sourced.WishlistId, sourced.Settings with { ExportPath = refused }));
            Assert.AreEqual("Artist - Album\n", await File.ReadAllTextAsync(own));
            sourced = await client.UpdateWishlistAsync(sourced.WishlistId, sourced.Settings with { ExportPath = export });
            CollectionAssert.AreEqual(new[] { "s:Nobody - Absent Track" }, Lines().Where(line => !line.StartsWith('#')).ToArray());
            await Assert.ThrowsExactlyAsync<SockseekApiRequestException>(() => client.AddWishlistItemAsync(sourced.WishlistId,
                new WishlistItemRequestDto(new ExtractJobDraftDto(export, ServerInputType.List))));
            using (var watcher = new FileSystemWatcher(output) { NotifyFilter = NotifyFilters.FileName })
            {
                var written = new TaskCompletionSource();
                watcher.Renamed += (_, _) => { if (Lines().Contains("# a note")) written.TrySetResult(); };
                watcher.EnableRaisingEvents = true;
                await client.UpdateWishlistNotesAsync(sourced.WishlistId, "a note");
                await written.Task.WaitAsync(TimeSpan.FromSeconds(20));
            }
            string[] Lines() => [.. File.ReadAllLines(export).Where(line => line.Length > 0)];

            // Checking the missing one alone reads the source again and searches for nothing else.
            var unshared = songs[1];
            await client.RunWishlistItemAsync(unshared.ItemId);
            songs = await MembersAsync(members => members[1].LastCheckedAtUtc > unshared.LastCheckedAtUtc && !members[1].Checking);
            Assert.AreEqual(songs[0].Job!.JobId, (await client.GetWishlistItemMembersAsync(source.ItemId))[0].Job!.JobId);
            // It found nothing again: the list read for it alone is not kept.
            Assert.IsNull(songs[1].Job);

            // An excluded song is neither wanted nor counted, and stays out when the source is read again.
            await client.SetWishlistItemExcludedAsync(unshared.ItemId, true);
            await client.RunWishlistAsync(sourced.WishlistId);
            source = (await client.GetWishlistItemsAsync(sourced.WishlistId)).Single();
            Assert.AreEqual((2, 0, 1, WishlistItemState.Fulfilled),
                (source.MemberCount, source.WaitingMemberCount, source.ExcludedMemberCount, source.State));
            Assert.IsTrue((await client.GetWishlistItemMembersAsync(source.ItemId))[1].Excluded);
            await Assert.ThrowsExactlyAsync<SockseekApiRequestException>(() => client.DeleteWishlistItemAsync(unshared.ItemId));
            await client.DeleteWishlistItemAsync(source.ItemId);
            Assert.AreEqual(0, (await client.GetWishlistsAsync()).Single(row => row.WishlistId == sourced.WishlistId).ItemCount);

            // What a review of a source leaves unchosen is excluded from the start.
            var upload = await client.UploadInputArtifactAsync(new MemoryStream(
                "s:\"Artist - Wanted Track\"\ns:\"Nobody - Absent Track\"\ns:\"Artist - Later Track\"\n"u8.ToArray()), "songs.txt");
            var draft = new ExtractJobDraftDto(ArtifactId: upload.ArtifactId);
            var preview = (await client.CreateJobPreviewAsync(new JobRequestDto(draft))).Preview;
            preview = (await client.GetJobPreviewAsync(preview.PreviewId, waitForCompletion: true))!;
            source = await client.AddWishlistItemAsync(sourced.WishlistId, new WishlistItemRequestDto(draft), review: new WishlistReviewDto(
                preview.PreviewId, preview.Revision, new RefSelectionExpressionDto(RefSelectionMode.AllExcept, []),
                [new JobPreviewSelectionOverrideDto("0/result/1", false)]));
            songs = await MembersAsync(members => members.Count == 3 && members.All(member => member.Excluded || member.State == WishlistItemState.Fulfilled));
            CollectionAssert.AreEqual(new[] { false, true, false }, songs.Select(member => member.Excluded).ToArray());
            Assert.IsNull(songs[1].Job);
            // A review of the item starts from that, and saving it excludes exactly what it leaves unchosen.
            upload = await client.UploadInputArtifactAsync(new MemoryStream(
                "s:\"Artist - Wanted Track\"\ns:\"Nobody - Absent Track\"\ns:\"Artist - Later Track\"\n"u8.ToArray()), "songs.txt");
            draft = new ExtractJobDraftDto(ArtifactId: upload.ArtifactId);
            preview = (await client.CreateJobPreviewAsync(new JobRequestDto(draft))).Preview;
            preview = (await client.GetJobPreviewAsync(preview.PreviewId, waitForCompletion: true))!;
            CollectionAssert.AreEqual(new[] { "0/result/1/result" },
                (await client.GetWishlistItemExcludedPreviewRowsAsync(source.ItemId, preview.PreviewId, preview.Revision)).ToArray());
            // Without searching on add, what it takes back waits for the next check.
            await client.UpdateWishlistAsync(sourced.WishlistId, sourced.Settings with { SearchOnAdd = false });
            await client.UpdateWishlistItemAsync(source.ItemId, new WishlistItemRequestDto(draft), review: new WishlistReviewDto(
                preview.PreviewId, preview.Revision, new RefSelectionExpressionDto(RefSelectionMode.AllExcept, []),
                [new JobPreviewSelectionOverrideDto("0/result/2", false)]));
            songs = await client.GetWishlistItemMembersAsync(source.ItemId);
            CollectionAssert.AreEqual(new[] { false, false, true }, songs.Select(member => member.Excluded).ToArray());
            Assert.IsTrue(songs[1] is { Checking: false, LastCheckedAtUtc: null, Job: null });
            await client.UpdateWishlistAsync(sourced.WishlistId, sourced.Settings);

            // Added for what is new, a source leaves out all it lists at first.
            await client.DeleteWishlistItemAsync(source.ItemId);
            source = await client.AddWishlistItemAsync(sourced.WishlistId, new WishlistItemRequestDto(draft), newOnly: true);
            Assert.IsTrue((await client.GetWishlistItemMembersAsync(source.ItemId)) is { Count: 3 } left && left.All(member => member.Excluded && member.Job == null));
            // With nothing left to look for, it is done.
            Assert.AreEqual(WishlistItemState.Fulfilled, (await client.GetWishlistItemAsync(source.ItemId)).State);
            // Changed for what is new, it leaves out what it did not list before and keeps the rest as it was.
            await client.UpdateWishlistAsync(sourced.WishlistId, sourced.Settings with { SearchOnAdd = false });
            await client.SetWishlistItemExcludedAsync((await client.GetWishlistItemMembersAsync(source.ItemId))[1].ItemId, false);
            async Task<string> ListingAsync(string text, bool? newOnly)
            {
                await client.UpdateWishlistItemAsync(source.ItemId, new WishlistItemRequestDto(new ExtractJobDraftDto("songs.txt", ServerInputType.List,
                    InputText: string.Concat(text.Split(", ").Select(title => $"s:\"Nobody - {title}\"\n")))), newOnly: newOnly);
                return string.Join(", ", (await client.GetWishlistItemMembersAsync(source.ItemId))
                    .Where(member => ((SongJobDraftDto)member.Request.Job).SongQuery.Artist == "Nobody")
                    .Select(member => (member.Excluded ? "-" : "+") + ((SongJobDraftDto)member.Request.Job).SongQuery.Title));
            }
            Assert.AreEqual("+Absent Track, -Second", await ListingAsync("Absent Track, Second", newOnly: true));
            Assert.AreEqual("+Absent Track, -Second, +Third", await ListingAsync("Absent Track, Second, Third", newOnly: null));
            // Until it could be read, a source added for what is new says so, and a review of it starts with nothing wanted.
            var unread = await client.AddWishlistItemAsync(sourced.WishlistId, new WishlistItemRequestDto(
                new ExtractJobDraftDto(Path.Combine(output, "missing.txt"), ServerInputType.List)), newOnly: true);
            Assert.IsTrue((await client.GetWishlistItemAsync(unread.ItemId)).NewOnly);
            Assert.HasCount(3, await client.GetWishlistItemExcludedPreviewRowsAsync(unread.ItemId, preview.PreviewId, preview.Revision));
            Assert.IsEmpty(await client.GetWishlistItemExcludedPreviewRowsAsync(unread.ItemId, preview.PreviewId, preview.Revision, newOnly: false));
            Assert.IsFalse((await client.GetWishlistItemAsync(source.ItemId)).NewOnly);
            // An item is read by itself as it is listed.
            Assert.AreEqual(source.ItemId, (await client.GetWishlistItemAsync(source.ItemId)).ItemId);
            Assert.AreEqual(sourced.WishlistId, (await client.GetWishlistAsync(sourced.WishlistId)).WishlistId);
        });

    private static async Task RunAsync(TimeSpan? checkInterval, Func<SockseekApiClient, SemaphoreSlim, string, Task> test)
    {
        string directory = Path.Combine(Path.GetTempPath(), "sockseek-wishlists", Guid.NewGuid().ToString("N"));
        string mockFiles = Path.Combine(directory, "mock-files", "Artist");
        string output = Path.Combine(directory, "output");
        Directory.CreateDirectory(mockFiles);
        await File.WriteAllTextAsync(Path.Combine(mockFiles, "Artist - Wanted Track.mp3"), "audio");
        await File.WriteAllTextAsync(Path.Combine(mockFiles, "Artist - Later Track.mp3"), "audio");
        var options = new ServerOptions
        {
            ConfigDir = directory,
            // The schedule here searches every 200 ms: far past the engine's usual search rate.
            Engine = new EngineSettings { MockFilesDir = Path.GetDirectoryName(mockFiles), MockFilesReadTags = false, SearchesPerTime = 10_000,
                LogLevel = Microsoft.Extensions.Logging.LogLevel.None },
            DefaultDownload = new DownloadSettings { Output = { ParentDir = output } },
            Persistence = new ServerPersistenceOptions { Enabled = true, DataDirectory = Path.Combine(directory, "data") },
        };
        try
        {
            await using var app = global::Tests.TestServerHost.Build([], options, "http://127.0.0.1:0");
            var changed = new SemaphoreSlim(0);
            app.Services.GetRequiredService<EngineStateStore>().StateBatchPublished += _ => changed.Release();
            app.Services.GetRequiredService<WishlistService>().CheckInterval = checkInterval;
            await app.StartAsync();
            using var http = await global::Tests.TestServerHost.CreateHttpClientAsync(app);
            await test(new SockseekApiClient(http), changed, output);
            await app.StopAsync();
        }
        finally
        {
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
    }
}
