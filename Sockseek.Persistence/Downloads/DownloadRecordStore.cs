using System.Data.Common;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Sockseek.Core.Services;
using Sockseek.Persistence.Sqlite;
using Sockseek.Persistence.Write;

namespace Sockseek.Persistence.Downloads;

/// <summary>
/// The songs and albums the server has downloaded, one row for each identity. A later
/// download of the same one replaces its row. Rows outlive the jobs that wrote them.
/// </summary>
public sealed class DownloadRecordStore(IDbContextFactory<SockseekDbContext> readers, PersistenceInbox writes)
{
    // SQLite allows many more; a list's songs are still read in a handful of queries.
    private const int KeysPerQuery = 500;
    private const string Columns = "key, artist, name, uri, path, username, job_id, downloaded_at_utc";

    public async Task<IReadOnlyDictionary<string, RecordedDownload>> FindAsync(IReadOnlyCollection<string> keys, CancellationToken ct = default)
    {
        var found = new Dictionary<string, RecordedDownload>(StringComparer.Ordinal);
        if (keys.Count == 0) return found;
        await using var db = await readers.CreateDbContextAsync(ct).ConfigureAwait(false);
        foreach (var chunk in keys.Chunk(KeysPerQuery))
        {
            var parameters = chunk.Select((key, index) => (object)new SqliteParameter($"$k{index}", key)).ToArray();
            string names = string.Join(',', chunk.Select((_, index) => $"$k{index}"));
            foreach (var row in await SqliteReadQuery.ReadAsync(db,
                $"SELECT {Columns} FROM download_record WHERE key IN ({names})", parameters, Read, ct).ConfigureAwait(false))
                found[row.Key] = row;
        }
        return found;
    }

    /// <summary>Forgets a download, so the next request for it is not skipped.</summary>
    /// <returns>What was recorded. Null when nothing was.</returns>
    public Task<RecordedDownload?> RemoveAsync(string key, CancellationToken ct = default)
        => writes.ExecuteAsync(async (db, token) => (await SqliteReadQuery.ReadAsync(db,
            $"DELETE FROM download_record WHERE key = $key RETURNING {Columns}", [new SqliteParameter("$key", key)], Read, token)
            .ConfigureAwait(false)).SingleOrDefault(), ct);

    private static RecordedDownload Read(DbDataReader row)
        => new(row.GetString(0), row.GetString(1), row.GetString(2), row.IsDBNull(3) ? null : row.GetString(3),
            row.GetString(4), row.IsDBNull(5) ? null : row.GetString(5), Guid.Parse(row.GetString(6)),
            DateTimeOffset.FromUnixTimeMilliseconds(row.GetInt64(7)));

    public Task AddAsync(RecordedDownload download, CancellationToken ct = default)
        => writes.ExecuteAsync(async (db, token) => await db.Database.ExecuteSqlRawAsync("""
            INSERT INTO download_record(key, artist, name, uri, path, username, job_id, downloaded_at_utc)
                VALUES ($key, $artist, $name, $uri, $path, $username, $job, $at)
                ON CONFLICT(key) DO UPDATE SET artist = excluded.artist, name = excluded.name, uri = excluded.uri,
                    path = excluded.path, username = excluded.username, job_id = excluded.job_id,
                    downloaded_at_utc = excluded.downloaded_at_utc;
            """, [
                new SqliteParameter("$key", download.Key), new SqliteParameter("$artist", download.Artist),
                new SqliteParameter("$name", download.Name), new SqliteParameter("$uri", (object?)download.Uri ?? DBNull.Value),
                new SqliteParameter("$path", download.Path), new SqliteParameter("$username", (object?)download.Username ?? DBNull.Value),
                new SqliteParameter("$job", download.JobId.ToString("D")),
                new SqliteParameter("$at", download.DownloadedAt.ToUnixTimeMilliseconds()),
            ], token).ConfigureAwait(false), ct);
}
