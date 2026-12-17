using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using System.Threading.Channels;
using Microsoft.Extensions.Options;
using Sockseek.Api;
using Sockseek.Core.Jobs;
using Sockseek.Core.Planning;
using Sockseek.Persistence.Wishlists;
using Sockseek.Server.Persistence;
using Sockseek.Server.Planning;

namespace Sockseek.Server.Wishlists;

/// <summary>
/// Owns wishlists: lists of job drafts that are searched for until found. An
/// item runs as an ordinary job when it is added or asked for; automatic
/// wishlists also check one waiting item per Soulseek wishlist interval, with
/// the server's wishlist search. A source (a playlist, a file, an artist) is
/// read for its songs and albums, which are items of their own under it: each
/// is checked, found and excluded like any other, and runs as one job of the
/// source's list. A daemon feature: it needs the database.
/// </summary>
public sealed class WishlistService : BackgroundService
{
    // The server sends its interval at login; this is what it has long been.
    private static readonly TimeSpan DefaultInterval = TimeSpan.FromMinutes(12);
    // A playlist or list changes rarely. Checking one of its members reads it as well.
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
    private readonly JobPreviewCoordinator previews;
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
    // A source's read by the list it gave, with the member checks it started: those its end finds unfinished are over.
    private readonly ConcurrentDictionary<Guid, (Guid Member, Guid Job)[]> reads = [];
    private long revision;

    /// <summary>Which of a source's members a read of it searches for.</summary>
    private enum Members { New, Waiting }

    private sealed record Run(Guid ItemId, bool SearchOnly, bool Scheduled, long Started);

    /// <summary>Overrides the server's wishlist interval.</summary>
    internal TimeSpan? CheckInterval { get; set; }

    public WishlistService(PersistenceCoordinator persistence, JobSubmissions submissions, JobReadService jobs,
        EngineSupervisor supervisor, EngineStateStore state, SearchViewCoordinator searchViews, DaemonRuntime runtime,
        InputArtifactCoordinator inputArtifacts, JobPreviewCoordinator previews, IOptions<ServerOptions> options,
        ILogger<WishlistService> logger)
    {
        this.previews = previews;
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
        foreach (var source in items.Where(item => item.IsSource).ToArray())
            items.AddRange(await Store.ReadMembersAsync(source.Id, ct));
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
        if (await Store.ReadItemAsync(itemId, ct) is null) return false;
        if (await Store.MarkItemSeenAsync(itemId, ct)) await ChangedAsync();
        return true;
    }

    // ── Items ─────────────────────────────────────────────────────────────────

    public async Task<IReadOnlyList<WishlistItemDto>?> ListItemsAsync(Guid wishlistId, CancellationToken ct)
    {
        if (await Store.ReadWishlistAsync(wishlistId, ct) is null) return null;
        return await ToDtosAsync(await Store.ReadItemsAsync(wishlistId, ct), ct);
    }

    /// <summary>The songs and albums a source's reads listed, in its order.</summary>
    public async Task<IReadOnlyList<WishlistItemDto>?> ListMembersAsync(Guid itemId, CancellationToken ct)
    {
        if (await Store.ReadItemAsync(itemId, ct) is null) return null;
        return await ToDtosAsync(await Store.ReadMembersAsync(itemId, ct), ct);
    }

    /// <summary>Leaves one of a source's songs or albums out, or wants it again. It stays out when the source is read again.</summary>
    public async Task<WishlistItemDto?> SetExcludedAsync(Guid itemId, bool excluded, CancellationToken ct)
    {
        if (await Store.ReadItemAsync(itemId, ct) is not { } current) return null;
        if (current.ParentId == null) throw new ArgumentException("Only a song or album of a playlist, file or artist can be excluded.");
        await Store.UpdateItemAsync(itemId, row => row with { Excluded = excluded }, ct);
        if (excluded && checking.TryGetValue(itemId, out Guid job) && job != Guid.Empty) supervisor.CancelJob(job);
        await ChangedAsync();
        return await ReadDtoAsync(itemId, ct);
    }

