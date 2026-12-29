using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using System.Threading.Channels;
using Microsoft.Extensions.Options;
using Sockseek.Api;
using Sockseek.Core;
using Sockseek.Core.Jobs;
using Sockseek.Core.Planning;
using Sockseek.Core.Services;
using Sockseek.Core.Settings;
using Sockseek.Persistence.Wishlists;
using Sockseek.Server.Persistence;
using Sockseek.Server.Planning;

namespace Sockseek.Server.Wishlists;

/// <summary>
/// Owns wishlists: lists of job drafts that are searched for until found. An
/// item runs as an ordinary job when it is added or asked for; automatic
/// wishlists also check one waiting item per Soulseek wishlist interval, with
/// the server's wishlist search, by turns with <see cref="IScheduledSearches"/>. A source (a
/// playlist, a file, an artist) is read for its songs and albums, which are items of their own under it: each
/// is checked, found and excluded like any other, and runs as one job of the
/// source's list. A daemon feature: it needs the database.
/// </summary>
public sealed class WishlistService : BackgroundService
{
    // The server sends its interval at login; this is what it has long been.
    private static readonly TimeSpan DefaultInterval = TimeSpan.FromMinutes(12);
    // A playlist or list changes rarely. Checking one of its members reads it as well.
    private static readonly TimeSpan SourceInterval = TimeSpan.FromDays(1);
    private static readonly JsonSerializerOptions Json = CreateJson();

    private static JsonSerializerOptions CreateJson()
    {
        var json = SockseekApiJson.CreateSerializerOptions();
        // MemberEdit is no part of the API.
        json.TypeInfoResolverChain.Add(new DefaultJsonTypeInfoResolver());
        return json;
    }

    private readonly PersistenceCoordinator persistence;
    private readonly JobSubmissions submissions;
    private readonly JobReadService jobs;
    private readonly EngineSupervisor supervisor;
    private readonly EngineStateStore state;
    private readonly SearchViewCoordinator searchViews;
    private readonly DaemonRuntime runtime;
    private readonly InputArtifactCoordinator inputArtifacts;
    private readonly JobPreviewCoordinator previews;
    private readonly IScheduledSearches others;
    private bool othersTurn;
    private readonly ILogger<WishlistService> logger;
    private readonly WishlistExports exports;
    private readonly Channel<JobSummaryDto> finished = Channel.CreateUnbounded<JobSummaryDto>(
        new UnboundedChannelOptions { SingleReader = true });
    private readonly Checks checks = new();
    // The runs whose results a query item shows or showed. A download started from one fulfils the
    // item, even after newer results replaced them while the download waited in a queue.
    private readonly ConcurrentDictionary<Guid, Guid> shownRuns = [];
    private long revision;

    /// <summary>Which of a source's members a read of it searches for: none unless said.</summary>
    /// <param name="New">Those the read finds new.</param>
    /// <param name="Waiting">Those not downloaded yet.</param>
    /// <param name="Member">This one, whose check is over even when the read could not start it.</param>
    /// <param name="Again">Its download was wrong: that one is fetched whatever is there already, and stays an item even when it is no longer listed.</param>
    private readonly record struct Wanted(bool New = false, bool Waiting = false, Guid? Member = null, bool Again = false)
    {
        public bool IsAgain(Guid member) => Again && member == Member;
    }

    /// <summary>What the user changed of a source's song or album. The rest stays as the source and its settings have it.</summary>
    private sealed record MemberEdit(JobDraftDto? Job, DownloadSettingsPatchDto? DownloadSettings, IReadOnlyList<string>? ProfileNames);

    private sealed record Run(Guid ItemId, bool SearchOnly, bool Scheduled, long Started, Guid? SourceId = null);

    /// <summary>
    /// What is being checked now. An item has one check at a time: reserved while its job is
    /// submitted, then known by that job, whose end releases it. The checks a source's read started
    /// run under the list it gave, and end with that list at the latest.
    /// </summary>
    private sealed class Checks
    {
        // Guid.Empty while the item is reserved and its job not yet known.
        private readonly ConcurrentDictionary<Guid, Guid> jobs = [];
        private readonly ConcurrentDictionary<Guid, Run> runs = [];
        private readonly ConcurrentDictionary<Guid, Guid[]> lists = [];

        public int Count => jobs.Count;
        public bool Has(Guid itemId) => jobs.ContainsKey(itemId);
        /// <summary>How many of a source's members are being checked.</summary>
        public int CountOf(Guid sourceId) => runs.Values.Count(run => run.SourceId == sourceId);
        public Guid? JobOf(Guid itemId) => jobs.TryGetValue(itemId, out Guid job) && job != Guid.Empty ? job : null;
        /// <summary>Whether the end of this job ends a check, or the checks of a list.</summary>
        public bool EndsWith(Guid jobId) => runs.ContainsKey(jobId) || lists.ContainsKey(jobId);

        /// <summary>False when the item is being checked already.</summary>
        public bool Reserve(Guid itemId, Guid jobId = default) => jobs.TryAdd(itemId, jobId);
        /// <summary>The item is no longer checked: its check is recorded, or its reservation started nothing.</summary>
        public void Release(Guid itemId) => jobs.TryRemove(itemId, out _);
        /// <summary>The reserved item's job is known; its end counts once it has <see cref="Begin"/>.</summary>
        public void Name(Guid itemId, Guid jobId) => jobs[itemId] = jobId;
        public void Begin(Guid jobId, Run run) => runs[jobId] = run;
        public void BeginList(Guid listId, IEnumerable<Guid> jobIds) => lists[listId] = [.. jobIds];

        /// <summary>
        /// The check this job was, taken once: null when it was none, or was taken already. Its item stays
        /// checked until it is <see cref="Release">released</see>, once the outcome is recorded.
        /// </summary>
        public Run? End(Guid jobId) => runs.TryRemove(jobId, out var run) ? run : null;

        /// <summary>The checks of a list that it never got to, now over. Null when the job is no such list.</summary>
        public IReadOnlyList<Run>? EndList(Guid listId)
        {
            if (!lists.TryRemove(listId, out var started)) return null;
            Run[] unfinished = [.. started.Select(End).OfType<Run>()];
            foreach (var run in unfinished) Release(run.ItemId);
            return unfinished;
        }
    }

    /// <summary>Overrides the server's wishlist interval.</summary>
    internal TimeSpan? CheckInterval { get; set; }

    public WishlistService(PersistenceCoordinator persistence, JobSubmissions submissions, JobReadService jobs,
        EngineSupervisor supervisor, EngineStateStore state, SearchViewCoordinator searchViews, DaemonRuntime runtime,
        InputArtifactCoordinator inputArtifacts, JobPreviewCoordinator previews, IScheduledSearches others,
        IOptions<ServerOptions> options, ILogger<WishlistService> logger)
    {
        this.others = others;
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
        exports = new(new PathVariableContext(options.Value.ConfigDir), logger);
    }

