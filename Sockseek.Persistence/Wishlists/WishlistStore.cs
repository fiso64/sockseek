using System.Data.Common;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Sockseek.Persistence.Sqlite;
using Sockseek.Persistence.Write;

namespace Sockseek.Persistence.Wishlists;

/// <param name="OptionsJson">The submission options every item of the wishlist starts from.</param>
public sealed record StoredWishlist(
    Guid Id, string Name, string OnFound, bool Automatic, string OptionsJson, DateTimeOffset CreatedAt,
    int ItemCount = 0, int WaitingCount = 0, int NewCount = 0, bool SearchOnAdd = true, string Notes = "", string? ExportPath = null);

/// <param name="RequestJson">The item's job draft and its own profiles. Of a member, what its source's last read says of it.</param>
/// <param name="EditJson">What the user changed of a member, over what its source says.</param>
/// <param name="HasNews">Found or downloaded since the item was last opened.</param>
/// <param name="ParentId">The source this item is a member of: one of the songs or albums its reads list.</param>
/// <param name="MemberKey">What tells a source's members apart, so a later read finds each again.</param>
/// <param name="Excluded">A member the source lists but that is not wanted.</param>
/// <param name="Position">A member's place in its source's last read.</param>
/// <param name="Title">What a source's last read named it: the playlist's or artist's name.</param>
/// <param name="NewsSeen">The wishlist was opened since: the news no longer counts towards its badge.</param>
/// <param name="NewOnly">A source added or changed for what is new: its next read excludes what it finds new.</param>
/// <param name="NewSince">The day of that. What later reads find that came out before is excluded too.</param>
/// <param name="JobId">The root job of the run the item shows: its download, or the search entry holding its results.</param>
public sealed record StoredWishlistItem(
    Guid Id, Guid WishlistId, string RequestJson, bool IsSource, string State, bool HasNews,
    DateTimeOffset AddedAt, DateTimeOffset? LastCheckedAt = null, DateTimeOffset? FoundAt = null,
    Guid? JobId = null, Guid? SubmissionId = null, int ResultCount = 0, bool NewsSeen = false,
    Guid? ParentId = null, string? MemberKey = null, bool Excluded = false, int Position = 0, string? Title = null,
    bool NewOnly = false, string? EditJson = null, DateOnly? NewSince = null);

/// <summary>A wishlist that is kept in a file, and what the file says besides its items.</summary>
public sealed record WishlistExport(Guid WishlistId, string Name, string Notes, string Path);

/// <summary>A source's members that are wanted, and how many of them wait, are excluded, or have news.</summary>
public sealed record WishlistMemberCounts(int Wanted, int Waiting, int Excluded, int News);

/// <summary>
/// Wishlists and their items. Every item change is one read-modify-write on the
/// single writer, so concurrent changes never interleave.
/// </summary>
public sealed class WishlistStore(IDbContextFactory<SockseekDbContext> readers, PersistenceInbox writes)
{
    public const string Fulfilled = "Fulfilled";

    // Items are what was added; what remains counts the songs and albums still wanted,
    // a source as its members and as one until a read has listed them.
    private const string Wanted = """
        i.excluded = 0 AND (i.is_source = 0 OR NOT EXISTS (SELECT 1 FROM wishlist_items m WHERE m.parent_id = i.id))
        """;
    private const string WishlistColumns = $"""
        w.id, w.name, w.on_found, w.automatic, w.options_json, w.created_at_utc,
        (SELECT count(*) FROM wishlist_items i WHERE i.wishlist_id = w.id AND i.parent_id IS NULL),
        (SELECT count(*) FROM wishlist_items i WHERE i.wishlist_id = w.id AND {Wanted} AND i.state = 'Waiting'),
        (SELECT count(*) FROM wishlist_items i WHERE i.wishlist_id = w.id AND i.has_news <> 0 AND i.news_seen = 0),
        w.search_on_add, w.notes, w.export_path
        """;
    private const string ItemColumns = """
        id, wishlist_id, request_json, is_source, state, has_news, added_at_utc, last_checked_at_utc,
        found_at_utc, job_id, submission_id, result_count, news_seen, parent_id, member_key, excluded, position, title, new_only, edit_json, new_since
        """;

    // The same where items are joined with something else.
    private static readonly string OfItem = string.Join(", ", ItemColumns.Split(',').Select(column => "i." + column.Trim()));

    public Task<List<StoredWishlist>> ReadWishlistsAsync(CancellationToken ct = default)
        => ReadAsync($"SELECT {WishlistColumns} FROM wishlists w ORDER BY w.created_at_utc, w.id", [], ReadWishlist, ct);

