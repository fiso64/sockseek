using Microsoft.Extensions.DependencyInjection;
using Sockseek.Api;
using Sockseek.Core.Settings;
using Sockseek.Server.Wishlists;

namespace Sockseek.Server.Tests;

[TestClass]
public sealed class WishlistTests
{
    [TestMethod]
    public async Task ItemsAreCheckedUntilFound_AndAWrongDownloadIsSearchedForAgainWithoutItsPeer()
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
            Engine = new EngineSettings { MockFilesDir = Path.GetDirectoryName(mockFiles), MockFilesReadTags = false,
                LogLevel = Microsoft.Extensions.Logging.LogLevel.None },
            DefaultDownload = new DownloadSettings { Output = { ParentDir = output } },
            Persistence = new ServerPersistenceOptions { Enabled = true, DataDirectory = Path.Combine(directory, "data") },
        };
        try
        {
            await using var app = global::Tests.TestServerHost.Build([], options, "http://127.0.0.1:0");
            var changed = new SemaphoreSlim(0);
            app.Services.GetRequiredService<EngineStateStore>().StateBatchPublished += _ => changed.Release();
            // Scheduled checks are due at once, so the test sees one without waiting an interval.
            app.Services.GetRequiredService<WishlistService>().CheckInterval = TimeSpan.FromMilliseconds(200);
            await app.StartAsync();
            using var http = await global::Tests.TestServerHost.CreateHttpClientAsync(app);
            var client = new SockseekApiClient(http);

            async Task<WishlistItemDto> ItemAsync(Guid wishlistId, Guid itemId, Func<WishlistItemDto, bool> reached)
            {
                using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
                while (true)
                {
                    var item = (await client.GetWishlistItemsAsync(wishlistId)).Single(row => row.ItemId == itemId);
                    if (reached(item)) return item;
                    await changed.WaitAsync(deadline.Token);
                }
            }

            var downloads = await client.CreateWishlistAsync(new WishlistSettingsDto("Downloads"));
            var wanted = await client.AddWishlistItemAsync(downloads.WishlistId,
                new WishlistItemRequestDto(new SongJobDraftDto(new SongQueryDto("Artist", "Wanted Track"))));
            wanted = await ItemAsync(downloads.WishlistId, wanted.ItemId, item => item.State == WishlistItemState.Fulfilled);
            Assert.IsTrue(wanted.HasNews);
            Assert.AreEqual(JobTerminalOutcome.Succeeded, wanted.Job!.Lifecycle.TerminalOutcome);
            string downloaded = Directory.EnumerateFiles(output, "*.mp3", SearchOption.AllDirectories).Single();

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
                new WishlistItemRequestDto(new ExtractJobDraftDto("https://example.invalid/playlist", "youtube"))));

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
            await app.StopAsync();
        }
        finally
        {
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
    }
}
