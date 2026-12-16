using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using System.Threading.Channels;
using Microsoft.Extensions.Options;
using Sockseek.Api;
using Sockseek.Persistence.Wishlists;
using Sockseek.Server.Persistence;
using Sockseek.Server.Planning;

namespace Sockseek.Server.Wishlists;

/// <summary>
/// Owns wishlists: lists of job drafts that are searched for until found. An
/// item runs as an ordinary job when it is added or asked for; automatic
/// wishlists also check one waiting item per Soulseek wishlist interval, with
/// the server's wishlist search. A daemon feature: it needs the database.
/// </summary>
public sealed class WishlistService : BackgroundService
{
    // The server sends its interval at login; this is what it has long been.
    private static readonly TimeSpan DefaultInterval = TimeSpan.FromMinutes(12);
    // A playlist or list changes rarely, and reading it searches for every missing item.
    private static readonly TimeSpan SourceInterval = TimeSpan.FromDays(1);
    private static readonly JsonSerializerOptions Json = SockseekApiJson.CreateSerializerOptions();

    private readonly PersistenceCoordinator persistence;
    private readonly JobSubmissions submissions;
    private readonly JobReadService jobs;
    private readonly EngineSupervisor supervisor;
    private readonly EngineStateStore state;
    private readonly SearchViewCoordinator searchViews;
    private readonly DaemonRuntime runtime;
    private readonly InputArtifactCoordinator inputArtifacts;
    private readonly ILogger<WishlistService> logger;
    private readonly string indexDirectory;
    private readonly Channel<JobSummaryDto> finished = Channel.CreateUnbounded<JobSummaryDto>(
        new UnboundedChannelOptions { SingleReader = true });
    // Running checks by the job that ends them, and the items they belong to.
    private readonly ConcurrentDictionary<Guid, Run> runs = [];
    private readonly ConcurrentDictionary<Guid, Guid> checking = [];
    // The runs whose results a query item shows or showed. A download started from one fulfils the
    // item, even after newer results replaced them while the download waited in a queue.
    private readonly ConcurrentDictionary<Guid, Guid> shownRuns = [];
    private long revision;

    private sealed record Run(Guid ItemId, bool SearchOnly, bool Scheduled, long Started);

    /// <summary>Overrides the server's wishlist interval.</summary>
    internal TimeSpan? CheckInterval { get; set; }

    public WishlistService(PersistenceCoordinator persistence, JobSubmissions submissions, JobReadService jobs,
        EngineSupervisor supervisor, EngineStateStore state, SearchViewCoordinator searchViews, DaemonRuntime runtime,
        InputArtifactCoordinator inputArtifacts, IOptions<ServerOptions> options, ILogger<WishlistService> logger)
    {
        this.persistence = persistence;
        this.submissions = submissions;
        this.jobs = jobs;
        this.supervisor = supervisor;
        this.state = state;
        this.searchViews = searchViews;
        this.runtime = runtime;
        this.inputArtifacts = inputArtifacts;
        this.logger = logger;
        indexDirectory = Path.Combine(
            SockseekDataPaths.ResolveDataDirectory(options.Value.Persistence.DataDirectory), "wishlists");
    }

    private WishlistStore Store => persistence.Wishlists
        ?? throw new NotSupportedException("Wishlists are unavailable because persistence is disabled or not started.");

    // ── Wishlists ─────────────────────────────────────────────────────────────

    public async Task<IReadOnlyList<WishlistDto>> ListAsync(CancellationToken ct)
        => (await Store.ReadWishlistsAsync(ct)).Select(ToDto).ToArray();

    public async Task<WishlistDto> CreateAsync(WishlistSettingsDto settings, CancellationToken ct)
    {
        var wishlist = ToStored(Guid.NewGuid(), DateTimeOffset.UtcNow, Validate(settings));
        await Store.AddWishlistAsync(wishlist, ct);
        await ChangedAsync();
        return ToDto(wishlist);
    }

    public async Task<WishlistDto?> UpdateAsync(Guid wishlistId, WishlistSettingsDto settings, CancellationToken ct)
    {
        if (await Store.ReadWishlistAsync(wishlistId, ct) is not { } current) return null;
        settings = Validate(settings);
        if (settings.OnFound == WishlistFoundAction.SearchOnly
            && (await Store.ReadItemsAsync(wishlistId, ct)).Any(item => item.IsSource))
            throw new ArgumentException("This wishlist holds playlists or files, which can only be downloaded.");
        // Deleted meanwhile: it is not brought back.
        if (!await Store.UpdateWishlistAsync(ToStored(wishlistId, current.CreatedAt, settings), ct)) return null;
        await ChangedAsync();
        return ToDto((await Store.ReadWishlistAsync(wishlistId, ct))!);
    }

