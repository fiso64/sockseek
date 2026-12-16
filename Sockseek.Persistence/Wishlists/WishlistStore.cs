using System.Data.Common;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Sockseek.Persistence.Sqlite;
using Sockseek.Persistence.Write;

namespace Sockseek.Persistence.Wishlists;

/// <param name="OptionsJson">The submission options every item of the wishlist starts from.</param>
public sealed record StoredWishlist(
    Guid Id, string Name, string OnFound, bool Automatic, string OptionsJson, DateTimeOffset CreatedAt,
    int ItemCount = 0, int WaitingCount = 0, int NewCount = 0, bool SearchOnAdd = true);

/// <param name="RequestJson">The item's job draft and its own profiles.</param>
/// <param name="HasNews">Found or downloaded since the item was last opened.</param>
/// <param name="MemberCount">For a source, the songs and albums its last read listed. Zero until one has finished.</param>
/// <param name="MissingCount">How many of those were not downloaded.</param>
/// <param name="NewsSeen">The wishlist was opened since: the news no longer counts towards its badge.</param>
/// <param name="JobId">The root job of the run the item shows: its download, or the search entry holding its results.</param>
/// <param name="ResultJobId">For a source, the job list its last read produced.</param>
public sealed record StoredWishlistItem(
    Guid Id, Guid WishlistId, string RequestJson, bool IsSource, string State, bool HasNews,
    DateTimeOffset AddedAt, DateTimeOffset? LastCheckedAt = null, DateTimeOffset? FoundAt = null,
    Guid? JobId = null, Guid? SubmissionId = null, Guid? ResultJobId = null, int ResultCount = 0, bool NewsSeen = false, int MemberCount = 0, int MissingCount = 0);

/// <summary>
/// Wishlists and their items. Every item change is one read-modify-write on the
/// single writer, so concurrent changes never interleave.
/// </summary>
public sealed class WishlistStore(IDbContextFactory<SockseekDbContext> readers, PersistenceInbox writes)
{
    public const string Fulfilled = "Fulfilled";

    private const string WishlistColumns = """
        w.id, w.name, w.on_found, w.automatic, w.options_json, w.created_at_utc,
        (SELECT coalesce(sum(max(i.member_count, 1)), 0) FROM wishlist_items i WHERE i.wishlist_id = w.id),
        (SELECT coalesce(sum(CASE WHEN i.member_count > 0 THEN i.missing_count ELSE i.state = 'Waiting' END), 0)
            FROM wishlist_items i WHERE i.wishlist_id = w.id),
        (SELECT count(*) FROM wishlist_items i WHERE i.wishlist_id = w.id AND i.has_news <> 0 AND i.news_seen = 0),
        w.search_on_add
        """;
    private const string ItemColumns = """
        id, wishlist_id, request_json, is_source, state, has_news, added_at_utc, last_checked_at_utc,
        found_at_utc, job_id, submission_id, result_job_id, result_count, news_seen, member_count, missing_count
        """;

    public Task<List<StoredWishlist>> ReadWishlistsAsync(CancellationToken ct = default)
        => ReadAsync($"SELECT {WishlistColumns} FROM wishlists w ORDER BY w.created_at_utc, w.id", [], ReadWishlist, ct);

    public async Task<StoredWishlist?> ReadWishlistAsync(Guid id, CancellationToken ct = default)
        => (await ReadAsync($"SELECT {WishlistColumns} FROM wishlists w WHERE w.id = $id",
            [P("$id", id)], ReadWishlist, ct).ConfigureAwait(false)).SingleOrDefault();

    /// <summary>Items found or downloaded that no opened wishlist has shown yet.</summary>
    public async Task<int> CountNewsAsync(CancellationToken ct = default)
        => (await ReadAsync("SELECT count(*) FROM wishlist_items WHERE has_news <> 0 AND news_seen = 0", [],
            row => row.GetInt32(0), ct).ConfigureAwait(false)).Single();

    public Task<List<StoredWishlistItem>> ReadItemsAsync(Guid wishlistId, CancellationToken ct = default)
        => ReadAsync($"SELECT {ItemColumns} FROM wishlist_items WHERE wishlist_id = $id ORDER BY added_at_utc DESC, id",
            [P("$id", wishlistId)], ReadItem, ct);

    public async Task<StoredWishlistItem?> ReadItemAsync(Guid id, CancellationToken ct = default)
        => (await ReadAsync($"SELECT {ItemColumns} FROM wishlist_items WHERE id = $id", [P("$id", id)], ReadItem, ct)
            .ConfigureAwait(false)).SingleOrDefault();

    /// <summary>The item whose shown run belongs to a submission.</summary>
    public async Task<StoredWishlistItem?> FindItemBySubmissionAsync(Guid submissionId, CancellationToken ct = default)
        => (await ReadAsync($"SELECT {ItemColumns} FROM wishlist_items WHERE submission_id = $id LIMIT 1",
            [P("$id", submissionId)], ReadItem, ct).ConfigureAwait(false)).SingleOrDefault();