    /// <param name="itemId">Chosen by a client that shows the item before the daemon answers; adding it twice adds it once.</param>
    /// <param name="search">False leaves the item for the next check whatever the wishlist says: it was just searched for.</param>
    public async Task<WishlistItemDto?> AddItemAsync(Guid wishlistId, WishlistItemRequestDto request, CancellationToken ct,
        Guid? itemId = null, bool search = true)
    {
        if (await Store.ReadWishlistAsync(wishlistId, ct) is not { } wishlist) return null;
        if (itemId is Guid known && await ReadDtoAsync(known, ct) is { } existing)
            return existing.WishlistId == wishlistId && existing.ParentItemId == null ? existing
                : throw new ArgumentException("This item ID is already in use.");
        var reviewed = await ReadReviewAsync(request, ct);
        if (request.NewOnly == true && request.Job is not ExtractJobDraftDto) throw new ArgumentException("Only a playlist, file or artist is added for what is new.");
        request = await ValidateAsync(wishlist, request with { Review = null }, ct);
        var item = new StoredWishlistItem(itemId ?? Guid.NewGuid(), wishlistId, JsonSerializer.Serialize(request, Json),
            request.Job is ExtractJobDraftDto, nameof(WishlistItemState.Waiting), false, DateTimeOffset.UtcNow);
        await Store.AddItemAsync(item, ct);
        await ExcludeAsync(item, reviewed, ct);
        // A source is read at once whatever the wishlist says, to list what it holds.
        if (item.IsSource) await StartOrLeaveWaitingAsync(wishlist, item, search && wishlist.SearchOnAdd ? Members.New : null, ct);
        else if (search && wishlist.SearchOnAdd) await StartOrLeaveWaitingAsync(wishlist, item, null, ct);
        else await ChangedAsync();
        return await ReadDtoAsync(item.Id, ct);
    }

    public async Task<WishlistItemDto?> UpdateItemAsync(Guid itemId, WishlistItemRequestDto request, CancellationToken ct)
    {
        if (await Store.ReadItemAsync(itemId, ct) is not { } current
            || await Store.ReadWishlistAsync(current.WishlistId, ct) is not { } wishlist) return null;
        if (current.ParentId != null) throw new ArgumentException("A song or album of a playlist, file or artist is changed by changing that.");
        if (request.Job is { } changed && current.IsSource != changed is ExtractJobDraftDto)
            throw new ArgumentException("An item stays what it is: a song or album, or a playlist, file or artist. Remove it and add the other.");
        var reviewed = await ReadReviewAsync(request, ct);
        // Still to be read for the first time: what it was added for holds.
        request = await ValidateAsync(wishlist, request with { Review = null, NewOnly = ReadRequest(current).NewOnly }, ct);
        var item = await Store.UpdateItemAsync(itemId, row => row with
        {
            RequestJson = JsonSerializer.Serialize(request, Json), IsSource = request.Job is ExtractJobDraftDto,
        }, ct);
        if (item == null) return null;
        await ExcludeAsync(item, reviewed, ct);
        // Changed conditions are for the next search, which may as well be now.
        if (item.IsSource || item.State != WishlistStore.Fulfilled) await StartOrLeaveWaitingAsync(wishlist, item, Members.Waiting, ct);
        else await ChangedAsync();
        return await ReadDtoAsync(itemId, ct);
    }

    public async Task<WishlistItemDto?> MoveItemAsync(Guid itemId, Guid wishlistId, CancellationToken ct)
    {
        if (await Store.ReadItemAsync(itemId, ct) is not { } current
            || await Store.ReadWishlistAsync(wishlistId, ct) is not { } target) return null;
        if (current.ParentId != null) throw new ArgumentException("A song or album of a playlist, file or artist moves with it.");
        await ValidateAsync(target, ReadRequest(current), ct);
        await Store.MoveItemAsync(itemId, wishlistId, ct);
        // Results kept for choosing mean nothing to a wishlist that downloads.
        await Store.SettleItemStatesAsync(wishlistId, ct);
        await ChangedAsync();
        return await ReadDtoAsync(itemId, ct);
    }