    public async Task<bool> DeleteAsync(Guid wishlistId, CancellationToken ct)
    {
        if (await Store.ReadWishlistAsync(wishlistId, ct) is not { } wishlist) return false;
        var items = await Store.ReadItemsAsync(wishlistId, ct);
        if (!await Store.DeleteWishlistAsync(wishlistId, ct)) return false;
        foreach (var item in items) await ReleaseAsync(wishlist, item);
        if (File.Exists(IndexPath(wishlistId))) File.Delete(IndexPath(wishlistId));
        await ChangedAsync();
        return true;
    }

    public async Task<bool> MarkSeenAsync(Guid wishlistId, CancellationToken ct)
    {
        if (await Store.ReadWishlistAsync(wishlistId, ct) is null) return false;
        if (await Store.MarkSeenAsync(wishlistId, ct)) await ChangedAsync();
        return true;
    }

    /// <summary>The item was opened: it is no longer marked as new.</summary>
    public async Task<bool> MarkItemSeenAsync(Guid itemId, CancellationToken ct)
    {
        if (await Store.ReadItemAsync(itemId, ct) is not { } item) return false;
        if (!item.HasNews) return true;
        await Store.UpdateItemAsync(itemId, row => row with { HasNews = false }, ct);
        await ChangedAsync();
        return true;
    }

    // ── Items ─────────────────────────────────────────────────────────────────

    public async Task<IReadOnlyList<WishlistItemDto>?> ListItemsAsync(Guid wishlistId, CancellationToken ct)
    {
        if (await Store.ReadWishlistAsync(wishlistId, ct) is null) return null;
        return await ToDtosAsync(await Store.ReadItemsAsync(wishlistId, ct), ct);
    }

    /// <param name="itemId">Chosen by a client that shows the item before the daemon answers; adding it twice adds it once.</param>
    /// <param name="search">False leaves the item for the next check whatever the wishlist says: it was just searched for.</param>
    public async Task<WishlistItemDto?> AddItemAsync(Guid wishlistId, WishlistItemRequestDto request, CancellationToken ct,
        Guid? itemId = null, bool search = true)
    {
        if (await Store.ReadWishlistAsync(wishlistId, ct) is not { } wishlist) return null;
        if (itemId is Guid known && await ReadDtoAsync(known, ct) is { } existing) return existing;
        request = await ValidateAsync(wishlist, request, ct);
        var item = new StoredWishlistItem(itemId ?? Guid.NewGuid(), wishlistId, JsonSerializer.Serialize(request, Json),
            request.Job is ExtractJobDraftDto, nameof(WishlistItemState.Waiting), false, DateTimeOffset.UtcNow);
        await Store.AddItemAsync(item, ct);
        if (search && wishlist.SearchOnAdd) await StartOrLeaveWaitingAsync(wishlist, item, ct);
        else await ChangedAsync();
        return await ReadDtoAsync(item.Id, ct);
    }

    public async Task<WishlistItemDto?> UpdateItemAsync(Guid itemId, WishlistItemRequestDto request, CancellationToken ct)
    {
        if (await Store.ReadItemAsync(itemId, ct) is not { } current
            || await Store.ReadWishlistAsync(current.WishlistId, ct) is not { } wishlist) return null;
        request = await ValidateAsync(wishlist, request, ct);
        var item = await Store.UpdateItemAsync(itemId, row => row with
        {
            RequestJson = JsonSerializer.Serialize(request, Json), IsSource = request.Job is ExtractJobDraftDto,
        }, ct);
        if (item == null) return null;
        // Changed conditions are for the next search, which may as well be now.
        if (item.State != WishlistStore.Fulfilled) await StartOrLeaveWaitingAsync(wishlist, item, ct);
        else await ChangedAsync();
        return await ReadDtoAsync(itemId, ct);
    }

    public async Task<WishlistItemDto?> MoveItemAsync(Guid itemId, Guid wishlistId, CancellationToken ct)
    {
        if (await Store.ReadItemAsync(itemId, ct) is not { } current
            || await Store.ReadWishlistAsync(wishlistId, ct) is not { } target) return null;
        await ValidateAsync(target, ReadRequest(current), ct);
        await Store.UpdateItemAsync(itemId, row => row with { WishlistId = wishlistId }, ct);
        // Results kept for choosing mean nothing to a wishlist that downloads.
        await Store.SettleItemStatesAsync(wishlistId, ct);
        await ChangedAsync();
        return await ReadDtoAsync(itemId, ct);
    }