    /// <summary>The item that shows this job as its run.</summary>
    public async Task<StoredWishlistItem?> FindItemByJobAsync(Guid jobId, CancellationToken ct = default)
        => (await ReadAsync($"SELECT {ItemColumns} FROM wishlist_items WHERE job_id = $id LIMIT 1",
            [P("$id", jobId)], ReadItem, ct).ConfigureAwait(false)).SingleOrDefault();

    /// <summary>Every item that shows a run, to recognise that run's jobs.</summary>
    public Task<List<StoredWishlistItem>> ReadItemsWithRunsAsync(CancellationToken ct = default)
        => ReadAsync($"SELECT {ItemColumns} FROM wishlist_items WHERE job_id IS NOT NULL", [], ReadItem, ct);

    /// <summary>
    /// Items of automatic wishlists that are due a check, longest unchecked first:
    /// queries not yet fulfilled, and sources last read before <paramref name="sourcesReadBefore"/>.
    /// </summary>
    public Task<List<StoredWishlistItem>> ReadDueItemsAsync(DateTimeOffset sourcesReadBefore, int limit, CancellationToken ct = default)
        => ReadAsync($"""
            SELECT {string.Join(", ", ItemColumns.Split(',').Select(column => "i." + column.Trim()))}
            FROM wishlist_items i JOIN wishlists w ON w.id = i.wishlist_id
            WHERE w.automatic <> 0 AND (
                (i.is_source = 0 AND i.state <> 'Fulfilled')
                OR (i.is_source <> 0 AND coalesce(i.last_checked_at_utc, 0) < $before))
            ORDER BY coalesce(i.last_checked_at_utc, 0), i.added_at_utc
            LIMIT $limit
            """, [P("$before", sourcesReadBefore.ToUnixTimeMilliseconds()), P("$limit", limit)], ReadItem, ct);

    public Task AddWishlistAsync(StoredWishlist wishlist, CancellationToken ct = default)
        => WriteAsync("""
            INSERT INTO wishlists(id, name, on_found, automatic, search_on_add, options_json, created_at_utc)
            VALUES ($id, $name, $found, $automatic, $searchOnAdd, $options, $created)
            """, [.. Settings(wishlist), P("$created", wishlist.CreatedAt.ToUnixTimeMilliseconds())], ct);

    // A wishlist that downloads holds no results to choose from: its found items wait again.
    // One that only searches has found every item still holding results.
    private const string SettleItemStates = """
        UPDATE wishlist_items SET state = 'Waiting'
        WHERE wishlist_id = $id AND state = 'Found'
            AND (SELECT on_found FROM wishlists WHERE id = $id) <> 'SearchOnly';
        UPDATE wishlist_items SET state = 'Found'
        WHERE wishlist_id = $id AND state = 'Waiting' AND result_count > 0 AND job_id IS NOT NULL
            AND (SELECT on_found FROM wishlists WHERE id = $id) = 'SearchOnly';
        """;

    /// <summary>Saves a wishlist's settings and settles its items' states for them; false when it is gone.</summary>
    public async Task<bool> UpdateWishlistAsync(StoredWishlist wishlist, CancellationToken ct = default)
    {
        bool saved = await WriteAsync("""
            UPDATE wishlists SET name = $name, on_found = $found, automatic = $automatic,
                search_on_add = $searchOnAdd, options_json = $options WHERE id = $id
            """, Settings(wishlist), ct).ConfigureAwait(false);
        if (saved) await SettleItemStatesAsync(wishlist.Id, ct).ConfigureAwait(false);
        return saved;
    }

    /// <summary>Settles item states for what the wishlist does with a find, after items or its settings changed.</summary>
    public Task SettleItemStatesAsync(Guid wishlistId, CancellationToken ct = default)
        => WriteAsync(SettleItemStates, [P("$id", wishlistId)], ct);

    private static object[] Settings(StoredWishlist wishlist)
        => [P("$id", wishlist.Id), P("$name", wishlist.Name), P("$found", wishlist.OnFound), P("$automatic", wishlist.Automatic),
            P("$searchOnAdd", wishlist.SearchOnAdd), P("$options", wishlist.OptionsJson)];

    public Task<bool> DeleteWishlistAsync(Guid id, CancellationToken ct = default)
        => WriteAsync("DELETE FROM wishlists WHERE id = $id", [P("$id", id)], ct);

    public Task AddItemAsync(StoredWishlistItem item, CancellationToken ct = default)
        => writes.ExecuteAsync(async (db, token) =>
        {
            await SaveItemAsync(db, item, token).ConfigureAwait(false);
            return true;
        }, ct);

    public Task<bool> DeleteItemAsync(Guid id, CancellationToken ct = default)
        => WriteAsync("DELETE FROM wishlist_items WHERE id = $id", [P("$id", id)], ct);

    public Task<bool> MarkSeenAsync(Guid wishlistId, CancellationToken ct = default)
        => WriteAsync("UPDATE wishlist_items SET news_seen = 1 WHERE wishlist_id = $id AND has_news <> 0 AND news_seen = 0",
            [P("$id", wishlistId)], ct);