    private WishlistStore Store => persistence.Wishlists
        ?? throw new NotSupportedException("Wishlists are unavailable because persistence is disabled or not started.");

    // ── Wishlists ─────────────────────────────────────────────────────────────

    public async Task<IReadOnlyList<WishlistDto>> ListAsync(CancellationToken ct)
        => (await Store.ReadWishlistsAsync(ct)).Select(ToDto).ToArray();

    public async Task<WishlistDto?> GetAsync(Guid wishlistId, CancellationToken ct)
        => await Store.ReadWishlistAsync(wishlistId, ct) is { } wishlist ? ToDto(wishlist) : null;

    public Task<WishlistItemDto?> GetItemAsync(Guid itemId, CancellationToken ct) => ReadDtoAsync(itemId, ct);

    public async Task<WishlistDto> CreateAsync(WishlistSettingsDto settings, CancellationToken ct)
    {
        var wishlist = ToStored(Guid.NewGuid(), DateTimeOffset.UtcNow, Validate(settings));
        await exports.StartAsync(Store, wishlist, ct);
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
        var changed = ToStored(wishlistId, current.CreatedAt, settings) with { Notes = current.Notes };
        if (changed.ExportPath != current.ExportPath) await exports.StartAsync(Store, changed, ct);
        // Deleted meanwhile: it is not brought back.
        if (!await Store.UpdateWishlistAsync(changed, ct)) return null;
        await ChangedAsync();
        return ToDto((await Store.ReadWishlistAsync(wishlistId, ct))!);
    }

    public async Task<WishlistDto?> UpdateNotesAsync(Guid wishlistId, string notes, CancellationToken ct)
    {
        if (notes is null) throw new ArgumentException("The notes are missing.");
        if (!await Store.UpdateNotesAsync(wishlistId, notes.Trim(), ct)) return null;
        await ChangedAsync();
        return await GetAsync(wishlistId, ct);
    }

    public async Task<bool> DeleteAsync(Guid wishlistId, CancellationToken ct)
    {
        if (await Store.ReadWishlistAsync(wishlistId, ct) is not { } wishlist) return false;
        var items = await Store.ReadItemsAsync(wishlistId, ct);
        foreach (var source in items.Where(item => item.IsSource).ToArray())
            items.AddRange(await Store.ReadMembersAsync(source.Id, ct));
        if (!await Store.DeleteWishlistAsync(wishlistId, ct)) return false;
        foreach (var item in items) await ReleaseAsync(wishlist, item);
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
        if (excluded && checks.JobOf(itemId) is Guid job) supervisor.CancelJob(job);
        await ChangedAsync();
        return await ReadDtoAsync(itemId, ct);
    }

    /// <param name="itemId">Chosen by a client that shows the item before the daemon answers; adding it twice adds it once.</param>
    /// <param name="search">False leaves the item for the next check whatever the wishlist says: it was just searched for.</param>
    public async Task<WishlistItemDto?> AddItemAsync(Guid wishlistId, SaveWishlistItemRequestDto save, CancellationToken ct,
        Guid? itemId = null, bool search = true)
    {
        if (await Store.ReadWishlistAsync(wishlistId, ct) is not { } wishlist) return null;
        if (itemId is Guid known && await ReadDtoAsync(known, ct) is { } existing)
            return existing.WishlistId == wishlistId && existing.ParentItemId == null ? existing
                : throw new ArgumentException("This item ID is already in use.");
        var reviewed = await ReadReviewAsync(save, ct);
        var request = await ValidateAsync(wishlist, null, save.Item, ct);
        var item = new StoredWishlistItem(itemId ?? Guid.NewGuid(), wishlistId, JsonSerializer.Serialize(request, Json),
            request.Job is ExtractJobDraftDto, nameof(WishlistItemState.Waiting), false, DateTimeOffset.UtcNow);
        item = WantedForNew(item, save);
        await Store.AddItemAsync(item, ct);
        await ExcludeAsync(item, reviewed, ct);
        // A source is read at once whatever the wishlist says, to list what it holds.
        if (item.IsSource) await StartOrLeaveWaitingAsync(wishlist, item, new(Waiting: search && wishlist.SearchOnAdd), ct);
        else if (search && wishlist.SearchOnAdd) await StartOrLeaveWaitingAsync(wishlist, item, default, ct);
        else await ChangedAsync();
        return await ReadDtoAsync(item.Id, ct);
    }

    public async Task<WishlistItemDto?> UpdateItemAsync(Guid itemId, SaveWishlistItemRequestDto save, CancellationToken ct)
    {
        if (await Store.ReadItemAsync(itemId, ct) is not { } current
            || await Store.ReadWishlistAsync(current.WishlistId, ct) is not { } wishlist) return null;
        var reviewed = await ReadReviewAsync(save, ct);
        var request = await ValidateAsync(wishlist, current, save.Item, ct);
        // Another source is wanted for what is new from today on, the same one with other settings from the day it was.
        bool sameSource = (ReadRequest(current).Job as ExtractJobDraftDto)?.Input == (request.Job as ExtractJobDraftDto)?.Input;
        var item = await Store.UpdateItemAsync(itemId, row => WantedForNew(Changed(row, request), save, sameSource ? row.NewSince : null), ct);
        if (item == null) return null;
        if (save.Review == null && BecomesNewOnly(current, save.NewOnly)) await ForgetListedAsync(wishlist, item, ct);
        await ExcludeAsync(item, reviewed, ct);
        // Searched for as an added item is. A source is read at once all the same: what it holds may have changed.
        if (item.IsSource || wishlist.SearchOnAdd && item.State != WishlistStore.Fulfilled && !item.Excluded)
            await StartOrLeaveWaitingAsync(wishlist, item, new(Waiting: wishlist.SearchOnAdd), ct);
        else await ChangedAsync();
        return await ReadDtoAsync(itemId, ct);
    }

    // Of a source's song or album only what was changed is kept, so what the source says later still holds for the rest.
    private static StoredWishlistItem Changed(StoredWishlistItem row, WishlistItemRequestDto request)
    {
        if (row.ParentId == null) return row with { RequestJson = JsonSerializer.Serialize(request, Json) };
        var settings = request.Job.DownloadSettings;
        var job = request.Job with { DownloadSettings = null };
        var edit = new MemberEdit(
            job == ReadSaid(row).Job with { DownloadSettings = null } ? null : job,
            DownloadSettingsPatchDtoMapper.ToCore(settings).Operations.Count == 0 ? null : settings,
            request.ProfileNames is { Count: > 0 } profiles ? profiles : null);
        return row with { EditJson = edit == new MemberEdit(null, null, null) ? null : JsonSerializer.Serialize(edit, Json) };
    }