    public async Task<bool> DeleteItemAsync(Guid itemId, CancellationToken ct)
    {
        if (await Store.ReadItemAsync(itemId, ct) is not { } item) return false;
        var wishlist = await Store.ReadWishlistAsync(item.WishlistId, ct);
        await Store.DeleteItemAsync(itemId, ct);
        if (wishlist != null) await ReleaseAsync(wishlist, item);
        await ChangedAsync();
        return true;
    }

    /// <summary>Checks one item now, with an ordinary search.</summary>
    public async Task<bool> RunItemAsync(Guid itemId, CancellationToken ct)
    {
        if (await Store.ReadItemAsync(itemId, ct) is not { } item
            || await Store.ReadWishlistAsync(item.WishlistId, ct) is not { } wishlist) return false;
        // Asking again for something already taken from its results reopens it.
        if (SearchesOnly(wishlist) && item.State == WishlistStore.Fulfilled)
            item = await Store.UpdateItemAsync(itemId, row => row with { State = nameof(WishlistItemState.Found) }, ct) ?? item;
        await StartAsync(wishlist, item, scheduled: false, ct);
        return true;
    }

    /// <summary>
    /// Runs again the song or album item that shows this job or submission, so the item follows the
    /// new run as it does its own. Null when the job is not such a run: the caller
    /// then runs the job again by itself.
    /// </summary>
    public async Task<JobSummaryDto?> RunAgainAsync(Guid? jobId, Guid? submissionId, CancellationToken ct)
    {
        if (persistence.Wishlists is not { } store) return null;
        var shown = jobId is Guid job ? await store.FindItemByJobAsync(job, ct)
            : submissionId is Guid submission ? await store.FindItemBySubmissionAsync(submission, ct) : null;
        if (shown is not { IsSource: false } item) return null;
        await RunItemAsync(item.Id, ct);
        // Either the run just started, or the one that was already in progress.
        return await RunningJobAsync(item.Id, ct) ?? (await ReadDtoAsync(item.Id, ct))?.Job;
    }

    private async Task<JobSummaryDto?> RunningJobAsync(Guid itemId, CancellationToken ct)
        => checking.TryGetValue(itemId, out Guid run) && run != Guid.Empty
            ? state.GetJobSummary(run) ?? (await jobs.LookupJobsAsync(new JobLookupRequestDto([run]), ct)).FirstOrDefault()
            : null;

    /// <summary>Checks every item of a wishlist that is still wanted, and reads its sources again.</summary>
    public async Task<RunWishlistResponseDto?> RunAsync(Guid wishlistId, CancellationToken ct)
    {
        if (await Store.ReadWishlistAsync(wishlistId, ct) is not { } wishlist) return null;
        int started = 0;
        foreach (var item in await Store.ReadItemsAsync(wishlistId, ct))
        {
            if (!item.IsSource && item.State == WishlistStore.Fulfilled) continue;
            try
            {
                if (await StartAsync(wishlist, item, scheduled: false, ct) != null) started++;
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                // An item that cannot run must not hold up the others.
                logger.LogWarning(exception, "Wishlist item {ItemId} could not be checked", item.Id);
            }
        }
        logger.LogInformation("Wishlist {WishlistId} run on request: {Started} items started", wishlistId, started);
        return new(started);
    }

    // ── Wrong downloads ───────────────────────────────────────────────────────

