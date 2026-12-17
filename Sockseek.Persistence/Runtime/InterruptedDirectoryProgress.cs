using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Sockseek.Persistence.Read;
using Sockseek.Persistence.Sqlite;

namespace Sockseek.Persistence.Runtime;

/// <summary>An interrupted folder with the members of its current attempt, in plan order.</summary>
public sealed record InterruptedDirectory(
    PersistedJob Folder, long PlannedBytes, int UnknownFileSizeCount, IReadOnlyList<PersistedJob> Members);

/// <summary>Returns the folder's recounted payload, or null to keep the saved one.</summary>
public delegate string? InterruptedDirectoryRecount(InterruptedDirectory directory);

internal static class InterruptedDirectoryProgress
{
    // A backup can contain newer child outcomes than the last directory snapshot.
    // Recount only complete materialized manifests. Pruning can remove child rows,
    // in which case the last saved aggregate is the most complete record available.
    internal static async Task<int> RecountAsync(SockseekDbContext context, Guid runtimeId,
        InterruptedDirectoryRecount recount, CancellationToken cancellationToken)
    {
        var entries = await SqliteReadQuery.ReadAsync(context, """
            SELECT j.id, m.total_known_bytes, e.child_job_id, e.size_bytes IS NULL
            FROM jobs j
            JOIN directory_manifests m ON m.job_id = j.id AND m.attempt_number = j.directory_attempt
            JOIN directory_manifest_entries e
              ON e.job_id = m.job_id AND e.attempt_number = m.attempt_number AND e.ordinal < m.entry_count
            WHERE j.lifecycle_state = 'Terminal' AND j.failure_reason = 'Interrupted'
              AND j.kind IN ('Album', 'RemoteDirectory') AND m.children_materialized = 1
              AND j.last_runtime_id = $runtime
            ORDER BY j.id, e.ordinal;
            """, [new SqliteParameter("$runtime", runtimeId.ToString("D").ToUpperInvariant())],
            row => (Folder: row.GetGuid(0), PlannedBytes: row.GetInt64(1),
                Member: row.IsDBNull(2) ? (Guid?)null : row.GetGuid(2), UnknownSize: row.GetBoolean(3)),
            cancellationToken).ConfigureAwait(false);
        var folders = entries.GroupBy(entry => entry.Folder)
            .Where(folder => folder.All(entry => entry.Member.HasValue)).ToArray();
        if (folders.Length == 0) return 0;

        var rows = (await JobHistoryReader.ReadRowsByIdsAsync(context,
                folders.SelectMany(folder => folder.Select(entry => entry.Member!.Value).Prepend(folder.Key)),
                cancellationToken).ConfigureAwait(false))
            .ToDictionary(row => row.Id);
        int updated = 0;
        foreach (var folder in folders)
        {
            var members = folder.Select(entry => rows.GetValueOrDefault(entry.Member!.Value)).ToArray();
            if (members.Any(member => member is null)) continue;
            string? payload = recount(new InterruptedDirectory(rows[folder.Key], folder.First().PlannedBytes,
                folder.Count(entry => entry.UnknownSize), members!));
            if (payload is null) continue;
            updated += await context.Database.ExecuteSqlAsync(
                $"UPDATE jobs SET payload_json = {payload} WHERE id = {folder.Key}", cancellationToken).ConfigureAwait(false);
        }
        return updated;
    }
}
