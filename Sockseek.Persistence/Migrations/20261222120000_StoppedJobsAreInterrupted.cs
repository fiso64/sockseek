using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Sockseek.Persistence.Migrations;

[DbContext(typeof(SockseekDbContext))]
[Migration("20261222120000_StoppedJobsAreInterrupted")]
public sealed class StoppedJobsAreInterrupted : Migration
{
    protected override void Up(MigrationBuilder migration)
    {
        // The daemon continues what its last stop interrupted, which a clean stop recorded as cancelled. Older jobs
        // stay cancelled: InternalEngine was also recorded when a parent was cancelled.
        migration.Sql("""
            UPDATE jobs SET terminal_outcome = 'Failed', failure_reason = 'Interrupted', cancellation_source = 'None',
                failure_message = 'The daemon stopped before this job finished.'
            WHERE terminal_outcome IN ('Cancelled', 'PartialSuccess') AND cancellation_source = 'InternalEngine'
                AND last_runtime_id = (SELECT id FROM runtime_sessions ORDER BY started_at_utc DESC LIMIT 1);
            """);
        // Files that a newer attempt at their folder has replaced were left waiting for a recovery that cannot come.
        migration.Sql("""
            UPDATE transfers SET recovery_pending = 0
            WHERE recovery_pending = 1 AND EXISTS (
                SELECT 1 FROM directory_manifests AS folder JOIN transfers AS next ON next.group_ref = lower(folder.retry_job_id)
                WHERE folder.job_id = upper(transfers.group_ref));
            """);
    }

    protected override void Down(MigrationBuilder migration) { }
}