    public async Task<StoredWishlist?> ReadWishlistAsync(Guid id, CancellationToken ct = default)
        => (await ReadAsync($"SELECT {WishlistColumns} FROM wishlists w WHERE w.id = $id",
            [P("$id", id)], ReadWishlist, ct).ConfigureAwait(false)).SingleOrDefault();

    /// <summary>Items found or downloaded that no opened wishlist has shown yet.</summary>
    public async Task<int> CountNewsAsync(CancellationToken ct = default)
        => (await ReadAsync("SELECT count(*) FROM wishlist_items WHERE has_news <> 0 AND news_seen = 0", [],
            row => row.GetInt32(0), ct).ConfigureAwait(false)).Single();

    /// <summary>A wishlist's own items, newest first; a source's members are read through it.</summary>
    public Task<List<StoredWishlistItem>> ReadItemsAsync(Guid wishlistId, CancellationToken ct = default)
        => ReadAsync($"SELECT {ItemColumns} FROM wishlist_items WHERE wishlist_id = $id AND parent_id IS NULL ORDER BY added_at_utc DESC, id",
            [P("$id", wishlistId)], ReadItem, ct);

    /// <summary>A source's members in the order its reads listed them.</summary>
    public Task<List<StoredWishlistItem>> ReadMembersAsync(Guid sourceId, CancellationToken ct = default)
        => ReadAsync($"SELECT {ItemColumns} FROM wishlist_items WHERE parent_id = $id ORDER BY position, id",
            [P("$id", sourceId)], ReadItem, ct);

    /// <summary>The wishlists kept in a file, without the counts a whole read makes: it runs after every change.</summary>
    public Task<List<WishlistExport>> ReadExportsAsync(CancellationToken ct = default)
        => ReadAsync("SELECT id, name, notes, export_path FROM wishlists WHERE export_path IS NOT NULL", [],
            row => new WishlistExport(Guid.Parse(row.GetString(0)), row.GetString(1), row.GetString(2), row.GetString(3)), ct);

    /// <summary>Everything still wanted, oldest first: a source's members in its place, or the source until it was read.</summary>
    public Task<List<StoredWishlistItem>> ReadWantedAsync(Guid wishlistId, CancellationToken ct = default)
        => ReadAsync($"""
            SELECT {OfItem} FROM wishlist_items i LEFT JOIN wishlist_items s ON s.id = i.parent_id
            WHERE i.wishlist_id = $id AND {Wanted} AND i.state <> '{Fulfilled}'
            ORDER BY coalesce(s.added_at_utc, i.added_at_utc), coalesce(s.id, i.id), i.position, i.id
            """, [P("$id", wishlistId)], ReadItem, ct);

    /// <summary>Member counts of every source of a wishlist that has members.</summary>
    public async Task<Dictionary<Guid, WishlistMemberCounts>> CountMembersAsync(Guid wishlistId, CancellationToken ct = default)
        => (await ReadAsync("""
            SELECT parent_id, sum(excluded = 0), sum(excluded = 0 AND state = 'Waiting'), sum(excluded <> 0), sum(has_news <> 0)
            FROM wishlist_items WHERE wishlist_id = $id AND parent_id IS NOT NULL GROUP BY parent_id
            """, [P("$id", wishlistId)],
            row => (Id: Guid.Parse(row.GetString(0)), Counts: new WishlistMemberCounts(row.GetInt32(1), row.GetInt32(2), row.GetInt32(3), row.GetInt32(4))),
            ct).ConfigureAwait(false)).ToDictionary(row => row.Id, row => row.Counts);

    /// <summary>Whether any item still shows a run of this submission.</summary>
    public async Task<bool> ShowsSubmissionAsync(Guid submissionId, CancellationToken ct = default)
        => (await ReadAsync("SELECT 1 FROM wishlist_items WHERE submission_id = $id LIMIT 1", [P("$id", submissionId)],
            row => row.GetInt32(0), ct).ConfigureAwait(false)).Count > 0;

    public async Task<StoredWishlistItem?> ReadItemAsync(Guid id, CancellationToken ct = default)
        => (await ReadAsync($"SELECT {ItemColumns} FROM wishlist_items WHERE id = $id", [P("$id", id)], ReadItem, ct)
            .ConfigureAwait(false)).SingleOrDefault();