    /// <summary>
    /// The item a job was run for, when its download turned out wrong. A song or album
    /// item keeps the peer excluded and is run again here. For one song of a playlist or
    /// file the result job is null: the caller searches again for that song alone, and
    /// the item is left as it is, so the peer is not excluded for its other songs.
    /// </summary>
    internal async Task<(Guid WishlistId, Guid ItemId, JobSummaryDto? Job)?> RetryWrongDownloadAsync(
        JobSummaryDto job, string? excludedUsername, CancellationToken ct)
    {
        if (persistence.Wishlists is not { } store || job.Display.SubmissionId is not Guid submissionId
            || await store.FindItemBySubmissionAsync(submissionId, ct) is not { } found
            || await store.ReadWishlistAsync(found.WishlistId, ct) is not { } wishlist) return null;
        bool ownRun = found.JobId == job.JobId;
        var item = await store.UpdateItemAsync(found.Id, row =>
        {
            var request = ReadRequest(row);
            if (ownRun && excludedUsername != null)
                request = request with { Job = request.Job with { DownloadSettings = DownloadSettingsPatchDtoMapper.Combine(
                    request.Job.DownloadSettings, new DownloadSettingsPatchDto(Search: new SearchSettingsPatchDto(
                        NecessaryCond: new FileConditionsPatchDto(BannedUsers: new CollectionPatchDto<string>(Append: [excludedUsername]))))) } };
            return row with
            {
                RequestJson = JsonSerializer.Serialize(request, Json),
                State = ownRun ? nameof(WishlistItemState.Waiting) : row.State,
                HasNews = ownRun ? false : row.HasNews,
            };
        }, ct);
        if (item == null) return null;
        // A check already in progress is the item's new run.
        var rerun = !ownRun ? null
            : await StartAsync(wishlist, item, scheduled: false, ct, skipExisting: false) ?? await RunningJobAsync(item.Id, ct);
        await ChangedAsync();
        return (wishlist.Id, item.Id, rerun);
    }

    // ── Running ───────────────────────────────────────────────────────────────

