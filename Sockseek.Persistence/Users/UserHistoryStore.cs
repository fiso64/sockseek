using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Sockseek.Persistence.Sqlite;
using Sockseek.Persistence.Write;

namespace Sockseek.Persistence.Users;

public sealed record StoredUserHistoryEntry(string Username, DateTimeOffset OpenedAt);

/// <summary>The users opened by name, newest first. Opening one again moves it to the top.</summary>
public sealed class UserHistoryStore(IDbContextFactory<SockseekDbContext> readers, PersistenceInbox writes)
{
    /// <summary>How many users the history keeps; opening another drops the oldest.</summary>
    public const int Capacity = 100;

    public async Task<IReadOnlyList<StoredUserHistoryEntry>> ReadAsync(CancellationToken ct = default)
    {
        await using var db = await readers.CreateDbContextAsync(ct).ConfigureAwait(false);
        return await SqliteReadQuery.ReadAsync(db, "SELECT username, opened_at_utc FROM user_history ORDER BY opened_at_utc DESC, username", [],
            row => new StoredUserHistoryEntry(row.GetString(0), DateTimeOffset.FromUnixTimeMilliseconds(row.GetInt64(1))), ct).ConfigureAwait(false);
    }

    public Task RecordAsync(string username, DateTimeOffset now, CancellationToken ct = default)
        => writes.ExecuteAsync(async (db, token) => await db.Database.ExecuteSqlRawAsync($"""
            INSERT INTO user_history(username, opened_at_utc) VALUES ($username, $now)
                ON CONFLICT(username) DO UPDATE SET opened_at_utc = excluded.opened_at_utc;
            DELETE FROM user_history WHERE username NOT IN
                (SELECT username FROM user_history ORDER BY opened_at_utc DESC, username LIMIT {Capacity});
            """, [new SqliteParameter("$username", username), new SqliteParameter("$now", now.ToUnixTimeMilliseconds())], token).ConfigureAwait(false), ct);

    /// <summary>False when the user was not in the history.</summary>
    public Task<bool> RemoveAsync(string username, CancellationToken ct = default)
        => writes.ExecuteAsync(async (db, token) => await db.Database.ExecuteSqlRawAsync(
            "DELETE FROM user_history WHERE username = $username", [new SqliteParameter("$username", username)], token).ConfigureAwait(false) != 0, ct);
}