    public async Task<bool> DeleteItemAsync(Guid itemId, CancellationToken ct)
    {
        if (await Store.ReadItemAsync(itemId, ct) is not { } item) return false;
        if (item.ParentId != null) throw new ArgumentException("A song or album of a playlist, file or artist is excluded, not removed.");
        var wishlist = await Store.ReadWishlistAsync(item.WishlistId, ct);
        var members = item.IsSource ? await Store.ReadMembersAsync(itemId, ct) : [];
        await Store.DeleteItemAsync(itemId, ct);
        if (wishlist != null)
            foreach (var gone in members.Prepend(item)) await ReleaseAsync(wishlist, gone);
        await ChangedAsync();
        return true;
    }

    /// <summary>Checks one item now, with an ordinary search.</summary>
    /// <returns>How many checks started: none when the item is excluded or already being checked. Null when it is gone.</returns>
    public async Task<RunWishlistResponseDto?> RunItemAsync(Guid itemId, CancellationToken ct)
    {
        if (await Store.ReadItemAsync(itemId, ct) is not { } item
            || await Store.ReadWishlistAsync(item.WishlistId, ct) is not { } wishlist) return null;
        if (item.Excluded) return new(0);
        // Asking again for something already taken from its results reopens it.
        if (SearchesOnly(wishlist) && item.State == WishlistStore.Fulfilled)
            item = await Store.UpdateItemAsync(itemId, row => row with { State = nameof(WishlistItemState.Found) }, ct) ?? item;
        return new(await StartAsync(wishlist, item, scheduled: false, ct, members: Members.Waiting) != null ? 1 : 0);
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

    /// <summary>Checks every item of a wishlist that is still wanted, and reads its sources again for theirs.</summary>
    public async Task<RunWishlistResponseDto?> RunAsync(Guid wishlistId, CancellationToken ct)
    {
        if (await Store.ReadWishlistAsync(wishlistId, ct) is not { } wishlist) return null;
        int started = 0;
        foreach (var item in await Store.ReadItemsAsync(wishlistId, ct))
        {
            if (!item.IsSource && item.State == WishlistStore.Fulfilled) continue;
            try
            {
                if (await StartAsync(wishlist, item, scheduled: false, ct, members: Members.Waiting) != null) started++;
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
    /// file the result job is null: the caller searches again for that song alone and has
    /// the item follow that search, so the peer is not excluded for the source's other songs.
    /// </summary>
    internal async Task<(Guid WishlistId, Guid ItemId, JobSummaryDto? Job)?> RetryWrongDownloadAsync(
        JobSummaryDto job, string? excludedUsername, CancellationToken ct)
    {
        if (persistence.Wishlists is not { } store
            || (await store.FindItemByJobAsync(job.JobId, ct) ?? (job.Display.SubmissionId is Guid submissionId
                ? await store.FindItemBySubmissionAsync(submissionId, ct) : null)) is not { } found
            || await store.ReadWishlistAsync(found.WishlistId, ct) is not { } wishlist) return null;
        bool ownRun = found.JobId == job.JobId;
        bool member = found.ParentId != null;
        var item = await store.UpdateItemAsync(found.Id, row =>
        {
            var request = ReadRequest(row);
            if (ownRun && !member && excludedUsername != null)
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
        var rerun = !ownRun || member ? null
            : await StartAsync(wishlist, item, scheduled: false, ct, skipExisting: false) ?? await RunningJobAsync(item.Id, ct);
        await ChangedAsync();
        return (wishlist.Id, item.Id, rerun);
    }

    /// <summary>A source's song or album follows the search that replaces its wrong download.</summary>
    internal async Task FollowAsync(Guid itemId, JobSummaryDto job, CancellationToken ct)
    {
        if (await Store.ReadItemAsync(itemId, ct) is not { ParentId: not null } || !checking.TryAdd(itemId, job.JobId)) return;
        runs[job.JobId] = new(itemId, false, false, Stopwatch.GetTimestamp());
        await Store.UpdateItemAsync(itemId, row => row with { JobId = job.JobId, SubmissionId = job.Display.SubmissionId }, ct);
        shownRuns[job.JobId] = itemId;
        // It may have ended before it was known as this item's run.
        await FinishIfEndedAsync(job.JobId);
        await ChangedAsync();
    }

    // A job may end before it is known as an item's run: its end is then handed over here.
    private async Task FinishIfEndedAsync(Guid jobId)
    {
        var current = state.GetJobSummary(jobId)
            ?? (await jobs.LookupJobsAsync(new JobLookupRequestDto([jobId]), CancellationToken.None)).FirstOrDefault();
        if (current is { Lifecycle.LifecycleState: JobLifecycleState.Terminal }) finished.Writer.TryWrite(current);
    }

    // ── Running ───────────────────────────────────────────────────────────────

    /// <param name="members">For a source, which members to search for once it is read; null only reads it.</param>
    private async Task StartOrLeaveWaitingAsync(StoredWishlist wishlist, StoredWishlistItem item, Members? members, CancellationToken ct)
    {
        try { await StartAsync(wishlist, item, scheduled: false, ct, members: members); }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            // The item is saved; a later check picks it up.
            logger.LogDebug(exception, "Wishlist item {ItemId} was not checked when it changed", item.Id);
            await ChangedAsync();
        }
    }

    /// <param name="members">For a source, which members to search for once it is read; null only reads it.</param>
    private async Task<JobSummaryDto?> StartAsync(StoredWishlist wishlist, StoredWishlistItem item, bool scheduled,
        CancellationToken ct, bool skipExisting = true, Members? members = null)
    {
        if (item.IsSource)
            return await ReadSourceAsync(wishlist, item, scheduled, (member, isNew) => members switch
            {
                Members.Waiting => member.State != WishlistStore.Fulfilled,
                Members.New => isNew,
                _ => false,
            }, [], ct);
        // One of a source's: the source is read, and the job is its list with this member alone. What the
        // read finds new is searched for as an added item is.
        if (item.ParentId is Guid sourceId)
            return await Store.ReadItemAsync(sourceId, ct) is not { } source ? null
                : await ReadSourceAsync(wishlist, source, scheduled,
                    (member, isNew) => member.Id == item.Id || isNew && wishlist.SearchOnAdd, [item.Id], ct);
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
                    return row with { JobId = job.JobId, SubmissionId = job.Display.SubmissionId, ResultCount = 0 };
                }, CancellationToken.None);
                if (item.JobId is Guid shown) shownRuns.TryRemove(shown, out _);
                shownRuns[job.JobId] = item.Id;
                await DeleteRunAsync(replaced);
            }
        }
        finally
        {
            // Known as a run only once the item names it, so its end is recorded against that row.
            // Whatever happened to the row, the job runs, and its end must release the item.
            runs[job.JobId] = new(item.Id, searchOnly, scheduled, started);
        }
        await FinishIfEndedAsync(job.JobId);
        await ChangedAsync();
        return job;
    }

    // ── Sources ───────────────────────────────────────────────────────────────

    /// <summary>
    /// Reads a source and brings its members up to what it lists now: new ones are added, and ones it no
    /// longer lists go unless they were downloaded or excluded. The members <paramref name="wanted"/>
    /// picks (it is told which are new) are then searched for, as one job of the source's list.
    /// </summary>
    /// <param name="asked">Members this read is for, whose check is over even when it could not start.</param>
    /// <returns>The job that searches, or shows why the source could not be read. Null when there is nothing to search for.</returns>
    private async Task<JobSummaryDto?> ReadSourceAsync(StoredWishlist wishlist, StoredWishlistItem source, bool scheduled,
        Func<StoredWishlistItem, bool, bool> wanted, IReadOnlyList<Guid> asked, CancellationToken ct)
    {
        // One read per source at a time.
        if (!checking.TryAdd(source.Id, Guid.Empty)) return null;
        var started = new List<(Guid Member, Guid Job)>();
        var replaced = new HashSet<Guid>();
        Guid submissionId = Guid.NewGuid();
        bool failed = false, newOnly = false, listedAll = false;
        // The source's job ends once it is read; the list it gave does the searching.
        Guid? list = null;
        string? title = null;
        JobSummaryDto? job = null;
        try
        {
            var request = ReadRequest(source);
            newOnly = request.NewOnly == true;
            var options = ReadOptions(wishlist);
            long began = Stopwatch.GetTimestamp();
            job = await submissions.SubmitSourceAsync((ExtractJobDraftDto)request.Job, new SubmissionOptionsDto(
                ProfileNames: [.. (options.ProfileNames ?? []).Concat(request.ProfileNames ?? []).Distinct(StringComparer.Ordinal)],
                DownloadSettings: DownloadSettingsPatchDtoMapper.Combine(options.DownloadSettings, DownloadRecord(wishlist.Id, skipExisting: true))),
                submissionId, async (extract, token) =>
                {
                    // The job that could not read its source is kept, to show why.
                    if (extract.PlannedExtractionFailure != null) return failed = true;
                    var now = DateTimeOffset.UtcNow;
                    var keep = new HashSet<Guid>();
                    int listed = 0, added = 0, removed = 0;
                    await Store.ChangeMembersAsync(source.Id, members =>
                    {
                        var known = members.ToDictionary(member => member.MemberKey!, StringComparer.Ordinal);
                        var save = new List<StoredWishlistItem>();
                        var seen = new HashSet<string>(StringComparer.Ordinal);
                        foreach (Job leaf in Leaves(extract.Result))
                        {
                            var command = SubmissionSpecification.CommandFrom(leaf, includeDescendants: false);
                            string key = MemberKey(command);
                            // Listed twice is wanted once.
                            if (!seen.Add(key)) continue;
                            bool isNew = !known.Remove(key, out var member);
                            member ??= new StoredWishlistItem(Guid.NewGuid(), source.WishlistId,
                                JsonSerializer.Serialize(MemberRequest(command), Json), false, nameof(WishlistItemState.Waiting), false, now,
                                ParentId: source.Id, MemberKey: key, Excluded: newOnly);
                            var next = member with { Position = ++listed };
                            if (isNew) added++;
                            if (!member.Excluded && wanted(member, isNew) && checking.TryAdd(member.Id, leaf.Id))
                            {
                                keep.Add(leaf.Id);
                                started.Add((member.Id, leaf.Id));
                                // What a read finds new is searched for as an added item is, not as a scheduled check.
                                leaf.UseWishlistSearch = scheduled && !isNew;
                                runs[leaf.Id] = new(member.Id, false, scheduled, began);
                                if (member.SubmissionId is Guid old) replaced.Add(old);
                                if (member.JobId is Guid shown) shownRuns.TryRemove(shown, out _);
                                shownRuns[leaf.Id] = member.Id;
                                next = next with { JobId = leaf.Id, SubmissionId = submissionId, ResultCount = 0 };
                            }
                            if (next != member || isNew) save.Add(next);
                        }
                        // What the source no longer lists goes, unless it was downloaded or left out by hand.
                        Guid[] gone = known.Values.Where(member => member.State == nameof(WishlistItemState.Waiting) && !member.Excluded
                            && !checking.ContainsKey(member.Id)).Select(member => member.Id).ToArray();
                        removed = gone.Length;
                        return (save, gone);
                    }, token);
                    listedAll = true;
                    logger.LogDebug("Wishlist source {ItemId} read: {Listed} listed, {Added} new, {Removed} gone, {Searching} to search for",
                        source.Id, listed, added, removed, keep.Count);
                    list = (extract.Result as JobList)?.Id;
                    title = extract.Result is JobList { ItemName.Length: > 0 } named ? named.ItemName : null;
                    return keep.Count > 0 && Prune(extract, keep);
                }, ct);
        }
        catch
        {
            foreach (var (member, memberJob) in started)
            {
                runs.TryRemove(memberJob, out _);
                checking.TryRemove(member, out _);
            }
            throw;
        }
        finally { checking.TryRemove(source.Id, out _); }

        if (job != null && list is Guid searching) reads[searching] = [.. started];
        Guid? shownBefore = null;
        var read = DateTimeOffset.UtcNow;
        await Store.UpdateItemAsync(source.Id, row =>
        {
            shownBefore = row.SubmissionId;
            return row with { LastCheckedAt = read, JobId = failed ? job!.JobId : null, SubmissionId = failed ? submissionId : null,
                Title = title ?? row.Title,
                // Added for what is new: now that what it listed is left out, it is read like any other.
                RequestJson = newOnly && listedAll ? JsonSerializer.Serialize(ReadRequest(row) with { NewOnly = null }, Json) : row.RequestJson };
        }, CancellationToken.None);
        // A member asked for that the read did not start is checked all the same: the schedule moves on.
        foreach (Guid member in asked.Where(id => started.All(run => run.Member != id)))
            await Store.UpdateItemAsync(member, row => row with { LastCheckedAt = read }, CancellationToken.None);
        foreach (Guid old in replaced.Append(shownBefore ?? Guid.Empty).Where(id => id != Guid.Empty && id != submissionId))
            await DeleteRunAsync(old);
        // The list may have ended before its read was known.
        if (job != null && list is Guid listed) await FinishIfEndedAsync(listed);
        await ChangedAsync();
        return job;
    }

    // The songs and albums a source's job would search for: everything but the lists that hold them.
    private static IEnumerable<Job> Leaves(Job? job) => job switch
    {
        null => [],
        ExtractJob extract => Leaves(extract.Result),
        JobList list => list.Jobs.SelectMany(Leaves),
        _ => [job],
    };

    // Leaves only the jobs to keep, and the lists that still hold any. False when nothing is left.
    private static bool Prune(Job job, HashSet<Guid> keep)
    {
        if (job is ExtractJob extract) return extract.Result != null && Prune(extract.Result, keep);
        if (job is not JobList list) return keep.Contains(job.Id);
        list.RemoveJobs(list.Jobs.Where(child => !Prune(child, keep)).Select(child => child.Id).ToHashSet());
        return list.Jobs.Count > 0;
    }

    /// <summary>
    /// What tells a source's members apart from one read to the next: a song is its artist and title, an
    /// album its artist and name. Which album a song is listed under may change between reads without
    /// making it another song.
    /// </summary>
    internal static string MemberKey(NormalizedJobCommand command)
    {
        static string Part(string? text) => (text ?? "").Trim().ToLowerInvariant();
        // One without a name is told apart by what else says which it is.
        static string Unnamed(string? name, params string?[] others)
            => Part(name).Length > 0 ? "" : string.Concat(others.Select(other => "\n" + Part(other)));
        return command switch
        {
            { SongQuery: { } song } => $"song\n{Part(song.Artist)}\n{Part(song.Title)}{Unnamed(song.Title, song.Uri)}",
            { AlbumQuery: { } album } => $"album\n{Part(album.Artist)}\n{Part(album.Album)}{Unnamed(album.Album, album.SearchHint, album.Uri)}",
            _ => $"{command.Kind}\n{Part(command.QueryText ?? command.Input ?? command.ItemName)}",
        };
    }

    // A member as the item it is shown as. It runs as its source's job, not from this.
    private static WishlistItemRequestDto MemberRequest(NormalizedJobCommand command) => new(command switch
    {
        { SongQuery: { } song } => new SongJobDraftDto(ServerSnapshotMapper.ToSongQueryDto(song)),
        { AlbumQuery: { } album } => new AlbumJobDraftDto(ServerSnapshotMapper.ToAlbumQueryDto(album)),
        _ => new ExtractJobDraftDto(command.SourceInfo?.PreviewTitle ?? command.QueryText ?? command.Input ?? command.ItemName
            ?? command.Kind.ToString()),
    });

    // What a review of the source chose, by member: wanted when any listing of it was chosen.
    private async Task<IReadOnlyDictionary<string, (NormalizedJobCommand Command, bool Wanted)>> ReadReviewAsync(
        WishlistItemRequestDto request, CancellationToken ct)
    {
        var reviewed = new Dictionary<string, (NormalizedJobCommand, bool)>(StringComparer.Ordinal);
        if (request?.Review is not { } review) return reviewed;
        if (request.Job is not ExtractJobDraftDto) throw new ArgumentException("Only a playlist, file or artist is reviewed.");
        var choice = await previews.ReadChoiceAsync(review.PreviewId, review.Revision, review.Selection, review.SubtreeOverrides, ct)
            ?? throw new ArgumentException("The review is no longer available. Review the item again.");
        foreach (var (_, command, chosen) in choice)
        {
            string key = MemberKey(command);
            reviewed[key] = (command, chosen || reviewed.GetValueOrDefault(key).Item2);
        }
        return reviewed;
    }

    /// <summary>
    /// The rows of a preview of a source item that stand for members it excludes, so a review of the item
    /// starts from what is excluded now. Null when the item or the preview is gone.
    /// </summary>
    public async Task<IReadOnlyList<string>?> ListExcludedRefsAsync(Guid itemId, Guid previewId, long revision, CancellationToken ct)
    {
        if (await Store.ReadItemAsync(itemId, ct) is null
            || await previews.ReadChoiceAsync(previewId, revision, null, null, ct) is not { } choice) return null;
        var excluded = (await Store.ReadMembersAsync(itemId, ct)).Where(member => member.Excluded)
            .Select(member => member.MemberKey!).ToHashSet(StringComparer.Ordinal);
        return choice.Where(node => excluded.Contains(MemberKey(node.Command))).Select(node => node.Ref).ToArray();
    }

    // A review says of each member it shows whether it is wanted: the item excludes exactly those it left out.
    private async Task ExcludeAsync(StoredWishlistItem source, IReadOnlyDictionary<string, (NormalizedJobCommand Command, bool Wanted)> reviewed,
        CancellationToken ct)
    {
        if (reviewed.Count == 0) return;
        var now = DateTimeOffset.UtcNow;
        var cancel = new List<Guid>();
        await Store.ChangeMembersAsync(source.Id, members =>
        {
            var known = members.ToDictionary(member => member.MemberKey!, StringComparer.Ordinal);
            var save = new List<StoredWishlistItem>();
            foreach (var (key, (command, wanted)) in reviewed)
            {
                if (known.TryGetValue(key, out var member))
                {
                    if (member.Excluded == !wanted) continue;
                    if (!wanted && checking.TryGetValue(member.Id, out Guid job)) cancel.Add(job);
                    save.Add(member with { Excluded = !wanted });
                }
                // One not read yet is listed by the source's read, unless it is to stay out.
                else if (!wanted)
                    save.Add(new StoredWishlistItem(Guid.NewGuid(), source.WishlistId,
                        JsonSerializer.Serialize(MemberRequest(command), Json), false, nameof(WishlistItemState.Waiting), false, now,
                        ParentId: source.Id, MemberKey: key, Excluded: true, Position: int.MaxValue));
            }
            return (save, []);
        }, ct);
        foreach (Guid job in cancel) supervisor.CancelJob(job);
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
        if (runs.ContainsKey(job.JobId) || reads.ContainsKey(job.JobId)
            || job.Relationships.SourceJobId is Guid source && shownRuns.ContainsKey(source) && Succeeded(job))
            finished.Writer.TryWrite(job);
    }

    private static bool Succeeded(JobSummaryDto job)
        => job.Lifecycle.TerminalOutcome is JobTerminalOutcome.Succeeded or JobTerminalOutcome.PartialSuccess;

    private async Task FinishAsync(JobSummaryDto job, CancellationToken ct)
    {
        var store = Store;
        var now = DateTimeOffset.UtcNow;
        if (reads.TryRemove(job.JobId, out var started))
        {
            // The read's job is over, so are the checks it never got to: cancelled, or failed as a whole.
            foreach (var (member, memberJob) in started)
                if (runs.TryRemove(memberJob, out _))
                {
                    checking.TryRemove(member, out _);
                    await store.UpdateItemAsync(member, row => row with { LastCheckedAt = now }, ct);
                }
            await ChangedAsync();
            return;
        }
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

        if (!runs.TryRemove(job.JobId, out _)) return;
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
                bool fulfilled = Succeeded(job) || exists;
                bool news = Succeeded(job);
                // A source's members share its list: that stays while any of them shows it.
                bool drop = nothing && row.SubmissionId == job.Display.SubmissionId;
                if (drop) obsolete = row.SubmissionId;
                return row with
                {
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
            // Finished checks are recorded one at a time: a view that never completes must not hold up the rest.
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(TimeSpan.FromSeconds(30));
            try
            {
                while (view is { IsComplete: false })
                    view = (await searchViews.GetUpdatesAsync(view.ViewId, view.Revision, waitForChange: true, limit.Token))?.Summary;
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                logger.LogWarning("The results of wishlist search {JobId} took too long to count; the next check counts again", jobId);
                return 0;
            }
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
            if (await Store.ShowsSubmissionAsync(id)) return;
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
        if (SearchesOnly(wishlist) && item.JobId is Guid shown
            && (await jobs.LookupJobsAsync(new JobLookupRequestDto([shown]), CancellationToken.None)).FirstOrDefault()
                is { Display.Kind: ServerJobKind.Search })
            await DeleteRunAsync(item.SubmissionId);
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
        try { await StartAsync(wishlist, next, scheduled: true, ct, members: wishlist.SearchOnAdd ? Members.New : null); }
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
        submissions.ResolveEffectiveSettings(new JobRequestDto(SearchesOnly(wishlist) ? AsSearch(request.Job)
            // The kept text of an upload has no part in the settings.
            : request.Job is ExtractJobDraftDto { InputText: not null } text ? text with { InputText = null } : request.Job,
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
        Guid[] ids = items.Select(item => item.JobId).OfType<Guid>().ToArray();
        var known = ids.Length == 0 ? []
            : (await jobs.LookupJobsAsync(new JobLookupRequestDto(ids), ct)).ToDictionary(job => job.JobId);
        var counts = items.FirstOrDefault(item => item.IsSource) is { } source ? await Store.CountMembersAsync(source.WishlistId, ct) : [];
        return items.Select(item =>
        {
            var job = item.JobId is Guid id ? known.GetValueOrDefault(id) : null;
            var itemState = Enum.Parse<WishlistItemState>(item.State);
            // Results that were deleted from the searches are no longer there to choose from.
            if (itemState == WishlistItemState.Found && job == null) itemState = WishlistItemState.Waiting;
            var members = counts.GetValueOrDefault(item.Id);
            // A source is fulfilled while everything it lists is. It is read again all the same.
            if (members is { Wanted: > 0, Waiting: 0 }) itemState = WishlistItemState.Fulfilled;
            return new WishlistItemDto(item.Id, item.WishlistId, ReadRequest(item), itemState, item.HasNews || members is { News: > 0 },
                checking.ContainsKey(item.Id), item.AddedAt, item.LastCheckedAt, item.FoundAt, job,
                item.ParentId, item.Excluded, members?.Wanted ?? 0, members?.Waiting ?? 0, members?.Excluded ?? 0, item.Title);
        }).ToArray();
    }
}
