using Microsoft.Extensions.DependencyInjection;
using Sockseek.Api;
using Sockseek.Core.Extractors;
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

            // The only peer is excluded, so the item goes back to waiting and remembers why. That the download was
            // cleared from the downloads list since makes no difference.
            await client.RemoveTransfersAsync(new RemoveTransfersRequestDto(TransferDirection.Download));
            var wrong = await client.MarkWrongDownloadAsync(wanted.Job.JobId, new WrongDownloadRequestDto(DeleteFiles: true));
            Assert.AreEqual("local", wrong.BannedUsername);
            Assert.AreEqual(1, wrong.DeletedFileCount);
            Assert.AreEqual(wanted.ItemId, wrong.WishlistItemId);
            Assert.IsFalse(File.Exists(downloaded));
            wanted = await ItemAsync(downloads.WishlistId, wanted.ItemId,
                item => item.State == WishlistItemState.Waiting && item.LastCheckedAtUtc > wanted.LastCheckedAtUtc && !item.Checking);
            CollectionAssert.Contains(wanted.Request.Job.DownloadSettings!.Search!.NecessaryCond!.BannedUsers!.Append!.ToArray(), "local");

            // Given up instead, an item the user added is not wanted any more.
            var unwanted = await client.AddWishlistItemAsync(downloads.WishlistId,
                new WishlistItemRequestDto(new SongJobDraftDto(new SongQueryDto("Artist", "Later Track"))));
            unwanted = await ItemAsync(downloads.WishlistId, unwanted.ItemId, item => item.State == WishlistItemState.Fulfilled);
            Assert.AreEqual(new JobWishlistItemDto(downloads.WishlistId, unwanted.ItemId, null, false),
                (await client.GetJobDetailAsync(unwanted.Job!.JobId))!.WishlistItem);
            // It is edited as it was added, without what the wishlist adds to it.
            Assert.IsNull((await client.GetJobRerunDraftAsync(unwanted.Job.JobId)).DownloadSettings);
            wrong = await client.MarkWrongDownloadAsync(unwanted.Job.JobId, new WrongDownloadRequestDto(DeleteFiles: true, SearchAgain: false));
            Assert.AreEqual((null, null, 1), (wrong.Job, wrong.BannedUsername, wrong.DeletedFileCount));
            Assert.IsFalse((await client.GetWishlistItemsAsync(downloads.WishlistId)).Any(item => item.ItemId == unwanted.ItemId));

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
                new ExtractJobDraftDto("songs.txt", ServerInputType.List, InputText: "s:\"Artist - Wanted Track\"\ns:\"Nobody - Absent Track\"\ns:\"artist=Artist, title=Later Track, artist-maybe-wrong=true\"  \"banned=someone\"\n")));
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

            // A wrong download that is given up is excluded, and only looked for once it is included again.
            var wrong = await client.MarkWrongDownloadAsync(songs[2].Job!.JobId, new WrongDownloadRequestDto(DeleteFiles: true, SearchAgain: false));
            Assert.AreEqual((null, 1), (wrong.Job, wrong.DeletedFileCount));
            var given = (await client.GetWishlistItemMembersAsync(source.ItemId))[2];
            Assert.IsTrue(given is { Excluded: true, State: WishlistItemState.Waiting, Job: null });
            await client.SetWishlistItemExcludedAsync(given.ItemId, false);
            await client.RunWishlistItemAsync(given.ItemId);
            songs = await MembersAsync(members => members[2] is { State: WishlistItemState.Fulfilled, Checking: false });
            Assert.AreEqual(JobTerminalOutcome.Succeeded, songs[2].Job!.Lifecycle.TerminalOutcome);
            // Edited first, it is searched for as edited, although it was downloaded and is excluded.
            await client.SetWishlistItemExcludedAsync(given.ItemId, true);
            // Refused, the request leaves the song as it was.
            await client.UpdateWishlistAsync(sourced.WishlistId, sourced.Settings with { ProfileNames = ["missing"] });
            await Assert.ThrowsExactlyAsync<SockseekApiRequestException>(() => client.MarkWrongDownloadAsync(songs[2].Job!.JobId, new WrongDownloadRequestDto()));
            Assert.IsTrue((await client.GetWishlistItemMembersAsync(source.ItemId))[2] is { Excluded: true, Edited: false, State: WishlistItemState.Fulfilled });
            await client.UpdateWishlistAsync(sourced.WishlistId, sourced.Settings);
            var edited = await client.GetJobRerunDraftAsync(songs[2].Job!.JobId);
            Assert.IsNull(edited.DownloadSettings);
            edited = edited with { DownloadSettings = new DownloadSettingsPatchDto(Output: new OutputSettingsPatchDto(ParentDir: Path.Combine(output, "edited"))) };
            wrong = await client.MarkWrongDownloadAsync(songs[2].Job!.JobId, new WrongDownloadRequestDto(Edited: edited));
            Assert.AreEqual((source.ItemId, "local"), (songs[2].ParentItemId, wrong.BannedUsername));
            songs = await MembersAsync(members => members[2] is { Excluded: false, State: WishlistItemState.Waiting, Checking: false });
            // The song keeps the edit and stays without its only peer, whatever its line in the file says of peers.
            Assert.IsTrue(songs[2].Edited && !songs[0].Edited);
            CollectionAssert.AreEqual(new[] { "someone" }, songs[2].SourceSettings!.Search!.NecessaryCond!.BannedUsers!.Replace!.ToArray());
            CollectionAssert.AreEqual(new[] { "local" }, songs[2].Request.Job.DownloadSettings!.Search!.NecessaryCond!.BannedUsers!.Append!.ToArray());
            await client.RunWishlistItemAsync(given.ItemId);
            songs = await MembersAsync(members => members[2].LastCheckedAtUtc > songs[2].LastCheckedAtUtc && !members[2].Checking);
            Assert.AreEqual(WishlistItemState.Waiting, songs[2].State);
            // With the peer allowed again it is searched for at once, and saved to where the edit says.
            await client.UpdateWishlistItemAsync(given.ItemId, songs[2].Request with { Job = songs[2].Request.Job with { DownloadSettings = edited.DownloadSettings } });
            songs = await MembersAsync(members => members[2] is { State: WishlistItemState.Fulfilled, Checking: false });
            StringAssert.StartsWith((await client.GetJobDetailAsync(songs[2].Job!.JobId))!.OutputPath, Path.Combine(output, "edited"));
            // Its run again is the item's as well, and what changes around it still reaches it.
            await client.UpdateWishlistAsync(sourced.WishlistId, sourced.Settings with { DownloadSettings = new DownloadSettingsPatchDto(Output: new OutputSettingsPatchDto(NameFormat: "listed/{title}")) });
            var asEdited = await client.RunJobAgainAsync(songs[2].Job!.JobId, edited with { Job = new SongJobDraftDto(new SongQueryDto("Artist", "Later Track"), DownloadAgain: true) });
            songs = await MembersAsync(members => members[2].Job?.JobId == asEdited.JobId && !members[2].Checking);
            StringAssert.StartsWith((await client.GetJobDetailAsync(asEdited.JobId))!.OutputPath, Path.Combine(output, "edited", "listed"));
            // What the source says besides the name stays, although the edit did not give it back.
            Assert.IsTrue(((SongJobDraftDto)songs[2].Request.Job) is { DownloadAgain: true, SongQuery.ArtistMaybeWrong: true });
            await client.UpdateWishlistAsync(sourced.WishlistId, sourced.Settings);

            // Checking the missing one alone reads the source again and searches for nothing else.
            var unshared = songs[1];
            await client.RunWishlistItemAsync(unshared.ItemId);
            songs = await MembersAsync(members => members[1].LastCheckedAtUtc > unshared.LastCheckedAtUtc && !members[1].Checking);
            Assert.AreEqual(songs[0].Job!.JobId, (await client.GetWishlistItemMembersAsync(source.ItemId))[0].Job!.JobId);
            // It found nothing again: the list read for it alone is not kept.
            Assert.IsNull(songs[1].Job);

            // Its name can be corrected, and it is still the song the file lists.
            var named = (SongJobDraftDto)unshared.Request.Job;
            await client.UpdateWishlistItemAsync(unshared.ItemId, unshared.Request with { Job = named with { SongQuery = new SongQueryDto("Artist", "Wanted Track") } });
            songs = await MembersAsync(members => members[1] is { State: WishlistItemState.Fulfilled, Checking: false });
            await client.RunWishlistItemAsync(source.ItemId);
            songs = await MembersAsync(members => members.All(member => !member.Checking));
            Assert.AreEqual((3, unshared.ItemId, "Wanted Track", true),
                (songs.Count, songs[1].ItemId, ((SongJobDraftDto)songs[1].Request.Job).SongQuery.Title, songs[1].Edited));
            Assert.IsFalse((await client.UpdateWishlistItemAsync(unshared.ItemId, unshared.Request)).Edited);
            await Assert.ThrowsExactlyAsync<SockseekApiRequestException>(() => client.UpdateWishlistItemAsync(unshared.ItemId,
                new WishlistItemRequestDto(new AlbumJobDraftDto(new AlbumQueryDto("Artist", "Album")))));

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
            // A downloaded song stays when the source no longer lists it, and then runs again by itself.
            await client.UpdateWishlistItemAsync(source.ItemId, new WishlistItemRequestDto(
                new ExtractJobDraftDto("songs.txt", ServerInputType.List, InputText: "s:\"Nobody - Absent Track\"\n")));
            var unlisted = (await MembersAsync(members => members.All(member => !member.Checking))).Single(member => member is { State: WishlistItemState.Fulfilled, Excluded: false });
            var alone = await client.RunJobAgainAsync(unlisted.Job!.JobId);
            Assert.AreNotEqual(unlisted.Job.JobId, alone.JobId);
            await MembersAsync(members => members.Any(member => member.ItemId == unlisted.ItemId && member.Job?.JobId == alone.JobId && !member.Checking));
            // Called wrong, it is searched for by itself too, and keeps its peer excluded.
            Assert.AreEqual("local", (await client.MarkWrongDownloadAsync(alone.JobId, new WrongDownloadRequestDto())).BannedUsername);
            Assert.IsTrue((await MembersAsync(members => members.Any(member => member.ItemId == unlisted.ItemId && member.State == WishlistItemState.Waiting && !member.Checking)))
                .Single(member => member.ItemId == unlisted.ItemId).Edited);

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
            unread = await client.GetWishlistItemAsync(unread.ItemId);
            Assert.IsNotNull(unread.NewSince);
            Assert.HasCount(3, await client.GetWishlistItemExcludedPreviewRowsAsync(unread.ItemId, preview.PreviewId, preview.Revision));
            Assert.IsEmpty(await client.GetWishlistItemExcludedPreviewRowsAsync(unread.ItemId, preview.PreviewId, preview.Revision, newOnly: false));
            // Run again it is read, and the job that could not read it goes, also with nothing to search for.
            await File.WriteAllTextAsync(Path.Combine(output, "missing.txt"), "s:\"Nobody - Third\"\n");
            var nothing = await Assert.ThrowsExactlyAsync<SockseekApiRequestException>(() => client.RunJobAgainAsync(unread.Job!.JobId));
            Assert.AreEqual(ApiErrorCodes.JobNotRerun, nothing.Code);
            Assert.IsNull((await client.GetWishlistItemAsync(unread.ItemId)).Job);
            // An item is read by itself as it is listed.
            Assert.AreEqual(source.ItemId, (await client.GetWishlistItemAsync(source.ItemId)).ItemId);
            Assert.AreEqual(sourced.WishlistId, (await client.GetWishlistAsync(sourced.WishlistId)).WishlistId);
        });

    [TestMethod]
    public Task AWrongDownloadOfAPlaylist_IsCorrectedInThePlaylistsIndex_WhichAWishlistDoesNotRead()
        => RunAsync(null, async (client, changed, output) =>
        {
            async Task<JobSummaryDto> SongAsync(JobSummaryDto job)
            {
                using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
                while (true)
                {
                    var song = (await client.GetJobsAsync(new JobQuery(null, null, ServerJobKind.Song, null, IncludeAll: true)))
                        .FirstOrDefault(row => row.Display.WorkflowId == job.Display.WorkflowId && row.Lifecycle.LifecycleState == JobLifecycleState.Terminal);
                    if (song != null) return song;
                    await changed.WaitAsync(deadline.Token);
                }
            }
            Task<JobSummaryDto> PlaylistAsync(bool? writeIndex = null) => client.SubmitJobAsync(new JobRequestDto(
                new ExtractJobDraftDto("songs.csv", ServerInputType.CSV, InputText: "artist,title\nArtist,Wanted Track\n",
                    DownloadSettings: new(Output: new(WriteIndex: writeIndex)))));
            async Task<ServerExistingFileSource?> SkippedByAsync(JobSummaryDto skipped)
                => ((SongJobPayloadDto)(await client.GetJobDetailAsync(skipped.JobId))!.Payload!).File.ExistingFileSource;
            var song = await SongAsync(await PlaylistAsync());
            Assert.AreEqual(JobTerminalOutcome.Succeeded, song.Lifecycle.TerminalOutcome);

            // Its only peer is excluded, so nothing replaces it: the playlist still wants it.
            var wrong = await client.MarkWrongDownloadAsync(song.JobId, new WrongDownloadRequestDto(DeleteFiles: true));
            Assert.AreEqual(JobTerminalOutcome.Failed, (await SongAsync(wrong.Job!)).Lifecycle.TerminalOutcome);
            song = await SongAsync(await PlaylistAsync());
            Assert.AreEqual(JobTerminalOutcome.Succeeded, song.Lifecycle.TerminalOutcome);
            // A request that is refused forgets nothing.
            var unknown = (await client.GetJobRerunDraftAsync(song.JobId)) with { ProfileNames = ["missing"] };
            await Assert.ThrowsExactlyAsync<SockseekApiRequestException>(() => client.MarkWrongDownloadAsync(song.JobId, new WrongDownloadRequestDto(Edited: unknown)));
            var skipped = await SongAsync(await PlaylistAsync());
            Assert.AreEqual(ServerExistingFileSource.DownloadRecord, await SkippedByAsync(skipped));
            // Skipped although its file is gone, it is downloaded anyway, also from the same peer.
            foreach (string file in Directory.GetFiles(output, "*.mp3", SearchOption.AllDirectories)) File.Delete(file);
            var anyway = await client.MarkWrongDownloadAsync(skipped.JobId, new WrongDownloadRequestDto(ExcludePeer: false));
            Assert.IsNull(anyway.BannedUsername);
            Assert.AreEqual(JobTerminalOutcome.Succeeded, (await SongAsync(anyway.Job!)).Lifecycle.TerminalOutcome);
            // Given up on a job that was skipped for it, the download itself is what goes. It stays out of the
            // playlist, whose index is read also when it is not written, while a wishlist that asks for it gets it.
            skipped = await SongAsync(await PlaylistAsync());
            wrong = await client.MarkWrongDownloadAsync(skipped.JobId, new WrongDownloadRequestDto(DeleteFiles: true, SearchAgain: false));
            Assert.AreEqual(1, wrong.DeletedFileCount);
            Assert.AreEqual(ServerExistingFileSource.CompletionHistory, await SkippedByAsync(await SongAsync(await PlaylistAsync(writeIndex: false))));
            var wishlist = await client.CreateWishlistAsync(new WishlistSettingsDto("Wanted", Automatic: false));
            async Task<WishlistItemDto> FulfilledAsync(JobDraftDto job)
            {
                using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
                var item = await client.AddWishlistItemAsync(wishlist.WishlistId, new WishlistItemRequestDto(job));
                while ((item = await client.GetWishlistItemAsync(item.ItemId)).State != WishlistItemState.Fulfilled) await changed.WaitAsync(deadline.Token);
                return item;
            }
            await FulfilledAsync(new ExtractJobDraftDto("songs.csv", ServerInputType.CSV, InputText: "artist,title\nArtist,Wanted Track\n"));
            Assert.HasCount(1, Directory.GetFiles(output, "*.mp3", SearchOption.AllDirectories));
            // The server has it on record now, which a wishlist that skips nothing does not go by.
            await client.UpdateWishlistAsync(wishlist.WishlistId, wishlist.Settings with { DownloadSettings = new(Skip: new(SkipExisting: false)) });
            var again = (await FulfilledAsync(new SongJobDraftDto(new SongQueryDto("Artist", "Wanted Track")))).Job!;
            Assert.AreEqual(JobTerminalOutcome.Succeeded, again.Lifecycle.TerminalOutcome);
            Assert.IsNull(await SkippedByAsync(again));
        });

    [TestMethod]
    public Task AnArtistWantedForNewReleases_LeavesOutOlderOnesThatAreListedLater()
    {
        var artists = new Artist([new("Artist", "Old", 20100000, null, null)]);
        return RunAsync(null, async (client, changed, output) =>
        {
            var wishlist = await client.CreateWishlistAsync(new WishlistSettingsDto("New", Automatic: false, SearchOnAdd: false));
            var request = new WishlistItemRequestDto(new ExtractJobDraftDto($"https://musicbrainz.org/artist/{Guid.NewGuid()}", ServerInputType.MusicBrainz));
            var item = await client.AddWishlistItemAsync(wishlist.WishlistId, request, newOnly: true);
            async Task<string> ReadAsync(bool? newOnly = null, WishlistReviewDto? review = null, params CatalogueAlbum[] added)
            {
                artists.Albums = [.. artists.Albums, .. added];
                item = await client.UpdateWishlistItemAsync(item.ItemId, request, review: review, newOnly: newOnly);
                return string.Join(", ", (await client.GetWishlistItemMembersAsync(item.ItemId))
                    .Select(member => (member.Excluded ? "-" : "+") + ((AlbumJobDraftDto)member.Request.Job).AlbumQuery.Album));
            }
            Assert.AreEqual("-Old", await ReadAsync());
            var since = item.NewSince!.Value;
            int today = since.Year * 10_000 + since.Month * 100 + since.Day;
            // What is not known to have come out before counts as new.
            Assert.AreEqual("+Today, +Some day this year, -Late, -Old, +Undated", await ReadAsync(added: [new("Artist", "Late", 20110304, null, null),
                new("Artist", "Today", today, null, null), new("Artist", "Some day this year", since.Year * 10_000, null, null), new("Artist", "Undated", null, null, null)]));

            // A review starts from what the next read would exclude, and what is chosen in it is wanted however old.
            artists.Albums = [.. artists.Albums, new("Artist", "Later still", 20120000, null, null), new("Artist", "Chosen", 20130000, null, null)];
            var preview = (await client.CreateJobPreviewAsync(new JobRequestDto(request.Job))).Preview;
            preview = (await client.GetJobPreviewAsync(preview.PreviewId, waitForCompletion: true))!;
            var excluded = await client.GetWishlistItemExcludedPreviewRowsAsync(item.ItemId, preview.PreviewId, preview.Revision);
            Assert.HasCount(4, excluded);
            Assert.AreEqual("+Today, +Some day this year, +Chosen, -Later still, -Late, -Old, +Undated", await ReadAsync(review: new WishlistReviewDto(
                preview.PreviewId, preview.Revision, new RefSelectionExpressionDto(RefSelectionMode.AllExcept, []),
                [.. excluded.Skip(1).Select(row => new JobPreviewSelectionOverrideDto(row, false))])));
            Assert.AreEqual(since, item.NewSince);

            // Turned off, whatever is listed later is wanted.
            Assert.EndsWith("-Old, +Older, +Undated", await ReadAsync(newOnly: false, added: new CatalogueAlbum("Artist", "Older", 20090000, null, null)));
            Assert.IsNull(item.NewSince);
            // Turned on again, all it lists is left out as when it was added, but for what is still to come out.
            Assert.AreEqual("+Announced", string.Join(", ", (await ReadAsync(newOnly: true, added: new CatalogueAlbum("Artist", "Announced", 20990101, null, null)))
                .Split(", ").Where(album => album.StartsWith('+'))));
            // The review of one still to be added starts from the same.
            preview = (await client.CreateJobPreviewAsync(new JobRequestDto(request.Job))).Preview;
            preview = (await client.GetJobPreviewAsync(preview.PreviewId, waitForCompletion: true))!;
            Assert.HasCount(artists.Albums.Count - 1, await client.GetWishlistItemExcludedPreviewRowsAsync(null, preview.PreviewId, preview.Revision, newOnly: true));
            Assert.IsEmpty(await client.GetWishlistItemExcludedPreviewRowsAsync(null, preview.PreviewId, preview.Revision, newOnly: false));
            // Turned on with another list, what only the last one had is not kept as left out.
            await ReadAsync(newOnly: false, added: new CatalogueAlbum("Artist", "Unlisted", 20140000, null, null));
            artists.Albums = [];
            string other = await ReadAsync(newOnly: true, added: new CatalogueAlbum("Artist", "Other", 20150000, null, null));
            Assert.StartsWith("-Other", other);
            Assert.DoesNotContain("Unlisted", other);

            Assert.IsLessThan(0, WishlistService.CompareRelease(20261100, new(2026, 12, 1)));
            Assert.AreEqual(0, WishlistService.CompareRelease(20261200, new(2026, 12, 31)));
            Assert.IsLessThan(0, WishlistService.CompareRelease(20261230, new(2026, 12, 31)));
            Assert.IsGreaterThan(0, WishlistService.CompareRelease(20270000, new(2026, 12, 31)));
        }, artists);
    }

    private sealed class Artist(IReadOnlyList<CatalogueAlbum> albums) : IArtistCatalogue
    {
        public IReadOnlyList<CatalogueAlbum> Albums { get; set; } = albums;
        public Task<ArtistReleases?> ReadAsync(Guid artistId, ArtistReleasesRequest request, CancellationToken cancellationToken = default)
            => Task.FromResult<ArtistReleases?>(new("Artist", Albums, []));
    }

    private static async Task RunAsync(TimeSpan? checkInterval, Func<SockseekApiClient, SemaphoreSlim, string, Task> test, IArtistCatalogue? artists = null)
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
            await using var app = global::Tests.TestServerHost.Build([], options, "http://127.0.0.1:0",
                services => { if (artists != null) services.AddSingleton(artists); });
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