    // A source says more of a song or album than its name, such as its link. A client that changes the name may not give that back.
    private static JobDraftDto Completed(JobDraftDto job, JobDraftDto said) => (job, said) switch
    {
        (SongJobDraftDto { SongQuery: var to } song, SongJobDraftDto { SongQuery: var from }) => song with { SongQuery = to with
        {
            Uri = to.Uri ?? from.Uri, ArtistMaybeWrong = to.ArtistMaybeWrong || from.ArtistMaybeWrong && to.Artist == from.Artist,
        } },
        (AlbumJobDraftDto { AlbumQuery: var to } album, AlbumJobDraftDto { AlbumQuery: var from }) => album with { AlbumQuery = to with
        {
            Uri = to.Uri ?? from.Uri, SearchHint = to.SearchHint ?? from.SearchHint,
            ArtistMaybeWrong = to.ArtistMaybeWrong || from.ArtistMaybeWrong && to.Artist == from.Artist,
        } },
        _ => throw new ArgumentException("A song or album of a playlist, file or artist stays what it is there."),
    };

    // Its next read then excludes what it finds new, unless a review has already said what is excluded.
    private static StoredWishlistItem WantedForNew(StoredWishlistItem item, SaveWishlistItemRequestDto save, DateOnly? since = null)
    {
        if (save.NewOnly == true && !item.IsSource) throw new ArgumentException("Only a playlist, file or artist can be wanted for what is new.");
        return item with
        {
            NewOnly = save.Review == null && (save.NewOnly ?? item.NewOnly),
            NewSince = save.NewOnly switch { true => since ?? Today, false => null, null => item.NewSince },
        };
    }

    private static DateOnly Today => DateOnly.FromDateTime(DateTime.Now);

    // What a source already lists is then found anew, as by one being added. Of one that was so before, it stays as chosen.
    private static bool BecomesNewOnly(StoredWishlistItem source, bool? newOnly) => newOnly == true && source.NewSince == null;
    private static bool IsFoundAnew(StoredWishlistItem member) => member.State != WishlistStore.Fulfilled && !member.Excluded;

    // Whether a source's read excludes something it did not list before: at first all but what is still to come out.
    private static bool ExcludesFound(StoredWishlistItem source, JobSourceInfo? found) => ExcludesFound(source.NewOnly, source.NewSince, found);
    private static bool ExcludesFound(bool newOnly, DateOnly? newSince, JobSourceInfo? found)
        => newOnly ? CompareRelease(found?.ReleaseDate, Today) <= 0
            : newSince is { } day && CompareRelease(found?.ReleaseDate, day) < 0;

    /// <summary>
    /// Whether something came out before (negative) or after (positive) a day. Zero also where that is not known:
    /// one of which only the year is known came out neither before nor after a day of that year.
    /// </summary>
    /// <param name="date">As YYYYMMDD with 00 for an unknown month or day.</param>
    internal static int CompareRelease(int? date, DateOnly day)
    {
        if (date is not { } known) return 0;
        int unit = known / 100 % 100 == 0 ? 10_000 : known % 100 == 0 ? 100 : 1;
        return (known / unit).CompareTo((day.Year * 10_000 + day.Month * 100 + day.Day) / unit);
    }