    /// <summary>Applies one change to an item as it is now; null when the item is gone.</summary>
    public Task<StoredWishlistItem?> UpdateItemAsync(Guid id, Func<StoredWishlistItem, StoredWishlistItem> change,
        CancellationToken ct = default)
        => writes.ExecuteAsync(async (db, token) =>
        {
            var current = (await SqliteReadQuery.ReadAsync(db, $"SELECT {ItemColumns} FROM wishlist_items WHERE id = $id",
                [P("$id", id)], ReadItem, token).ConfigureAwait(false)).SingleOrDefault();
            if (current == null) return null;
            var next = change(current);
            if (next != current) await SaveItemAsync(db, next, token).ConfigureAwait(false);
            return next;
        }, ct);

    private static Task SaveItemAsync(SockseekDbContext db, StoredWishlistItem item, CancellationToken ct)
        => db.Database.ExecuteSqlRawAsync("""
            INSERT INTO wishlist_items(id, wishlist_id, request_json, is_source, state, has_news, added_at_utc,
                last_checked_at_utc, found_at_utc, job_id, submission_id, result_job_id, result_count, news_seen,
                member_count, missing_count)
            VALUES ($id, $wishlist, $request, $source, $state, $news, $added, $checked, $found, $job, $submission, $result, $count, $seen,
                $members, $missing)
            ON CONFLICT(id) DO UPDATE SET wishlist_id = excluded.wishlist_id, request_json = excluded.request_json,
                is_source = excluded.is_source, state = excluded.state, has_news = excluded.has_news,
                last_checked_at_utc = excluded.last_checked_at_utc, found_at_utc = excluded.found_at_utc,
                job_id = excluded.job_id, submission_id = excluded.submission_id,
                result_job_id = excluded.result_job_id, result_count = excluded.result_count, news_seen = excluded.news_seen,
                member_count = excluded.member_count, missing_count = excluded.missing_count
            """, [P("$id", item.Id), P("$wishlist", item.WishlistId), P("$request", item.RequestJson),
                P("$source", item.IsSource), P("$state", item.State), P("$news", item.HasNews),
                P("$added", item.AddedAt.ToUnixTimeMilliseconds()), P("$checked", item.LastCheckedAt?.ToUnixTimeMilliseconds()),
                P("$found", item.FoundAt?.ToUnixTimeMilliseconds()), P("$job", item.JobId), P("$submission", item.SubmissionId),
                P("$result", item.ResultJobId), P("$count", item.ResultCount), P("$seen", item.NewsSeen),
                P("$members", item.MemberCount), P("$missing", item.MissingCount)], ct);

    private async Task<List<T>> ReadAsync<T>(string sql, object[] parameters, Func<DbDataReader, T> read, CancellationToken ct)
    {
        await using var db = await readers.CreateDbContextAsync(ct).ConfigureAwait(false);
        return await SqliteReadQuery.ReadAsync(db, sql, parameters, read, ct).ConfigureAwait(false);
    }

    private Task<bool> WriteAsync(string sql, object[] parameters, CancellationToken ct)
        => writes.ExecuteAsync(async (db, token) =>
            await db.Database.ExecuteSqlRawAsync(sql, parameters, token).ConfigureAwait(false) != 0, ct);

    private static SqliteParameter P(string name, object? value)
        => new(name, value switch
        {
            null => DBNull.Value,
            Guid id => id.ToString("D"),
            bool flag => flag ? 1L : 0L,
            _ => value,
        });

    private static StoredWishlist ReadWishlist(DbDataReader row)
        => new(Guid.Parse(row.GetString(0)), row.GetString(1), row.GetString(2), row.GetInt64(3) != 0, row.GetString(4),
            DateTimeOffset.FromUnixTimeMilliseconds(row.GetInt64(5)), row.GetInt32(6), row.GetInt32(7), row.GetInt32(8), row.GetInt64(9) != 0);

    private static StoredWishlistItem ReadItem(DbDataReader row)
        => new(Guid.Parse(row.GetString(0)), Guid.Parse(row.GetString(1)), row.GetString(2), row.GetInt64(3) != 0,
            row.GetString(4), row.GetInt64(5) != 0, DateTimeOffset.FromUnixTimeMilliseconds(row.GetInt64(6)),
            Time(row, 7), Time(row, 8), Id(row, 9), Id(row, 10), Id(row, 11), row.GetInt32(12), row.GetInt64(13) != 0,
            row.GetInt32(14), row.GetInt32(15));

    private static DateTimeOffset? Time(DbDataReader row, int ordinal)
        => row.IsDBNull(ordinal) ? null : DateTimeOffset.FromUnixTimeMilliseconds(row.GetInt64(ordinal));

    private static Guid? Id(DbDataReader row, int ordinal)
        => row.IsDBNull(ordinal) ? null : Guid.Parse(row.GetString(ordinal));
}
