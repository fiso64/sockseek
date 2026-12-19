using System.Data.Common;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Sockseek.Persistence.Sqlite;
using Sockseek.Persistence.Write;

namespace Sockseek.Persistence.Lidarr;

/// <param name="Id">What Lidarr knows the download by. It stays when a restart gives the download a new job.</param>
/// <param name="OfferJson">What Lidarr was offered and chose, enough to start it again.</param>
/// <param name="Directory">The directory made for this download alone.</param>
public sealed record StoredLidarrDownload(Guid Id, Guid JobId, string OfferJson, string Directory);

/// <summary>What Lidarr has downloading here, and when each album it wants was last searched for.</summary>
public sealed class LidarrStore(IDbContextFactory<SockseekDbContext> readers, PersistenceInbox writes)
{
    /// <summary>Oldest first.</summary>
    public Task<List<StoredLidarrDownload>> ReadDownloadsAsync(CancellationToken ct)
        => ReadAsync("SELECT id, job_id, offer_json, directory FROM lidarr_downloads ORDER BY id",
            row => new StoredLidarrDownload(Guid.Parse(row.GetString(0)), Guid.Parse(row.GetString(1)), row.GetString(2), row.GetString(3)), ct);

    public Task SaveDownloadAsync(StoredLidarrDownload download, CancellationToken ct)
        => WriteAsync("""
            INSERT INTO lidarr_downloads(id, job_id, offer_json, directory) VALUES ($id, $job, $offer, $directory)
            ON CONFLICT(id) DO UPDATE SET job_id = excluded.job_id, directory = excluded.directory
            """, [new SqliteParameter("$id", download.Id.ToString("D")), new SqliteParameter("$job", download.JobId.ToString("D")),
                new SqliteParameter("$offer", download.OfferJson), new SqliteParameter("$directory", download.Directory)], ct);

    public Task RemoveDownloadAsync(Guid id, CancellationToken ct)
        => WriteAsync("DELETE FROM lidarr_downloads WHERE id = $id", [new SqliteParameter("$id", id.ToString("D"))], ct);

    public async Task<Dictionary<int, DateTimeOffset>> ReadChecksAsync(CancellationToken ct)
        => (await ReadAsync("SELECT album_id, checked_at_utc FROM lidarr_album_checks",
            row => (Album: row.GetInt32(0), At: DateTimeOffset.FromUnixTimeMilliseconds(row.GetInt64(1))), ct).ConfigureAwait(false))
            .ToDictionary(row => row.Album, row => row.At);

    public Task SaveCheckAsync(int albumId, DateTimeOffset at, CancellationToken ct)
        => WriteAsync("""
            INSERT INTO lidarr_album_checks(album_id, checked_at_utc) VALUES ($album, $at)
            ON CONFLICT(album_id) DO UPDATE SET checked_at_utc = excluded.checked_at_utc
            """, [new SqliteParameter("$album", albumId), new SqliteParameter("$at", at.ToUnixTimeMilliseconds())], ct);

    private async Task<List<T>> ReadAsync<T>(string sql, Func<DbDataReader, T> read, CancellationToken ct)
    {
        await using var db = await readers.CreateDbContextAsync(ct).ConfigureAwait(false);
        return await SqliteReadQuery.ReadAsync(db, sql, [], read, ct).ConfigureAwait(false);
    }

    private Task<bool> WriteAsync(string sql, object[] parameters, CancellationToken ct)
        => writes.ExecuteAsync(async (db, token) =>
            await db.Database.ExecuteSqlRawAsync(sql, parameters, token).ConfigureAwait(false) != 0, ct);
}