    public async Task<WishlistItemDto?> MoveItemAsync(Guid itemId, Guid wishlistId, CancellationToken ct)
    {
        if (await Store.ReadItemAsync(itemId, ct) is not { } current
            || await Store.ReadWishlistAsync(wishlistId, ct) is not { } target) return null;
        if (current.ParentId != null) throw new ArgumentException("A song or album of a playlist, file or artist moves with it.");
        await ValidateAsync(target, current, ReadRequest(current), ct);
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
    /// <returns>How many checks started: none when the item is excluded or already being checked, or its source did not give it. Null when it is gone.</returns>
    public async Task<RunWishlistResponseDto?> RunItemAsync(Guid itemId, CancellationToken ct)
    {
        if (await Store.ReadItemAsync(itemId, ct) is not { } item
            || await Store.ReadWishlistAsync(item.WishlistId, ct) is not { } wishlist) return null;
        if (item.Excluded) return new(0);
        // Asking again for something already taken from its results reopens it.
        if (SearchesOnly(wishlist) && item.State == WishlistStore.Fulfilled)
            item = await Store.UpdateItemAsync(itemId, row => row with { State = nameof(WishlistItemState.Found) }, ct) ?? item;
        return new(await StartAsync(wishlist, item, scheduled: false, ct, members: new(Waiting: true)) != null ? 1 : 0);
    }

    /// <summary>The item that shows this job as its run.</summary>
    internal async Task<StoredWishlistItem?> FindByRunAsync(Guid jobId, CancellationToken ct)
        => persistence.Wishlists is { } store ? await store.FindItemByJobAsync(jobId, ct) : null;

    /// <summary>The item the user added that shows this submission as its run.</summary>
    internal async Task<StoredWishlistItem?> FindBySubmissionAsync(Guid submissionId, CancellationToken ct)
        => persistence.Wishlists is { } store ? await store.FindItemBySubmissionAsync(submissionId, ct) : null;

    /// <summary>Changes an item to what its run was edited to.</summary>
    internal async Task<StoredWishlistItem> EditAsync(StoredWishlistItem item, JobRerunDraftDto edited, CancellationToken ct)
    {
        if (await Store.ReadWishlistAsync(item.WishlistId, ct) is not { } wishlist) return item;
        var request = await ValidateAsync(wishlist, item, ItemRequest(edited), ct);
        var changed = await Store.UpdateItemAsync(item.Id, row => Changed(row, request), ct);
        await ChangedAsync();
        return changed ?? item;
    }

    /// <summary>Runs an item again. It follows the new run.</summary>
    /// <returns>The run that started, or the one already in progress. Null when there is none: the item is gone, or its source could not be read or does not list it.</returns>
    /// <exception cref="InvalidOperationException">A source was read, and nothing in it is searched for.</exception>
    internal async Task<JobSummaryDto?> RunAgainAsync(StoredWishlistItem item, CancellationToken ct)
    {
        if (await Store.ReadWishlistAsync(item.WishlistId, ct) is not { } wishlist) return null;
        // A source shows a job only when it could not be read. That job goes once it is.
        if (item.IsSource)
            return await StartAsync(wishlist, item, scheduled: false, ct, members: new(Waiting: true))
                ?? throw new InvalidOperationException("The wishlist read it again. There is nothing in it to search for.");
        if (item.ParentId != null) return await StartAsync(wishlist, item, scheduled: false, ct) ?? await RunningJobAsync(item.Id, ct);
        await RunItemAsync(item.Id, ct);
        return await RunningJobAsync(item.Id, ct) ?? (await ReadDtoAsync(item.Id, ct))?.Job;
    }

    private async Task<JobSummaryDto?> RunningJobAsync(Guid itemId, CancellationToken ct)
        => checks.JobOf(itemId) is Guid run ? await SummaryAsync(run, ct) : null;

    private async Task<JobSummaryDto?> SummaryAsync(Guid jobId, CancellationToken ct)
        => state.GetJobSummary(jobId) ?? (await jobs.LookupJobsAsync(new JobLookupRequestDto([jobId]), ct)).FirstOrDefault();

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
                if (await StartAsync(wishlist, item, scheduled: false, ct, members: new(Waiting: true)) != null) started++;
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

    /// <summary>A check that is not over yet still decides what becomes of the item.</summary>
    /// <exception cref="InvalidOperationException">The item is being checked.</exception>
    internal void EnsureNotChecked(StoredWishlistItem item)
    {
        if (checks.Has(item.Id)) throw BeingChecked();
    }

    private static InvalidOperationException BeingChecked() => new("The wishlist is still checking this item. Try again once it is done.");

    /// <summary>
    /// Searches again for an item whose download was wrong, as <paramref name="edited"/> when it was changed.
    /// The item keeps the settings in <paramref name="over"/>, and is wanted again if it was excluded.
    /// </summary>
    /// <returns>Null when the item's source could not be read or does not list it, so the item has no run yet.</returns>
    internal async Task<JobSummaryDto?> RetryWrongDownloadAsync(StoredWishlistItem wrong, JobRerunDraftDto? edited,
        DownloadSettingsPatchDto? over, CancellationToken ct)
    {
        var wishlist = await Store.ReadWishlistAsync(wrong.WishlistId, ct) ?? throw Gone();
        var request = edited == null ? null : await ValidateAsync(wishlist, wrong, ItemRequest(edited), ct);
        // The item is taken before it is put back to waiting: a scheduled check could pick it up in between.
        // One of a source's is taken by the read of its source.
        if (wrong.ParentId is Guid source ? checks.Has(source) : !checks.Reserve(wrong.Id)) throw BeingChecked();
        StoredWishlistItem item;
        try
        {
            item = await Store.UpdateItemAsync(wrong.Id, row =>
            {
                var wanted = request ?? ReadRequest(row);
                wanted = wanted with { Job = wanted.Job with {
                    DownloadSettings = DownloadSettingsPatchDtoMapper.Combine(wanted.Job.DownloadSettings, over) } };
                return Changed(Undownloaded(row) with { Excluded = false }, wanted);
            }, ct) ?? throw Gone();
        }
        catch
        {
            if (wrong.ParentId == null) checks.Release(wrong.Id);
            throw;
        }
        return await StartAsync(wishlist, item, scheduled: false, ct, again: true, reserved: true) ?? await RunningJobAsync(item.Id, ct);

        static InvalidOperationException Gone() => new("The wishlist item is no longer there.");
    }

    /// <summary>Takes back what a refused request for a wrong download changed of its item.</summary>
    internal async Task RestoreAsync(StoredWishlistItem before)
    {
        await Store.UpdateItemAsync(before.Id, row => row with
        {
            RequestJson = before.RequestJson, EditJson = before.EditJson, State = before.State, HasNews = before.HasNews,
            FoundAt = before.FoundAt, Excluded = before.Excluded,
        }, CancellationToken.None);
        await ChangedAsync();
    }

    /// <summary>
    /// A wrong download is not wanted again: one the user added leaves the wishlist, one of a source's is
    /// excluded, so the source's next read does not bring it back.
    /// </summary>
    internal async Task GiveUpAsync(StoredWishlistItem wrong, CancellationToken ct)
    {
        if (wrong.ParentId == null) { await DeleteItemAsync(wrong.Id, ct); return; }
        await Store.UpdateItemAsync(wrong.Id, row => Undownloaded(row) with { Excluded = true, JobId = null, SubmissionId = null }, ct);
        if (wrong.JobId is Guid shown) shownRuns.TryRemove(shown, out _);
        await ChangedAsync();
    }

    private static StoredWishlistItem Undownloaded(StoredWishlistItem row)
        => row with { State = nameof(WishlistItemState.Waiting), HasNews = false, FoundAt = null };

    /// <summary>What an item asks for itself, without what its wishlist and its source add to it.</summary>
    /// <returns>Null for what a source lists besides songs and albums, such as a link to one file: only its job can say that.</returns>
    internal static JobRerunDraftDto? DraftOf(StoredWishlistItem item)
    {
        var request = ReadRequest(item);
        if (item.ParentId != null && request.Job is ExtractJobDraftDto) return null;
        return new(request.Job with { DownloadSettings = null }, [.. request.ProfileNames ?? []], request.Job.DownloadSettings);
    }

    private static WishlistItemRequestDto ItemRequest(JobRerunDraftDto edited)
        => new(edited.Job with { DownloadSettings = DownloadSettingsPatchDtoMapper.Combine(edited.DownloadSettings, edited.Job.DownloadSettings) },
            edited.ProfileNames);

    /// <summary>What an edited song or album of a source asks for with all that is added to it, to run it without the source's list.</summary>
    /// <returns>Null when it was not edited: its last job says it all.</returns>
    internal async Task<JobRerunDraftDto?> DraftAloneAsync(StoredWishlistItem member, CancellationToken ct)
    {
        // The read that did not start it may have dropped it.
        member = await Store.ReadItemAsync(member.Id, ct) ?? member;
        if (member.EditJson == null || await Store.ReadWishlistAsync(member.WishlistId, ct) is not { } wishlist) return null;
        var own = ReadRequest(member);
        var options = Over(Over(await OptionsAroundAsync(wishlist, member, ct), ReadSaid(member)), own);
        return new(own.Job with { DownloadSettings = null }, options.ProfileNames!,
            DownloadSettingsPatchDtoMapper.Combine(options.DownloadSettings, RunSettings()));
    }

    /// <summary>A source's song or album follows a search made for it alone.</summary>
    internal async Task FollowAsync(Guid itemId, JobSummaryDto job)
    {
        // The job runs, whatever becomes of the request that started it.
        var ct = CancellationToken.None;
        if (await Store.ReadItemAsync(itemId, ct) is not { ParentId: Guid sourceId } || !checks.Reserve(itemId, job.JobId)) return;
        checks.Begin(job.JobId, new(itemId, false, false, Stopwatch.GetTimestamp(), sourceId));
        await ShowRunAsync(itemId, job);
        // It may have ended before it was known as this item's run.
        await FinishIfEndedAsync(job.JobId);
        await ChangedAsync();
    }

    // A download shows its latest run, in place of the one before.
    private async Task ShowRunAsync(Guid itemId, JobSummaryDto job)
    {
        StoredWishlistItem? before = null;
        // Its run is a download now, not results to choose from.
        await Store.UpdateItemAsync(itemId, row => (before = row) with { JobId = job.JobId, SubmissionId = job.Display.SubmissionId, ResultCount = 0 },
            CancellationToken.None);
        if (before?.JobId is Guid shown) shownRuns.TryRemove(shown, out _);
        shownRuns[job.JobId] = itemId;
        await DeleteRunAsync(before?.SubmissionId);
    }

    // A job may end before it is known as an item's run: its end is then handed over here.
    private async Task FinishIfEndedAsync(Guid jobId)
    {
        if (await SummaryAsync(jobId, CancellationToken.None) is { Lifecycle.LifecycleState: JobLifecycleState.Terminal } current) finished.Writer.TryWrite(current);
    }

    // ── Running ───────────────────────────────────────────────────────────────

    /// <param name="members">For a source, which members to search for once it is read.</param>
    private async Task StartOrLeaveWaitingAsync(StoredWishlist wishlist, StoredWishlistItem item, Wanted members, CancellationToken ct)
    {
        try { await StartAsync(wishlist, item, scheduled: false, ct, members: members); }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            // The item is saved; a later check picks it up.
            logger.LogDebug(exception, "Wishlist item {ItemId} was not checked when it changed", item.Id);
            await ChangedAsync();
        }
    }