    private async Task StartOrLeaveWaitingAsync(StoredWishlist wishlist, StoredWishlistItem item, CancellationToken ct)
    {
        try { await StartAsync(wishlist, item, scheduled: false, ct); }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            // The item is saved; a later check picks it up.
            logger.LogDebug(exception, "Wishlist item {ItemId} was not checked when it changed", item.Id);
            await ChangedAsync();
        }
    }

    private async Task<JobSummaryDto?> StartAsync(StoredWishlist wishlist, StoredWishlistItem item, bool scheduled,
        CancellationToken ct, bool skipExisting = true)
    {
        // One check per item at a time; reserving the item also orders concurrent requests.
        if (!checking.TryAdd(item.Id, Guid.Empty)) return null;
        JobSummaryDto job;
        bool searchOnly = SearchesOnly(wishlist);
        try
        {
            var request = ReadRequest(item);
            var options = ReadOptions(wishlist);
            job = await submissions.SubmitJobAsync(searchOnly ? AsSearch(request.Job) : request.Job,
                new SubmissionOptionsDto(
                    ProfileNames: [.. (options.ProfileNames ?? []).Concat(request.ProfileNames ?? []).Distinct(StringComparer.Ordinal)],
                    DownloadSettings: searchOnly ? options.DownloadSettings
                        : DownloadSettingsPatchDtoMapper.Combine(options.DownloadSettings, DownloadRecord(wishlist.Id, skipExisting))),
                ct, prepare: run =>
                {
                    run.UseWishlistSearch = scheduled;
                    // A search's results are opened from the wishlist item, not from Searches.
                    run.Unlisted = searchOnly;
                });
        }
        catch
        {
            checking.TryRemove(item.Id, out _);
            throw;
        }
        var started = Stopwatch.GetTimestamp();
        checking[item.Id] = job.JobId;
        try
        {
            if (!searchOnly)
            {
                // A download shows its latest run. A search's results stay until newer ones replace them.
                Guid? replaced = null;
                await Store.UpdateItemAsync(item.Id, row =>
                {
                    replaced = row.SubmissionId;
                    // Its run is a download now, not results to choose from.
                    return row with { JobId = job.JobId, SubmissionId = job.Display.SubmissionId, ResultJobId = null, ResultCount = 0 };
                }, CancellationToken.None);
                if (item.JobId is Guid shown) shownRuns.TryRemove(shown, out _);
                if (!item.IsSource) shownRuns[job.JobId] = item.Id;
                await DeleteRunAsync(replaced);
            }
        }
        finally
        {
            // Known as a run only once the item names it, so its end is recorded against that row.
            // Whatever happened to the row, the job runs, and its end must release the item.
            runs[job.JobId] = new(item.Id, searchOnly, scheduled, started);
        }
        // The job may already have ended by now.
        var current = state.GetJobSummary(job.JobId)
            ?? (await jobs.LookupJobsAsync(new JobLookupRequestDto([job.JobId]), CancellationToken.None)).FirstOrDefault();
        if (current is { Lifecycle.LifecycleState: JobLifecycleState.Terminal })
            finished.Writer.TryWrite(current);
        await ChangedAsync();
        return job;
    }

    // TODO [IMPORTANT]: Redo how a wishlist remembers what it has downloaded. It reuses the
    // index file of list inputs, one per wishlist under the data directory, because that is
    // what the engine's skip checks read. The record belongs in the database beside the items:
    // an index is keyed by query text, is rewritten whole, and cannot be queried or corrected
    // per item (a wrong download is only replaced by searching again with skipping off).
    private DownloadSettingsPatchDto DownloadRecord(Guid wishlistId, bool skipExisting)
        => new(Output: new OutputSettingsPatchDto(IndexFilePath: IndexPath(wishlistId), WriteIndex: true),
            Skip: new SkipSettingsPatchDto(SkipExisting: skipExisting));

    private string IndexPath(Guid wishlistId) => Path.Combine(indexDirectory, $"{wishlistId:D}.csv");

    private static JobDraftDto AsSearch(JobDraftDto job) => job switch
    {
        SongJobDraftDto song => new TrackSearchJobDraftDto(song.SongQuery, DownloadSettings: song.DownloadSettings),
        AlbumJobDraftDto album => new AlbumSearchJobDraftDto(album.AlbumQuery, album.DownloadSettings),
        _ => throw new ArgumentException("Only a song or an album can be searched for without downloading."),
    };

    private void OnJobUpserted(JobSummaryDto job)
    {
        if (job.Lifecycle.LifecycleState != JobLifecycleState.Terminal) return;
        if (runs.ContainsKey(job.JobId)
            || job.Relationships.SourceJobId is Guid source && shownRuns.ContainsKey(source) && Succeeded(job))
            finished.Writer.TryWrite(job);
    }

    private static bool Succeeded(JobSummaryDto job)
        => job.Lifecycle.TerminalOutcome is JobTerminalOutcome.Succeeded or JobTerminalOutcome.PartialSuccess;

    private async Task FinishAsync(JobSummaryDto job, CancellationToken ct)
    {
        var store = Store;
        var now = DateTimeOffset.UtcNow;
        if (!runs.TryGetValue(job.JobId, out var run))
        {
            // A download taken from an item's results, or a retried file of its download.
            if (job.Relationships.SourceJobId is Guid source && shownRuns.TryGetValue(source, out Guid itemId))
            {
                await store.UpdateItemAsync(itemId, row => row.State == WishlistStore.Fulfilled ? row
                    : row with { State = WishlistStore.Fulfilled, FoundAt = row.FoundAt ?? now }, ct);
                await ChangedAsync();
            }
            return;
        }

        Guid key = job.JobId;
        // A source ends once it is read; the list it produced does the downloading.
        if (job.Display.Kind == ServerJobKind.Extract && Succeeded(job) && job.Relationships.ResultJobId is Guid resultId)
        {
            await store.UpdateItemAsync(run.ItemId, row => row.JobId == job.JobId ? row with { ResultJobId = resultId } : row, ct);
            var result = (await jobs.LookupJobsAsync(new JobLookupRequestDto([resultId]), ct)).FirstOrDefault();
            if (result is { Lifecycle.LifecycleState: not JobLifecycleState.Terminal })
            {
                runs[resultId] = run;
                checking[run.ItemId] = resultId;
                runs.TryRemove(job.JobId, out _);
                if (state.GetJobSummary(resultId) is { Lifecycle.LifecycleState: JobLifecycleState.Terminal } ended)
                    finished.Writer.TryWrite(ended);
                await ChangedAsync();
                return;
            }
            job = result ?? job;
        }
        if (!runs.TryRemove(key, out _)) return;
        try { await RecordAsync(store, run, job, now, ct); }
        // The check is over, whether or not its outcome could be recorded.
        finally { checking.TryRemove(run.ItemId, out _); }
        await ChangedAsync();
    }

    private async Task RecordAsync(WishlistStore store, Run run, JobSummaryDto job, DateTimeOffset now, CancellationToken ct)
    {
        Guid? obsolete = null;
        string outcome;
        if (run.SearchOnly)
        {
            int count = Succeeded(job) ? await CountMatchesAsync(job.JobId, ct) : 0;
            // The item may have gone to a wishlist that downloads since the search began.
            bool found = Succeeded(job) && count > 0 && await store.ReadItemAsync(run.ItemId, ct) is { } current
                && await store.ReadWishlistAsync(current.WishlistId, ct) is { } wishlist && SearchesOnly(wishlist);
            outcome = found ? "found" : "nothing found";
            var item = await store.UpdateItemAsync(run.ItemId, row =>
            {
                if (!found) return row with { LastCheckedAt = now };
                obsolete = row.SubmissionId;
                bool fulfilled = row.State == WishlistStore.Fulfilled;
                return row with
                {
                    State = fulfilled ? row.State : nameof(WishlistItemState.Found),
                    // More results than the entry held are worth another look.
                    HasNews = row.HasNews || !fulfilled && count > row.ResultCount,
                    NewsSeen = row.NewsSeen && !(!fulfilled && count > row.ResultCount),
                    LastCheckedAt = now, FoundAt = row.FoundAt ?? now, ResultCount = count,
                    JobId = job.JobId, SubmissionId = job.Display.SubmissionId,
                };
            }, ct);
            // Results nobody will open go: nothing found, or the item was removed meanwhile.
            if (found && item != null) shownRuns[job.JobId] = run.ItemId;
            else obsolete = job.Display.SubmissionId;
        }
        else
        {
            bool exists = job.Lifecycle is { TerminalOutcome: JobTerminalOutcome.Skipped, SkipReason: JobSkipReason.AlreadyExists };
            // Nothing to show for a query no peer answered.
            bool nothing = job.Lifecycle.FailureReason is JobFailureReason.NoSearchResults or JobFailureReason.NoMatchingResults;
            var item = await store.UpdateItemAsync(run.ItemId, row =>
            {
                bool fulfilled = row.IsSource
                    ? job.Lifecycle.TerminalOutcome is JobTerminalOutcome.Succeeded or JobTerminalOutcome.Skipped
                        && (job.Stats?.FailedMemberCount ?? 0) == 0
                    : Succeeded(job) || exists;
                // A list counts what it skipped as already downloaded among what it completed.
                bool news = row.IsSource
                    ? (job.Stats?.CompletedMemberCount ?? 0) > (job.Stats?.SkippedMemberCount ?? 0) : Succeeded(job);
                bool drop = nothing && !row.IsSource && row.SubmissionId == job.Display.SubmissionId;
                if (drop) obsolete = row.SubmissionId;
                // A source counts as its songs and albums once a read has listed them.
                int members = row.IsSource ? job.Stats?.MemberCount ?? 0 : 0;
                return row with
                {
                    MemberCount = members > 0 ? members : row.MemberCount,
                    MissingCount = members > 0 ? job.Stats!.FailedMemberCount ?? 0 : row.MissingCount,
                    State = fulfilled ? WishlistStore.Fulfilled : nameof(WishlistItemState.Waiting),
                    HasNews = row.HasNews || news, NewsSeen = row.NewsSeen && !news, LastCheckedAt = now,
                    FoundAt = fulfilled ? row.FoundAt ?? now : null,
                    JobId = drop ? null : row.JobId, SubmissionId = drop ? null : row.SubmissionId,
                };
            }, ct);
            if (obsolete != null) shownRuns.TryRemove(job.JobId, out _);
            outcome = item?.State == WishlistStore.Fulfilled ? "downloaded" : nothing ? "nothing found" : "not downloaded";
        }
        await DeleteRunAsync(obsolete);
        // A scheduled check is one per interval; a requested run of a whole wishlist is many at once.
        logger.Log(run.Scheduled ? LogLevel.Information : LogLevel.Debug,
            "Wishlist item {ItemId} checked by job {JobId} ({Check}): {Outcome} in {DurationMs} ms",
            run.ItemId, job.JobId, run.Scheduled ? "scheduled" : "requested", outcome,
            (long)Stopwatch.GetElapsedTime(run.Started).TotalMilliseconds);
    }

    // What a search found is what its results show: the songs or albums that pass the item's
    // conditions, not every file peers answered with. A search only collects answers, so the
    // wishlist asks for the result view as a client opening the item would, reads its count and
    // lets it go.
    private async Task<int> CountMatchesAsync(Guid jobId, CancellationToken ct)
    {
        Guid? viewId = null;
        try
        {
            var view = await searchViews.CreateAsync(jobId, new CreateSearchViewRequestDto(), ct);
            viewId = view?.ViewId;
            while (view is { IsComplete: false })
                view = (await searchViews.GetUpdatesAsync(view.ViewId, view.Revision, waitForChange: true, ct))?.Summary;
            return (int)Math.Min(view?.Counters.TopLevelItemCount ?? 0, int.MaxValue);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            // The next check counts again.
            logger.LogWarning(exception, "The results of wishlist search {JobId} could not be counted", jobId);
            return 0;
        }
        finally
        {
            if (viewId is Guid id) searchViews.Release(id);
        }
    }

    // Each item keeps one run in the job lists; the one it replaces goes.
    private async Task DeleteRunAsync(Guid? submissionId)
    {
        if (submissionId is not Guid id) return;
        try
        {
            if ((await jobs.DeleteSubmissionAsync(id, CancellationToken.None)).RejectedSubmissionCount > 0)
                logger.LogDebug("A replaced wishlist run {SubmissionId} is still active and was left in history", id);
        }
        catch (Exception exception)
        {
            logger.LogDebug(exception, "A replaced wishlist run {SubmissionId} was left in history", id);
        }
    }

    /// <summary>
    /// A removed item stops what it was doing. Its check is cancelled and ends as any other, finding
    /// the item gone; results kept only for it go with it, while a download stays in the job lists.
    /// </summary>
    private async Task ReleaseAsync(StoredWishlist wishlist, StoredWishlistItem item)
    {
        foreach (var (run, _) in shownRuns.Where(shown => shown.Value == item.Id)) shownRuns.TryRemove(run, out _);
        if (checking.TryGetValue(item.Id, out Guid job) && job != Guid.Empty) supervisor.CancelJob(job);
        if (SearchesOnly(wishlist)) await DeleteRunAsync(item.SubmissionId);
    }

    // ── Background ────────────────────────────────────────────────────────────

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        if (persistence.Wishlists is not { } store) return;
        try
        {
            foreach (var item in await store.ReadItemsWithRunsAsync(ct))
                if (!item.IsSource) shownRuns[item.JobId!.Value] = item.Id;
            state.JobUpserted += OnJobUpserted;
            await ChangedAsync();
            await Task.WhenAll(FinishRunsAsync(ct), ScheduleAsync(ct));
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        finally { state.JobUpserted -= OnJobUpserted; }
    }

    private async Task FinishRunsAsync(CancellationToken ct)
    {
        await foreach (var job in finished.Reader.ReadAllAsync(ct))
        {
            try { await FinishAsync(job, ct); }
            catch (Exception exception) when (!ct.IsCancellationRequested)
            {
                logger.LogError(exception, "Could not record the outcome of wishlist job {JobId}", job.JobId);
            }
        }
    }

    private async Task ScheduleAsync(CancellationToken ct)
    {
        while (true)
        {
            await Task.Delay(Interval(), ct);
            try { await CheckNextAsync(ct); }
            catch (Exception exception) when (!ct.IsCancellationRequested)
            {
                // One per interval at most, so this needs no further rate limit.
                logger.LogWarning(exception, "The scheduled wishlist check failed");
            }
        }
    }

    private TimeSpan Interval()
    {
        if (CheckInterval is { } configured) return configured;
        try
        {
            return runtime.SoulseekSession?.Client?.ServerInfo?.WishlistInterval is int seconds and > 0
                ? TimeSpan.FromSeconds(seconds) : DefaultInterval;
        }
        catch (NotImplementedException) { return DefaultInterval; }
    }

    private async Task CheckNextAsync(CancellationToken ct)
    {
        if (runtime.SoulseekSession?.IsConnectedAndLoggedIn != true) return;
        var due = await Store.ReadDueItemsAsync(DateTimeOffset.UtcNow - SourceInterval, checking.Count + 1, ct);
        if (due.FirstOrDefault(item => !checking.ContainsKey(item.Id)) is not { } next
            || await Store.ReadWishlistAsync(next.WishlistId, ct) is not { } wishlist)
        {
            logger.LogDebug("No wishlist item is due a check");
            return;
        }
        try { await StartAsync(wishlist, next, scheduled: true, ct); }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            // An item that cannot run must not hold up the others.
            await Store.UpdateItemAsync(next.Id, row => row with { LastCheckedAt = DateTimeOffset.UtcNow }, ct);
            logger.LogWarning(exception, "Wishlist item {ItemId} could not be checked", next.Id);
        }
    }

    private async Task ChangedAsync()
    {
        if (persistence.Wishlists is not { } store) return;
        state.UpdateWishlists(new(Interlocked.Increment(ref revision), await store.CountNewsAsync(CancellationToken.None)));
    }

    // ── Mapping ───────────────────────────────────────────────────────────────

    private static bool SearchesOnly(StoredWishlist wishlist) => wishlist.OnFound == nameof(WishlistFoundAction.SearchOnly);

    private static WishlistSettingsDto Validate(WishlistSettingsDto settings)
    {
        string name = settings.Name?.Trim() ?? "";
        if (name.Length is 0 or > 200) throw new ArgumentException("A wishlist name must contain between 1 and 200 characters.");
        if (!Enum.IsDefined(settings.OnFound)) throw new ArgumentException("Unknown wishlist action.");
        return settings with { Name = name };
    }

    private async Task<WishlistItemRequestDto> ValidateAsync(StoredWishlist wishlist, WishlistItemRequestDto request, CancellationToken ct)
    {
        if (request?.Job is not (SongJobDraftDto or AlbumJobDraftDto or ExtractJobDraftDto))
            throw new ArgumentException("A wishlist item is a song, an album, or a source such as a playlist link or a list file.");
        if (request.Job is ExtractJobDraftDto source)
        {
            if (SearchesOnly(wishlist))
                throw new ArgumentException("A search-only wishlist takes songs and albums only.");
            // An upload is kept as its text: the item reads it again on every check.
            if (source.ArtifactId is { } artifactId)
            {
                var upload = await inputArtifacts.ResolveAsync(artifactId, ct)
                    ?? throw new ArgumentException("The uploaded file is no longer available. Upload it again.");
                request = request with { Job = source with
                {
                    ArtifactId = null, Input = upload.InputName, InputText = await File.ReadAllTextAsync(upload.Path, ct),
                    InputType = source.InputType ?? (string.Equals(Path.GetExtension(upload.InputName), ".csv",
                        StringComparison.OrdinalIgnoreCase) ? "CSV" : "List"),
                } };
            }
        }
        var options = ReadOptions(wishlist);
        // The same resolution a run performs, so an item that cannot run is refused here.
        submissions.ResolveEffectiveSettings(new JobRequestDto(SearchesOnly(wishlist) ? AsSearch(request.Job) : request.Job,
            new SubmissionOptionsDto(ProfileNames: [.. (options.ProfileNames ?? []).Concat(request.ProfileNames ?? [])],
                DownloadSettings: options.DownloadSettings)));
        return request;
    }

    private static StoredWishlist ToStored(Guid id, DateTimeOffset created, WishlistSettingsDto settings)
        => new(id, settings.Name, settings.OnFound.ToString(), settings.Automatic,
            JsonSerializer.Serialize(new SubmissionOptionsDto(ProfileNames: settings.ProfileNames,
                DownloadSettings: settings.DownloadSettings), Json), created, SearchOnAdd: settings.SearchOnAdd);

    private static SubmissionOptionsDto ReadOptions(StoredWishlist wishlist)
        => JsonSerializer.Deserialize<SubmissionOptionsDto>(wishlist.OptionsJson, Json)!;

    private static WishlistItemRequestDto ReadRequest(StoredWishlistItem item)
        => JsonSerializer.Deserialize<WishlistItemRequestDto>(item.RequestJson, Json)!;

    private static WishlistDto ToDto(StoredWishlist wishlist)
    {
        var options = ReadOptions(wishlist);
        return new(wishlist.Id, new WishlistSettingsDto(wishlist.Name, Enum.Parse<WishlistFoundAction>(wishlist.OnFound),
            wishlist.Automatic, wishlist.SearchOnAdd, options.ProfileNames, options.DownloadSettings), wishlist.CreatedAt,
            wishlist.ItemCount, wishlist.WaitingCount, wishlist.NewCount);
    }

    private async Task<WishlistItemDto?> ReadDtoAsync(Guid itemId, CancellationToken ct)
        => await Store.ReadItemAsync(itemId, ct) is { } item ? (await ToDtosAsync([item], ct))[0] : null;

    private async Task<IReadOnlyList<WishlistItemDto>> ToDtosAsync(IReadOnlyList<StoredWishlistItem> items, CancellationToken ct)
    {
        Guid[] ids = items.SelectMany(item => new[] { item.JobId, item.ResultJobId }).OfType<Guid>().ToArray();
        var known = ids.Length == 0 ? []
            : (await jobs.LookupJobsAsync(new JobLookupRequestDto(ids), ct)).ToDictionary(job => job.JobId);
        return items.Select(item =>
        {
            var job = item.JobId is Guid id ? known.GetValueOrDefault(id) : null;
            var itemState = Enum.Parse<WishlistItemState>(item.State);
            // Results that were deleted from the searches are no longer there to choose from.
            if (itemState == WishlistItemState.Found && job == null) itemState = WishlistItemState.Waiting;
            return new WishlistItemDto(item.Id, item.WishlistId, ReadRequest(item), itemState, item.HasNews,
                checking.ContainsKey(item.Id), item.AddedAt, item.LastCheckedAt, item.FoundAt, job,
                item.ResultJobId is Guid result ? known.GetValueOrDefault(result) : null);
        }).ToArray();
    }
}
