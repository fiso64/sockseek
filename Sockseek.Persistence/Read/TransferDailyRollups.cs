using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Sockseek.Persistence.Sqlite;

namespace Sockseek.Persistence.Read;

/// <summary>
/// Analytics counts three facts: bytes and successful files per peer, uploaded
/// folders per peer, and failed attempts per reason. The transfer tables stay
/// their only record. Each closed UTC day before the marker is also summarized
/// in a rollup table, so a long range reads a few rows per day instead of every
/// transfer; days from the marker on are read from the transfer tables.
/// A rollup is a cache: the writer lowers the marker when a row changes inside
/// a summarized day, and maintenance rebuilds from the marker.
/// </summary>
internal static class TransferDailyRollups
{
    public const long Day = 86_400_000;
    private const int DaysPerStep = 10;

    public static string LiveBytes(string from, string to) => $"""
        SELECT bucket_start_utc AS at, direction, username, bytes, 0 AS files FROM transfer_byte_buckets
        WHERE bucket_start_utc >= {from} AND bucket_start_utc < {to}
        """;

    public static string LiveFiles(string from, string to) => $"""
        SELECT completed_at_utc AS at, direction, coalesce(username, '') AS username, 0 AS bytes, 1 AS files FROM transfers
        WHERE terminal_outcome = 'Succeeded' AND completed_at_utc >= {from} AND completed_at_utc < {to}
        """;

    public static string LiveUploads(string from, string to) => $"""
        SELECT completed_at_utc AS at, album_folder(coalesce(group_display_path, group_ref)) AS content,
            coalesce(username, '') AS username, 1 AS downloads FROM transfers
        WHERE terminal_outcome = 'Succeeded' AND completed_at_utc >= {from} AND completed_at_utc < {to}
            AND direction = 'Upload' AND (group_display_path IS NOT NULL OR group_ref IS NOT NULL)
        """;

    public static string LiveFailures(string from, string to) => $"""
        SELECT completed_at_utc AS at, failure_reason AS reason, 1 AS failures, completed_at_utc AS last_seen
        FROM transfer_attempts
        WHERE state = 'Failed' AND completed_at_utc >= {from} AND completed_at_utc < {to}
        """;

    // Rows left from before the marker was lowered are replaced with the rebuilt days.
    private static readonly string Summarize = $"""
        DELETE FROM transfer_daily_peers WHERE day_utc >= $marker;
        DELETE FROM transfer_daily_content WHERE day_utc >= $marker;
        DELETE FROM transfer_daily_errors WHERE day_utc >= $marker;

        INSERT INTO transfer_daily_peers(day_utc, direction, username, bytes, successful_files)
        SELECT at - at % $day, direction, username, sum(bytes), sum(files)
        FROM ({LiveBytes("$from", "$to")} UNION ALL {LiveFiles("$from", "$to")})
        GROUP BY 1, 2, 3;

        INSERT INTO transfer_daily_content(day_utc, content, username, downloads)
        SELECT at - at % $day, content, username, sum(downloads)
        FROM ({LiveUploads("$from", "$to")})
        GROUP BY 1, 2, 3;

        INSERT INTO transfer_daily_errors(day_utc, reason, failures, last_seen_utc)
        SELECT at - at % $day, reason, sum(failures), max(last_seen)
        FROM ({LiveFailures("$from", "$to")})
        GROUP BY 1, 2;

        UPDATE transfer_rollup_state SET rolled_up_before_utc = $to WHERE id = 1;
        """;

    public static long DayOf(long time) => time - time % Day;

    public static async Task<long> RolledUpBeforeAsync(SockseekDbContext context, CancellationToken cancellationToken)
        => (await SqliteReadQuery.ReadAsync(context, "SELECT rolled_up_before_utc FROM transfer_rollup_state WHERE id = 1",
            [], row => row.GetInt64(0), cancellationToken).ConfigureAwait(false)).SingleOrDefault();

    /// <summary>A row inside a summarized day changed: its day and every later one are rebuilt.</summary>
    public static Task InvalidateFromAsync(SockseekDbContext context, long time, CancellationToken cancellationToken)
        => context.Database.ExecuteSqlRawAsync("""
            UPDATE transfer_rollup_state SET rolled_up_before_utc = $day
            WHERE id = 1 AND rolled_up_before_utc > $day
            """, [new SqliteParameter("$day", DayOf(time))], cancellationToken);

    /// <summary>
    /// Summarizes the next closed days. One call does a bounded amount of work
    /// in the writer's transaction; false means days remain.
    /// </summary>
    public static async Task<TransferRollupStep> AdvanceAsync(
        SockseekDbContext context, DateTimeOffset now, CancellationToken cancellationToken)
    {
        long today = DayOf(now.ToUnixTimeMilliseconds());
        long marker = await RolledUpBeforeAsync(context, cancellationToken).ConfigureAwait(false);
        if (marker >= today) return new(0, true);

        // History may begin long after the marker, and may have gaps of idle months.
        long? earliest = (await SqliteReadQuery.ReadAsync(context, $"""
            SELECT min(at) FROM (
                SELECT min(bucket_start_utc) AS at FROM transfer_byte_buckets WHERE bucket_start_utc >= $marker
                UNION ALL
                SELECT min(completed_at_utc) FROM transfers
                WHERE terminal_outcome = 'Succeeded' AND completed_at_utc >= $marker
                UNION ALL
                SELECT min(completed_at_utc) FROM transfer_attempts WHERE state = 'Failed' AND completed_at_utc >= $marker)
            """, [new SqliteParameter("$marker", marker)],
            row => row.IsDBNull(0) ? (long?)null : row.GetInt64(0), cancellationToken).ConfigureAwait(false)).Single();
        long from = Math.Min(today, Math.Max(marker, DayOf(earliest ?? today)));
        long to = Math.Min(today, from + DaysPerStep * Day);
        object[] range = [new SqliteParameter("$marker", marker), new SqliteParameter("$from", from),
            new SqliteParameter("$to", to), new SqliteParameter("$day", Day)];
        await context.Database.ExecuteSqlRawAsync(Summarize, range, cancellationToken).ConfigureAwait(false);
        return new(checked((int)((to - from) / Day)), to >= today);
    }

    /// <summary>Retention removed the transfer rows of whole days before the cutoff.</summary>
    public static Task PruneAsync(SockseekDbContext context, long cutoff, CancellationToken cancellationToken)
        => context.Database.ExecuteSqlRawAsync("""
            DELETE FROM transfer_daily_peers WHERE day_utc <= $cutoff - $day;
            DELETE FROM transfer_daily_content WHERE day_utc <= $cutoff - $day;
            DELETE FROM transfer_daily_errors WHERE day_utc <= $cutoff - $day;
            """, [new SqliteParameter("$cutoff", cutoff), new SqliteParameter("$day", Day)], cancellationToken);
}

/// <param name="Days">Closed days summarized by this step.</param>
/// <param name="CaughtUp">Whether every closed day is now summarized.</param>
public sealed record TransferRollupStep(int Days, bool CaughtUp);
