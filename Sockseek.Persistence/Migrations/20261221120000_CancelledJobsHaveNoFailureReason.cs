using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Sockseek.Persistence.Migrations;

[DbContext(typeof(SockseekDbContext))]
[Migration("20261221120000_CancelledJobsHaveNoFailureReason")]
public sealed class CancelledJobsHaveNoFailureReason : Migration
{
    // A cancelled job's outcome says it was cancelled; its failure reason is None.
    protected override void Up(MigrationBuilder migration)
        => migration.Sql("UPDATE jobs SET failure_reason = 'None' WHERE failure_reason = 'Cancelled';");

    protected override void Down(MigrationBuilder migration)
        => migration.Sql("UPDATE jobs SET failure_reason = 'Cancelled' WHERE terminal_outcome = 'Cancelled';");
}