    /// <summary>The item whose shown run is a submission. A source's members share theirs, and are found by job.</summary>
    public async Task<StoredWishlistItem?> FindItemBySubmissionAsync(Guid submissionId, CancellationToken ct = default)
        => (await ReadAsync($"SELECT {ItemColumns} FROM wishlist_items WHERE submission_id = $id AND parent_id IS NULL LIMIT 1",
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
    /// songs and albums not yet fulfilled, a source's among them, and sources last read before
    /// <paramref name="sourcesReadBefore"/>.
    /// </summary>
    public Task<List<StoredWishlistItem>> ReadDueItemsAsync(DateTimeOffset sourcesReadBefore, int limit, CancellationToken ct = default)
        => ReadAsync($"""
            SELECT {OfItem}
            FROM wishlist_items i JOIN wishlists w ON w.id = i.wishlist_id
            WHERE w.automatic <> 0 AND (
                (i.is_source = 0 AND i.state <> 'Fulfilled' AND i.excluded = 0)
                OR (i.is_source <> 0 AND coalesce(i.last_checked_at_utc, 0) < $before))
            ORDER BY coalesce(i.last_checked_at_utc, 0), i.added_at_utc
            LIMIT $limit
            """, [P("$before", sourcesReadBefore.ToUnixTimeMilliseconds()), P("$limit", limit)], ReadItem, ct);

    public Task AddWishlistAsync(StoredWishlist wishlist, CancellationToken ct = default)
        => WriteAsync("""
            INSERT INTO wishlists(id, name, on_found, automatic, search_on_add, export_path, options_json, created_at_utc)
            VALUES ($id, $name, $found, $automatic, $searchOnAdd, $export, $options, $created)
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
                search_on_add = $searchOnAdd, export_path = $export, options_json = $options WHERE id = $id
            """, Settings(wishlist), ct).ConfigureAwait(false);
        if (saved) await SettleItemStatesAsync(wishlist.Id, ct).ConfigureAwait(false);
        return saved;
    }

    /// <summary>Saves a wishlist's notes; false when it is gone.</summary>
    public Task<bool> UpdateNotesAsync(Guid wishlistId, string notes, CancellationToken ct = default)
        => WriteAsync("UPDATE wishlists SET notes = $notes WHERE id = $id", [P("$id", wishlistId), P("$notes", notes)], ct);

    /// <summary>Settles item states for what the wishlist does with a find, after items or its settings changed.</summary>
    public Task SettleItemStatesAsync(Guid wishlistId, CancellationToken ct = default)
        => WriteAsync(SettleItemStates, [P("$id", wishlistId)], ct);

    private static object[] Settings(StoredWishlist wishlist)
        => [P("$id", wishlist.Id), P("$name", wishlist.Name), P("$found", wishlist.OnFound), P("$automatic", wishlist.Automatic),
            P("$searchOnAdd", wishlist.SearchOnAdd), P("$export", wishlist.ExportPath), P("$options", wishlist.OptionsJson)];

    public Task<bool> DeleteWishlistAsync(Guid id, CancellationToken ct = default)
        => WriteAsync("DELETE FROM wishlists WHERE id = $id", [P("$id", id)], ct);

    public Task AddItemAsync(StoredWishlistItem item, CancellationToken ct = default)
        => writes.ExecuteAsync(async (db, token) =>
        {
            await SaveItemAsync(db, item, token).ConfigureAwait(false);
            return true;
        }, ct);

    /// <summary>
    /// Changes a source's members as one change on what they are now: <paramref name="change"/> gets the
    /// members and names those to save and to delete.
    /// </summary>
    public Task ChangeMembersAsync(Guid sourceId,
        Func<List<StoredWishlistItem>, (IReadOnlyList<StoredWishlistItem> Save, IReadOnlyList<Guid> Delete)> change,
        CancellationToken ct = default)
        => writes.ExecuteAsync(async (db, token) =>
        {
            var (save, delete) = change(await SqliteReadQuery.ReadAsync(db,
                $"SELECT {ItemColumns} FROM wishlist_items WHERE parent_id = $id", [P("$id", sourceId)], ReadItem, token).ConfigureAwait(false));
            foreach (var item in save) await SaveItemAsync(db, item, token).ConfigureAwait(false);
            foreach (Guid id in delete)
                await db.Database.ExecuteSqlRawAsync("DELETE FROM wishlist_items WHERE id = $id", [P("$id", id)], token).ConfigureAwait(false);
            return true;
        }, ct);

    /// <summary>Deletes an item, and with a source its members.</summary>
    public Task<bool> DeleteItemAsync(Guid id, CancellationToken ct = default)
        => WriteAsync("DELETE FROM wishlist_items WHERE parent_id = $id; DELETE FROM wishlist_items WHERE id = $id", [P("$id", id)], ct);

    /// <summary>Moves an item, and with a source its members.</summary>
    public Task<bool> MoveItemAsync(Guid id, Guid wishlistId, CancellationToken ct = default)
        => WriteAsync("UPDATE wishlist_items SET wishlist_id = $wishlist WHERE id = $id OR parent_id = $id",
            [P("$id", id), P("$wishlist", wishlistId)], ct);

    /// <summary>The item was opened: it is no longer news.</summary>
    public Task<bool> MarkItemSeenAsync(Guid id, CancellationToken ct = default)
        => WriteAsync("UPDATE wishlist_items SET has_news = 0 WHERE id = $id AND has_news <> 0", [P("$id", id)], ct);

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
                last_checked_at_utc, found_at_utc, job_id, submission_id, result_count, news_seen,
                parent_id, member_key, excluded, position, title, new_only, edit_json, new_since)
            VALUES ($id, $wishlist, $request, $source, $state, $news, $added, $checked, $found, $job, $submission, $count, $seen,
                $parent, $key, $excluded, $position, $title, $newOnly, $edit, $newSince)
            ON CONFLICT(id) DO UPDATE SET wishlist_id = excluded.wishlist_id, request_json = excluded.request_json,
                is_source = excluded.is_source, state = excluded.state, has_news = excluded.has_news,
                last_checked_at_utc = excluded.last_checked_at_utc, found_at_utc = excluded.found_at_utc,
                job_id = excluded.job_id, submission_id = excluded.submission_id,
                result_count = excluded.result_count, news_seen = excluded.news_seen,
                parent_id = excluded.parent_id, member_key = excluded.member_key, excluded = excluded.excluded,
                position = excluded.position, title = excluded.title, new_only = excluded.new_only, edit_json = excluded.edit_json,
                new_since = excluded.new_since
            """, [P("$id", item.Id), P("$wishlist", item.WishlistId), P("$request", item.RequestJson),
                P("$source", item.IsSource), P("$state", item.State), P("$news", item.HasNews),
                P("$added", item.AddedAt.ToUnixTimeMilliseconds()), P("$checked", item.LastCheckedAt?.ToUnixTimeMilliseconds()),
                P("$found", item.FoundAt?.ToUnixTimeMilliseconds()), P("$job", item.JobId), P("$submission", item.SubmissionId),
                P("$count", item.ResultCount), P("$seen", item.NewsSeen),
                P("$parent", item.ParentId), P("$key", item.MemberKey), P("$excluded", item.Excluded), P("$position", item.Position), P("$title", item.Title),
                P("$newOnly", item.NewOnly), P("$edit", item.EditJson), P("$newSince", item.NewSince?.ToString("O"))], ct);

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
            DateTimeOffset.FromUnixTimeMilliseconds(row.GetInt64(5)), row.GetInt32(6), row.GetInt32(7), row.GetInt32(8), row.GetInt64(9) != 0,
            row.GetString(10), row.IsDBNull(11) ? null : row.GetString(11));

    private static StoredWishlistItem ReadItem(DbDataReader row)
        => new(Guid.Parse(row.GetString(0)), Guid.Parse(row.GetString(1)), row.GetString(2), row.GetInt64(3) != 0,
            row.GetString(4), row.GetInt64(5) != 0, DateTimeOffset.FromUnixTimeMilliseconds(row.GetInt64(6)),
            Time(row, 7), Time(row, 8), Id(row, 9), Id(row, 10), row.GetInt32(11), row.GetInt64(12) != 0,
            Id(row, 13), row.IsDBNull(14) ? null : row.GetString(14), row.GetInt64(15) != 0, row.GetInt32(16), row.IsDBNull(17) ? null : row.GetString(17),
            row.GetInt64(18) != 0, row.IsDBNull(19) ? null : row.GetString(19), row.IsDBNull(20) ? null : DateOnly.ParseExact(row.GetString(20), "O"));

    private static DateTimeOffset? Time(DbDataReader row, int ordinal)
        => row.IsDBNull(ordinal) ? null : DateTimeOffset.FromUnixTimeMilliseconds(row.GetInt64(ordinal));

    private static Guid? Id(DbDataReader row, int ordinal)
        => row.IsDBNull(ordinal) ? null : Guid.Parse(row.GetString(ordinal));
}
