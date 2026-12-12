using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Sockseek.Persistence.Sqlite;

namespace Sockseek.Persistence.Read;

public sealed record TransferAnalyticsQuery(
    DateTimeOffset StartUtc,
    DateTimeOffset EndUtc,
    TimeSpan BucketWidth,
    int TopCount = 10,
    bool IncludeRankings = true);

public sealed record PersistedTransferAnalyticsCoverage(
    DateTimeOffset CompleteFromUtc,
    DateTimeOffset RetainedFromUtc);

public sealed record PersistedTransferAnalyticsBucket(
    DateTimeOffset StartUtc,
    DateTimeOffset EndUtc,
    long DownloadBytes,
    long UploadBytes);

public sealed record PersistedTransferPeerAggregate(
    string Direction,
    string Username,
    long Bytes,
    int SuccessfulFiles);

public sealed record PersistedTransferContentAggregate(
    string Identity,
    string DisplayPath,
    int DownloadCount,
    int DistinctPeerCount);

public sealed record PersistedTransferErrorAggregate(
    string Reason,
    int Count,
    DateTimeOffset LastSeenUtc);

public sealed record PersistedTransferAnalytics(
    IReadOnlyList<PersistedTransferAnalyticsBucket> Buckets,
    long DownloadBytes,
    long UploadBytes,
    int DownloadedFiles,
    int UploadedFiles,
    int DistinctPeers,
    IReadOnlyList<PersistedTransferPeerAggregate> Peers,
    IReadOnlyList<PersistedTransferContentAggregate> Content,
    IReadOnlyList<PersistedTransferErrorAggregate> Errors);

public sealed record PersistedTransferAnalyticsSnapshot(
    PersistedTransferAnalyticsCoverage Coverage,
    IReadOnlyList<PersistedTransferAnalytics> Ranges);

public interface ITransferAnalyticsReader
{
    /// <summary>Plan ranges from retained coverage, then read them from that same snapshot.</summary>
    Task<PersistedTransferAnalyticsSnapshot> GetSnapshotAsync(
        Func<PersistedTransferAnalyticsCoverage, IReadOnlyList<TransferAnalyticsQuery>> planRanges,
        CancellationToken cancellationToken = default,
        bool includeEarliestActivity = false);
}