    /// <param name="members">For a source, which members to search for once it is read.</param>
    /// <param name="again">Its download was wrong: it is fetched whatever is there already.</param>
    /// <param name="reserved">The caller reserved the item for this check. The read of its source does that for one of a source's.</param>
    private async Task<JobSummaryDto?> StartAsync(StoredWishlist wishlist, StoredWishlistItem item, bool scheduled,
        CancellationToken ct, bool again = false, Wanted members = default, bool reserved = false)
    {
        if (item.IsSource) return await ReadSourceAsync(wishlist, item, scheduled, members, ct);
        // One of a source's runs as its source's job: the source is read, and the job is its list with
        // this member alone. So it is searched for and saved as the source's settings and what the source
        // says of it have it. What the read finds new is searched for as an added item is.
        if (item.ParentId is Guid sourceId)
            return await Store.ReadItemAsync(sourceId, ct) is not { } source ? null
                : await ReadSourceAsync(wishlist, source, scheduled, new(New: wishlist.SearchOnAdd, Member: item.Id, Again: again), ct);
        // One check per item at a time; reserving the item also orders concurrent requests.
        if (!reserved && !checks.Reserve(item.Id)) return null;
        JobSummaryDto job;
        bool searchOnly = SearchesOnly(wishlist);
        try
        {
            var request = ReadRequest(item);
            var options = ReadOptions(wishlist);
            job = await submissions.SubmitJobAsync(searchOnly ? AsSearch(request.Job) : request.Job,
                new SubmissionOptionsDto(
                    ProfileNames: Profiles(options, request),
                    DownloadSettings: searchOnly ? options.DownloadSettings
                        : DownloadSettingsPatchDtoMapper.Combine(options.DownloadSettings, RunSettings(again))),
                ct, prepare: run =>
                {
                    run.UseWishlistSearch = scheduled;
                    // A search's results are opened from the wishlist item, not from Searches.
                    run.Unlisted = searchOnly;
                });
        }
        catch
        {
            checks.Release(item.Id);
            throw;
        }
        var started = Stopwatch.GetTimestamp();
        checks.Name(item.Id, job.JobId);
        try
        {
            // A search's results stay until newer ones replace them.
            if (!searchOnly) await ShowRunAsync(item.Id, job);
        }
        finally
        {
            // Known as a run only once the item names it, so its end is recorded against that row.
            // Whatever happened to the row, the job runs, and its end must release the item.
            checks.Begin(job.JobId, new(item.Id, searchOnly, scheduled, started));
        }
        await FinishIfEndedAsync(job.JobId);
        await ChangedAsync();
        return job;
    }

    // ── Sources ───────────────────────────────────────────────────────────────