public sealed class TransferAnalyticsReader(
    IDbContextFactory<SockseekDbContext> contextFactory) : ITransferAnalyticsReader
{
    public const int MaximumTopCount = 25;
    public const int MaximumBucketCount = 120;

    public async Task<PersistedTransferAnalyticsSnapshot> GetSnapshotAsync(
        Func<PersistedTransferAnalyticsCoverage, IReadOnlyList<TransferAnalyticsQuery>> planRanges,
        CancellationToken cancellationToken = default,
        bool includeEarliestActivity = false)
    {
        ArgumentNullException.ThrowIfNull(planRanges);
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        await using var snapshot = await SqliteReadSnapshot.BeginAsync(context, cancellationToken).ConfigureAwait(false);
        var state = await context.TransferAccountingStates.AsNoTracking()
            .Where(row => row.Id == 1)
            .Select(row => new
            {
                row.CompleteFromUtc,
                FirstBucket = includeEarliestActivity
                    ? context.TransferByteBuckets.Min(bucket => (long?)bucket.BucketStartUtc) : null,
                FirstSuccess = includeEarliestActivity
                    ? context.Transfers.Where(t => t.TerminalOutcome == "Succeeded").Min(t => t.CompletedAtUtc) : null,
                FirstFailure = includeEarliestActivity
                    ? context.TransferAttempts.Where(a => a.State == "Failed").Min(a => a.CompletedAtUtc) : null,
            })
            .SingleOrDefaultAsync(cancellationToken)
            .ConfigureAwait(false);
        if (state is null)
            throw new InvalidOperationException("Transfer accounting coverage state is unavailable.");
        // An accounting gap advances CompleteFromUtc without removing earlier activity.
        long retainedFrom = new long?[] { state.CompleteFromUtc, state.FirstBucket, state.FirstSuccess, state.FirstFailure }.Min()!.Value;
        var coverage = new PersistedTransferAnalyticsCoverage(
            DateTimeOffset.FromUnixTimeMilliseconds(state.CompleteFromUtc),
            DateTimeOffset.FromUnixTimeMilliseconds(retainedFrom));
        // The planner only constructs query values. No external I/O or public
        // resource lease spans this short database read transaction.
        var queries = planRanges(coverage);
        ArgumentNullException.ThrowIfNull(queries);
        foreach (var query in queries) Validate(query);
        var ranges = new List<PersistedTransferAnalytics>(queries.Count);
        foreach (var query in queries)
            ranges.Add(await ReadRangeAsync(context, query, cancellationToken).ConfigureAwait(false));
        await snapshot.CommitAsync(cancellationToken).ConfigureAwait(false);
        return new(coverage, ranges);
    }

    public async Task<PersistedTransferAnalytics> GetAsync(
        TransferAnalyticsQuery query,
        CancellationToken cancellationToken = default)
    {
        Validate(query);
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        await using var snapshot = await SqliteReadSnapshot.BeginAsync(context, cancellationToken).ConfigureAwait(false);
        var range = await ReadRangeAsync(context, query, cancellationToken).ConfigureAwait(false);
        await snapshot.CommitAsync(cancellationToken).ConfigureAwait(false);
        return range;
    }

    // Whole days inside the range and before the marker come from the rollups;
    // the partial day at each end, and the days not yet summarized, are read live.
    private static readonly string LiveBytesAroundRollups =
        $"{TransferDailyRollups.LiveBytes("$start", "$rolledFrom")} UNION ALL {TransferDailyRollups.LiveBytes("$rolledTo", "$end")}";
    private static readonly string LiveFilesAroundRollups =
        $"{TransferDailyRollups.LiveFiles("$start", "$rolledFrom")} UNION ALL {TransferDailyRollups.LiveFiles("$rolledTo", "$end")}";
    private static readonly string Activity = $"""
        activity(at, direction, username, bytes, files) AS (
            SELECT day_utc, direction, username, bytes, successful_files FROM transfer_daily_peers
            WHERE day_utc >= $rolledFrom AND day_utc < $rolledTo
            UNION ALL {LiveBytesAroundRollups}
            UNION ALL {LiveFilesAroundRollups})
        """;

    private static async Task<PersistedTransferAnalytics> ReadRangeAsync(
        SockseekDbContext context, TransferAnalyticsQuery query, CancellationToken cancellationToken)
    {
        long start = query.StartUtc.ToUniversalTime().ToUnixTimeMilliseconds();
        long end = query.EndUtc.ToUniversalTime().ToUnixTimeMilliseconds();
        long width = checked((long)query.BucketWidth.TotalMilliseconds);
        int bucketCount = checked((int)Math.Ceiling((double)(end - start) / width));
        long marker = await TransferDailyRollups.RolledUpBeforeAsync(context, cancellationToken).ConfigureAwait(false);
        long rolledFrom = start % TransferDailyRollups.Day == 0 ? start : TransferDailyRollups.DayOf(start) + TransferDailyRollups.Day;
        long rolledTo = Math.Min(TransferDailyRollups.DayOf(end), marker);
        if (rolledTo <= rolledFrom) rolledFrom = rolledTo = start;
        // A summarized day belongs to one chart bucket only when buckets are whole days.
        bool chartFromRollups = start % TransferDailyRollups.Day == 0 && width % TransferDailyRollups.Day == 0;

        object[] Parameters(bool rollups = true) =>
        [
            new SqliteParameter("$start", start), new SqliteParameter("$end", end),
            new SqliteParameter("$rolledFrom", rollups ? rolledFrom : start),
            new SqliteParameter("$rolledTo", rollups ? rolledTo : start),
            new SqliteParameter("$width", width), new SqliteParameter("$top", query.TopCount),
        ];
        Task<List<T>> ReadAsync<T>(string sql, Func<System.Data.Common.DbDataReader, T> read, bool rollups = true)
            => SqliteReadQuery.ReadAsync(context, sql, Parameters(rollups), read, cancellationToken);

        var bucketBytes = (await ReadAsync($"""
            WITH transferred(at, direction, bytes) AS (
                SELECT day_utc, direction, bytes FROM transfer_daily_peers
                WHERE day_utc >= $rolledFrom AND day_utc < $rolledTo AND bytes > 0
                UNION ALL SELECT at, direction, bytes FROM ({LiveBytesAroundRollups}))
            SELECT (at - $start) / $width, direction, sum(bytes) FROM transferred GROUP BY 1, 2
            """, row => (Bucket: checked((int)row.GetInt64(0)), Direction: row.GetString(1), Bytes: row.GetInt64(2)),
            chartFromRollups).ConfigureAwait(false))
            .ToDictionary(row => (row.Bucket, row.Direction), row => row.Bytes);
        var buckets = Enumerable.Range(0, bucketCount)
            .Select(index =>
            {
                long bucketStart = checked(start + index * width);
                long bucketEnd = Math.Min(end, checked(bucketStart + width));
                return new PersistedTransferAnalyticsBucket(
                    DateTimeOffset.FromUnixTimeMilliseconds(bucketStart),
                    DateTimeOffset.FromUnixTimeMilliseconds(bucketEnd),
                    bucketBytes.GetValueOrDefault((index, "Download")),
                    bucketBytes.GetValueOrDefault((index, "Upload")));
            })
            .ToArray();

        var totals = (await ReadAsync($"""
            WITH {Activity}
            SELECT coalesce(sum(CASE WHEN direction = 'Download' THEN files END), 0),
                coalesce(sum(CASE WHEN direction = 'Upload' THEN files END), 0),
                count(DISTINCT CASE WHEN username <> '' AND bytes > 0 THEN username END)
            FROM activity
            """, row => (Downloaded: row.GetInt32(0), Uploaded: row.GetInt32(1), Peers: row.GetInt32(2)))
            .ConfigureAwait(false)).Single();

        IReadOnlyList<PersistedTransferPeerAggregate> peers = [];
        IReadOnlyList<PersistedTransferContentAggregate> content = [];
        IReadOnlyList<PersistedTransferErrorAggregate> errors = [];
        if (query.IncludeRankings)
        {
            peers = await ReadAsync($"""
                WITH {Activity},
                peers AS (
                    SELECT direction, username, sum(bytes) AS bytes, sum(files) AS files FROM activity
                    WHERE username <> '' GROUP BY direction, username HAVING sum(bytes) > 0)
                SELECT * FROM (SELECT * FROM peers WHERE direction = 'Download' ORDER BY bytes DESC, username LIMIT $top)
                UNION ALL
                SELECT * FROM (SELECT * FROM peers WHERE direction = 'Upload' ORDER BY bytes DESC, username LIMIT $top)
                """, row => new PersistedTransferPeerAggregate(
                    row.GetString(0), row.GetString(1), row.GetInt64(2), row.GetInt32(3))).ConfigureAwait(false);

            content = await ReadAsync($"""
                WITH uploads(content, username, downloads) AS (
                    SELECT content, username, downloads FROM transfer_daily_content
                    WHERE day_utc >= $rolledFrom AND day_utc < $rolledTo
                    UNION ALL SELECT content, username, downloads FROM ({TransferDailyRollups.LiveUploads("$start", "$rolledFrom")})
                    UNION ALL SELECT content, username, downloads FROM ({TransferDailyRollups.LiveUploads("$rolledTo", "$end")}))
                SELECT content, sum(downloads) AS downloads, count(DISTINCT CASE WHEN username <> '' THEN username END) AS peers
                FROM uploads GROUP BY content ORDER BY peers DESC, downloads DESC, content LIMIT $top
                """, row => new PersistedTransferContentAggregate(
                    row.GetString(0), row.GetString(0), row.GetInt32(1), row.GetInt32(2))).ConfigureAwait(false);

            errors = await ReadAsync($"""
                WITH failed(reason, failures, last_seen) AS (
                    SELECT reason, failures, last_seen_utc FROM transfer_daily_errors
                    WHERE day_utc >= $rolledFrom AND day_utc < $rolledTo
                    UNION ALL SELECT reason, failures, last_seen FROM ({TransferDailyRollups.LiveFailures("$start", "$rolledFrom")})
                    UNION ALL SELECT reason, failures, last_seen FROM ({TransferDailyRollups.LiveFailures("$rolledTo", "$end")}))
                SELECT reason, sum(failures) AS failures, max(last_seen) FROM failed
                GROUP BY reason ORDER BY failures DESC, reason LIMIT $top
                """, row => new PersistedTransferErrorAggregate(
                    row.GetString(0), row.GetInt32(1), DateTimeOffset.FromUnixTimeMilliseconds(row.GetInt64(2)))).ConfigureAwait(false);
        }

        return new(
            buckets,
            buckets.Sum(row => row.DownloadBytes),
            buckets.Sum(row => row.UploadBytes),
            totals.Downloaded,
            totals.Uploaded,
            totals.Peers,
            peers,
            content,
            errors);
    }

    private static void Validate(TransferAnalyticsQuery query)
    {
        ArgumentNullException.ThrowIfNull(query);
        if (query.StartUtc >= query.EndUtc)
            throw new ArgumentException("The analytics range must have positive duration.", nameof(query));
        if (query.BucketWidth < TimeSpan.FromMinutes(5)
            || query.BucketWidth.Ticks % TimeSpan.FromMinutes(5).Ticks != 0)
            throw new ArgumentException("Bucket width must be a positive multiple of five minutes.", nameof(query));
        double bucketCount = Math.Ceiling((query.EndUtc - query.StartUtc) / query.BucketWidth);
        if (bucketCount > MaximumBucketCount)
            throw new ArgumentException($"The analytics response may contain at most {MaximumBucketCount} buckets.", nameof(query));
        if (query.TopCount is < 1 or > MaximumTopCount)
            throw new ArgumentOutOfRangeException(nameof(query));
    }
}