    /// <summary>
    /// Reads a source and brings its members up to what it lists now: new ones are added, and ones it no
    /// longer lists go unless they were downloaded or excluded. The members <paramref name="wanted"/>
    /// names are then searched for, as one job of the source's list.
    /// </summary>
    /// <returns>
    /// The job that searches, or shows why the source could not be read; of one member asked for, its own job
    /// in that. Null when there is nothing to search for, or the read did not start that member.
    /// </returns>
    private async Task<JobSummaryDto?> ReadSourceAsync(StoredWishlist wishlist, StoredWishlistItem source, bool scheduled,
        Wanted wanted, CancellationToken ct)
    {
        // One read per source at a time.
        if (!checks.Reserve(source.Id)) return null;
        var started = new List<(Guid Member, Job Job)>();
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
            var options = ReadOptions(wishlist);
            var profiles = Profiles(options, request);
            long began = Stopwatch.GetTimestamp();
            job = await submissions.SubmitSourceAsync((ExtractJobDraftDto)request.Job, new SubmissionOptionsDto(
                ProfileNames: profiles,
                DownloadSettings: DownloadSettingsPatchDtoMapper.Combine(options.DownloadSettings, RunSettings())),
                submissionId, async (extract, token) =>
                {
                    // The job that could not read its source is kept, to show why.
                    if (extract.PlannedExtractionFailure != null) return failed = true;
                    var now = DateTimeOffset.UtcNow;
                    var keep = new HashSet<Guid>();
                    int listed = 0, added = 0, removed = 0;
                    // Worked out first: changing the members holds up every other write.
                    var listing = Listed(extract.Result).ToList();
                    // It may have been changed for what is new while it was read.
                    var current = await Store.ReadItemAsync(source.Id, token) ?? source;
                    newOnly = current.NewOnly;
                    await Store.ChangeMembersAsync(source.Id, members =>
                    {
                        var known = members.ToDictionary(member => member.MemberKey!, StringComparer.Ordinal);
                        var save = new List<StoredWishlistItem>();
                        foreach (var (leaf, key, said) in listing)
                        {
                            bool isNew = !known.Remove(key, out var member);
                            member ??= new StoredWishlistItem(Guid.NewGuid(), source.WishlistId, said, false, nameof(WishlistItemState.Waiting), false, now,
                                ParentId: source.Id, MemberKey: key, Excluded: ExcludesFound(current, leaf.SourceInfo));
                            var next = member with { Position = ++listed, RequestJson = said };
                            if (isNew) added++;
                            bool search = member.Id == wanted.Member || wanted.New && isNew
                                || wanted.Waiting && member.State != WishlistStore.Fulfilled;
                            if (!member.Excluded && search && !checks.Has(member.Id) && ApplyEdit(member, leaf, profiles, wanted.IsAgain(member.Id))
                                && checks.Reserve(member.Id, leaf.Id))
                            {
                                keep.Add(leaf.Id);
                                started.Add((member.Id, leaf));
                                // What a read finds new is searched for as an added item is, not as a scheduled check.
                                leaf.UseWishlistSearch = scheduled && !isNew;
                                checks.Begin(leaf.Id, new(member.Id, false, scheduled, began, source.Id));
                                if (member.SubmissionId is Guid old) replaced.Add(old);
                                if (member.JobId is Guid shown) shownRuns.TryRemove(shown, out _);
                                shownRuns[leaf.Id] = member.Id;
                                next = next with { JobId = leaf.Id, SubmissionId = submissionId, ResultCount = 0 };
                            }
                            if (next != member || isNew) save.Add(next);
                        }
                        // What the source no longer lists goes, unless it was downloaded or left out by hand.
                        Guid[] gone = known.Values.Where(member => member.State == nameof(WishlistItemState.Waiting) && !member.Excluded
                            && !checks.Has(member.Id) && !wanted.IsAgain(member.Id)).Select(member => member.Id).ToArray();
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
                checks.End(memberJob.Id);
                checks.Release(member);
            }
            throw;
        }
        finally { checks.Release(source.Id); }

        if (job != null && list is Guid searching) checks.BeginList(searching, started.Select(run => run.Job.Id));
        Guid? shownBefore = null;
        var read = DateTimeOffset.UtcNow;
        await Store.UpdateItemAsync(source.Id, row =>
        {
            shownBefore = row.SubmissionId;
            return row with { LastCheckedAt = read, JobId = failed ? job!.JobId : null, SubmissionId = failed ? submissionId : null,
                Title = title ?? row.Title,
                // Now that what it listed is left out, it is read like any other, unless it was changed meanwhile.
                NewOnly = row.NewOnly && !(newOnly && listedAll && row.RequestJson == source.RequestJson) };
        }, CancellationToken.None);
        // A member asked for that the read did not start is checked all the same: the schedule moves on.
        if (wanted.Member is Guid left && started.All(run => run.Member != left))
            await Store.UpdateItemAsync(left, row => row with { LastCheckedAt = read }, CancellationToken.None);
        foreach (Guid old in replaced.Append(shownBefore ?? Guid.Empty).Where(id => id != Guid.Empty && id != submissionId))
            await DeleteRunAsync(old);
        // The list may have ended before its read was known.
        if (job != null && list is Guid listed) await FinishIfEndedAsync(listed);
        await ChangedAsync();
        if (wanted.Member == null) return job;
        // From the job itself: one that finds nothing may be over and gone before it was looked up.
        return started.Find(run => run.Member == wanted.Member).Job is { } asked ? ServerSnapshotMapper.ToSubmittedJobSummary(asked) : null;
    }

    // Makes the job a source gave for a member what the member was changed to. False when that cannot run,
    // which must not hold up the others.
    private bool ApplyEdit(StoredWishlistItem member, Job job, string[] profiles, bool again)
    {
        try
        {
            var edit = ReadEdit(member);
            if (edit?.Job is { } changed)
            {
                var asked = JobRequestMapper.CreateJob(changed);
                if (job is SongJob song && asked is SongJob toSong) song.Query = toSong.Query;
                else if (job is AlbumJob album && asked is AlbumJob toAlbum) album.Query = toAlbum.Query;
                job.CanBeSkippedOverride = asked.CanBeSkippedOverride ?? job.CanBeSkippedOverride;
            }
            submissions.AddJobOptions(job, new SubmissionOptionsDto(
                ProfileNames: edit?.ProfileNames is { } own ? [.. profiles.Union(own, StringComparer.Ordinal)] : null,
                DownloadSettings: again ? DownloadSettingsPatchDtoMapper.Combine(edit?.DownloadSettings, RunSettings(again: true)) : edit?.DownloadSettings));
            return true;
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger.LogWarning(exception, "Wishlist item {ItemId} could not be checked", member.Id);
            return false;
        }
    }

    // The songs and albums a source's job would search for: everything but the lists that hold them.
    private static IEnumerable<Job> Leaves(Job? job) => job switch
    {
        null => [],
        ExtractJob extract => Leaves(extract.Result),
        JobList list => list.Jobs.SelectMany(Leaves),
        _ => [job],
    };

    // Each of them once, however often it is listed, with what the source says of it.
    private static IEnumerable<(Job Job, string Key, string Said)> Listed(Job? result)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (Job leaf in Leaves(result))
        {
            var command = SubmissionSpecification.CommandFrom(leaf, includeDescendants: false);
            string key = MemberKey(command);
            if (seen.Add(key)) yield return (leaf, key, JsonSerializer.Serialize(MemberRequest(command), Json));
        }
    }

    // Leaves only the jobs to keep, and the lists that still hold any. False when nothing is left.
    private static bool Prune(Job job, HashSet<Guid> keep)
    {
        if (job is ExtractJob extract) return extract.Result != null && Prune(extract.Result, keep);
        if (job is not JobList list) return keep.Contains(job.Id);
        list.RemoveJobs(list.Jobs.Where(child => !Prune(child, keep)).Select(child => child.Id).ToHashSet());
        return list.Jobs.Count > 0;
    }

    /// <summary>
    /// What tells a source's members apart from one read to the next: the identity the server's download
    /// record knows a song or album by. Which album a song is listed under may change between reads
    /// without making it another song.
    /// </summary>
    internal static string MemberKey(NormalizedJobCommand command)
    {
        static string Part(string? text) => DownloadIdentity.Part(text);
        // One without a name has no identity: it is told apart by what else says which it is.
        static string Unnamed(string kind, string? artist, params string?[] others)
            => $"{kind}\n{Part(artist)}\n" + string.Concat(others.Select(other => "\n" + Part(other)));
        return command switch
        {
            { SongQuery: { } song } => DownloadIdentity.Song(song.Artist, song.Title) ?? Unnamed("song", song.Artist, song.Uri),
            { AlbumQuery: { } album } => DownloadIdentity.Album(album.Artist, album.Album)
                ?? Unnamed("album", album.Artist, album.SearchHint, album.Uri),
            _ => $"{command.Kind}\n{Part(command.QueryText ?? command.Input ?? command.ItemName)}",
        };
    }

    // A member as the item it is shown as. It runs as its source's job, not from this.
    private static WishlistItemRequestDto MemberRequest(NormalizedJobCommand command) => new(command switch
    {
        { SongQuery: { } song } => new SongJobDraftDto(ServerSnapshotMapper.ToSongQueryDto(song), DownloadSettings: SettingsFrom(command)),
        { AlbumQuery: { } album } => new AlbumJobDraftDto(ServerSnapshotMapper.ToAlbumQueryDto(album), DownloadSettings: SettingsFrom(command)),
        _ => new ExtractJobDraftDto(command.SourceInfo?.PreviewTitle ?? command.QueryText ?? command.Input ?? command.ItemName
            ?? command.Kind.ToString()),
    });

    // The conditions a source gives one song or album, such as those of its line in a list file.
    private static DownloadSettingsPatchDto? SettingsFrom(NormalizedJobCommand command)
    {
        if (!command.HasExtractorConditions) return null;
        var given = new DownloadSettings();
        SubmissionSpecification.MaterializeCommand(command).ApplyExtractorConditions(given.Search);
        return DownloadSettingsPatchDtoMapper.FromDifference(new DownloadSettings(), given);
    }

    // What a review of the source chose, by member: wanted when any listing of it was chosen.
    private async Task<IReadOnlyDictionary<string, (NormalizedJobCommand Command, bool Wanted)>> ReadReviewAsync(
        SaveWishlistItemRequestDto save, CancellationToken ct)
    {
        var reviewed = new Dictionary<string, (NormalizedJobCommand, bool)>(StringComparer.Ordinal);
        if (save?.Review is not { } review) return reviewed;
        if (save.Item?.Job is not ExtractJobDraftDto) throw new ArgumentException("Only a playlist, file or artist is reviewed.");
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
    /// <param name="itemId">Null for an item still to be added, which lists nothing yet.</param>
    /// <param name="newOnly">As saving the item with it would have it. Null as the item's next read would.</param>
    public async Task<IReadOnlyList<string>?> ListExcludedPreviewRowsAsync(Guid? itemId, Guid previewId, long revision, bool? newOnly, CancellationToken ct)
    {
        var item = itemId is Guid known ? await Store.ReadItemAsync(known, ct) : null;
        if (itemId != null && item == null
            || await previews.ReadChoiceAsync(previewId, revision, null, null, ct) is not { } choice) return null;
        var members = item == null ? [] : (await Store.ReadMembersAsync(item.Id, ct)).Where(member => !BecomesNewOnly(item, newOnly) || !IsFoundAnew(member))
            .ToDictionary(member => member.MemberKey!, member => member.Excluded, StringComparer.Ordinal);
        bool nextNewOnly = newOnly ?? item?.NewOnly ?? false;
        DateOnly? newSince = newOnly == false ? null : item?.NewSince;
        return choice.Where(node => members.GetValueOrDefault(MemberKey(node.Command), ExcludesFound(nextNewOnly, newSince, node.Command.SourceInfo)))
            .Select(node => node.Ref).ToArray();
    }

    // The source's next read then finds these anew, and excludes them as it does the rest.
    private async Task ForgetListedAsync(StoredWishlist wishlist, StoredWishlistItem source, CancellationToken ct)
    {
        List<StoredWishlistItem> forgotten = [];
        await Store.ChangeMembersAsync(source.Id, members =>
        {
            forgotten = members.Where(IsFoundAnew).ToList();
            return ([], forgotten.ConvertAll(member => member.Id));
        }, ct);
        foreach (var member in forgotten) await ReleaseAsync(wishlist, member);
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
            void Choose(StoredWishlistItem member, bool wanted)
            {
                if (member.Excluded == !wanted) return;
                if (!wanted && checks.JobOf(member.Id) is Guid job) cancel.Add(job);
                save.Add(member with { Excluded = !wanted });
            }
            foreach (var (key, (command, wanted)) in reviewed)
            {
                if (known.TryGetValue(key, out var member)) Choose(member, wanted);
                // One not read yet is listed by the source's read, unless that would not have it as it was chosen.
                else if (!wanted || ExcludesFound(source, command.SourceInfo))
                    save.Add(new StoredWishlistItem(Guid.NewGuid(), source.WishlistId,
                        JsonSerializer.Serialize(MemberRequest(command), Json), false, nameof(WishlistItemState.Waiting), false, now,
                        ParentId: source.Id, MemberKey: key, Excluded: !wanted, Position: int.MaxValue));
            }
            return (save, []);
        }, ct);
        foreach (Guid job in cancel) supervisor.CancelJob(job);
    }

    // The server's record says what a wishlist downloaded. Its runs keep no index, and do not go by
    // the one another request left in the same folder.
    private static DownloadSettingsPatchDto RunSettings(bool again = false)
        => new(Output: new OutputSettingsPatchDto(IndexFilePath: "", WriteIndex: false),
            Skip: again ? new SkipSettingsPatchDto(SkipExisting: false) : null);

    private static JobDraftDto AsSearch(JobDraftDto job) => job switch
    {
        SongJobDraftDto song => new TrackSearchJobDraftDto(song.SongQuery, DownloadSettings: song.DownloadSettings),
        AlbumJobDraftDto album => new AlbumSearchJobDraftDto(album.AlbumQuery, album.DownloadSettings),
        _ => throw new ArgumentException("Only a song or an album can be searched for without downloading."),
    };

    private void OnJobUpserted(JobSummaryDto job)
    {
        if (job.Lifecycle.LifecycleState != JobLifecycleState.Terminal) return;
        if (checks.EndsWith(job.JobId)
            || job.Relationships.SourceJobId is Guid source && shownRuns.ContainsKey(source) && Succeeded(job))
            finished.Writer.TryWrite(job);
    }

    private static bool Succeeded(JobSummaryDto job)
        => job.Lifecycle.TerminalOutcome is JobTerminalOutcome.Succeeded or JobTerminalOutcome.PartialSuccess;

    private async Task FinishAsync(JobSummaryDto job, CancellationToken ct)
    {
        var store = Store;
        var now = DateTimeOffset.UtcNow;
        if (checks.EndList(job.JobId) is { } unfinished)
        {
            // The read's job is over, so are the checks it never got to: cancelled, or failed as a whole.
            foreach (var left in unfinished)
                await store.UpdateItemAsync(left.ItemId, row => row with { LastCheckedAt = now }, ct);
            await ChangedAsync();
            return;
        }
        if (checks.End(job.JobId) is not { } run)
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

        try { await RecordAsync(store, run, job, now, ct); }
        // The check is over, whether or not its outcome could be recorded.
        finally { checks.Release(run.ItemId); }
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
            var view = await searchViews.CreateCompleteAsync(jobId, ct);
            viewId = view?.ViewId;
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
        if (checks.JobOf(item.Id) is Guid job) supervisor.CancelJob(job);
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
            await Task.WhenAll(FinishRunsAsync(ct), ScheduleAsync(ct), exports.RunAsync(store, AnnounceAsync, ct));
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
            exports.RetryFailed();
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
        var due = await Store.ReadDueItemsAsync(DateTimeOffset.UtcNow - SourceInterval, checks.Count + 1, ct);
        var next = due.FirstOrDefault(item => !checks.Has(item.Id));
        // By turns, however much else is waiting: it must not push the wishlists back by days.
        if ((othersTurn || next == null) && await others.NextAsync(ct) is { } start)
        {
            othersTurn = false;
            start();
            return;
        }
        othersTurn = true;
        if (next == null || await Store.ReadWishlistAsync(next.WishlistId, ct) is not { } wishlist)
        {
            logger.LogDebug("No wishlist item is due a check");
            return;
        }
        try { await StartAsync(wishlist, next, scheduled: true, ct, members: new(New: wishlist.SearchOnAdd)); }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            // An item that cannot run must not hold up the others.
            await Store.UpdateItemAsync(next.Id, row => row with { LastCheckedAt = DateTimeOffset.UtcNow }, ct);
            logger.LogWarning(exception, "Wishlist item {ItemId} could not be checked", next.Id);
        }
    }

    private Task ChangedAsync()
    {
        exports.Request();
        return AnnounceAsync();
    }

    private async Task AnnounceAsync()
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
        DownloadSettingsPatchDtoMapper.ToCore(settings.DownloadSettings).Validate<DownloadSettings>();
        return settings with { Name = name, ExportPath = string.IsNullOrWhiteSpace(settings.ExportPath) ? null : settings.ExportPath.Trim() };
    }

    /// <param name="current">The item that is changed to the request, or null for a new one.</param>
    private async Task<WishlistItemRequestDto> ValidateAsync(StoredWishlist wishlist, StoredWishlistItem? current, WishlistItemRequestDto request, CancellationToken ct)
    {
        if (request?.Job is not (SongJobDraftDto or AlbumJobDraftDto or ExtractJobDraftDto))
            throw new ArgumentException("A wishlist item is a song, an album, or a source such as a playlist link or a list file.");
        if (current is { ParentId: null } && current.IsSource != request.Job is ExtractJobDraftDto)
            throw new ArgumentException("An item stays what it is: a song or album, or a playlist, file or artist. Remove it and add the other.");
        if (current is { ParentId: not null }) request = request with { Job = Completed(request.Job, ReadSaid(current).Job) };
        if (request.Job is ExtractJobDraftDto source)
        {
            if (SearchesOnly(wishlist))
                throw new ArgumentException("A search-only wishlist takes songs and albums only.");
            await exports.CheckSourceAsync(Store, source, ct);
            // An upload is kept as its text: the item reads it again on every check.
            if (source.ArtifactId is { } artifactId)
            {
                var upload = await inputArtifacts.ResolveAsync(artifactId, ct)
                    ?? throw new ArgumentException("The uploaded file is no longer available. Upload it again.");
                request = request with { Job = source with
                {
                    ArtifactId = null, Input = upload.InputName, InputText = await File.ReadAllTextAsync(upload.Path, ct),
                    InputType = source.InputType ?? JobRequestMapper.UploadedInputType(upload.InputName),
                } };
            }
        }
        var options = await OptionsAroundAsync(wishlist, current, ct);
        // The same resolution a run performs, so an item that cannot run is refused here.
        submissions.ResolveEffectiveSettings(new JobRequestDto(SearchesOnly(wishlist) ? AsSearch(request.Job)
            // The kept text of an upload has no part in the settings.
            : request.Job is ExtractJobDraftDto { InputText: not null } text ? text with { InputText = null } : request.Job,
            new SubmissionOptionsDto(ProfileNames: Profiles(options, request),
                DownloadSettings: options.DownloadSettings)));
        return request;
    }

    private static StoredWishlist ToStored(Guid id, DateTimeOffset created, WishlistSettingsDto settings)
        => new(id, settings.Name, settings.OnFound.ToString(), settings.Automatic,
            JsonSerializer.Serialize(new SubmissionOptionsDto(ProfileNames: settings.ProfileNames,
                DownloadSettings: settings.DownloadSettings), Json), created, SearchOnAdd: settings.SearchOnAdd,
            ExportPath: settings.ExportPath);

    private static SubmissionOptionsDto ReadOptions(StoredWishlist wishlist)
        => JsonSerializer.Deserialize<SubmissionOptionsDto>(wishlist.OptionsJson, Json)!;

    // What an item is asked for under its own: its wishlist's options, and those of the source it is of.
    private async Task<SubmissionOptionsDto> OptionsAroundAsync(StoredWishlist wishlist, StoredWishlistItem? item, CancellationToken ct)
        => item?.ParentId is Guid id && await Store.ReadItemAsync(id, ct) is { } source
            ? Over(ReadOptions(wishlist), ReadRequest(source)) : ReadOptions(wishlist);

    private static SubmissionOptionsDto Over(SubmissionOptionsDto options, WishlistItemRequestDto request)
        => new(ProfileNames: Profiles(options, request),
            DownloadSettings: DownloadSettingsPatchDtoMapper.Combine(options.DownloadSettings, request.Job.DownloadSettings));

    private static string[] Profiles(SubmissionOptionsDto options, WishlistItemRequestDto request)
        => [.. (options.ProfileNames ?? []).Union(request.ProfileNames ?? [], StringComparer.Ordinal)];

    /// <summary>What an item asks for itself. One of a source's asks for what the source says of it, as far as that was not changed.</summary>
    internal static WishlistItemRequestDto ReadRequest(StoredWishlistItem item) => ReadRequest(item, ReadSaid(item));

    private static WishlistItemRequestDto ReadRequest(StoredWishlistItem item, WishlistItemRequestDto said)
    {
        if (item.ParentId == null) return said;
        var edit = ReadEdit(item);
        return new((edit?.Job ?? said.Job) with { DownloadSettings = edit?.DownloadSettings }, edit?.ProfileNames);
    }

    private static WishlistItemRequestDto ReadSaid(StoredWishlistItem item) => JsonSerializer.Deserialize<WishlistItemRequestDto>(item.RequestJson, Json)!;

    private static MemberEdit? ReadEdit(StoredWishlistItem item) => item.EditJson == null ? null : JsonSerializer.Deserialize<MemberEdit>(item.EditJson, Json);

    private WishlistDto ToDto(StoredWishlist wishlist)
    {
        var options = ReadOptions(wishlist);
        return new(wishlist.Id, new WishlistSettingsDto(wishlist.Name, Enum.Parse<WishlistFoundAction>(wishlist.OnFound),
            wishlist.Automatic, wishlist.SearchOnAdd, options.ProfileNames, options.DownloadSettings, wishlist.ExportPath), wishlist.CreatedAt,
            wishlist.ItemCount, wishlist.WaitingCount, wishlist.NewCount, wishlist.Notes,
            exports.ErrorOf(wishlist.Id));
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
            var said = ReadSaid(item);
            // A source is fulfilled while everything it lists is downloaded or excluded. It is read again all the same.
            if (members is { Waiting: 0 }) itemState = WishlistItemState.Fulfilled;
            return new WishlistItemDto(item.Id, item.WishlistId, ReadRequest(item, said), itemState, item.HasNews || members is { News: > 0 },
                checks.Has(item.Id), item.AddedAt, item.LastCheckedAt, item.FoundAt, job,
                item.ParentId, item.Excluded, members?.Wanted ?? 0, members?.Waiting ?? 0, members?.Excluded ?? 0, item.Title, item.NewSince,
                item.IsSource ? checks.CountOf(item.Id) : 0,
                item.ParentId == null ? null : said.Job.DownloadSettings, item.EditJson != null);
        }).ToArray();
    }
}
