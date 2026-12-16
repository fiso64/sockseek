using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Sockseek.Persistence.Migrations;

[DbContext(typeof(SockseekDbContext))]
[Migration("20261213160000_UnlistedJobs")]
public sealed class UnlistedJobs : Migration
{
    // A job its owner shows itself, such as the results a search-only wishlist keeps, stays out of the job lists.
    protected override void Up(MigrationBuilder migration)
        => migration.Sql("ALTER TABLE jobs ADD COLUMN unlisted INTEGER NOT NULL DEFAULT 0;");

    protected override void Down(MigrationBuilder migration)
        => migration.Sql("ALTER TABLE jobs DROP COLUMN unlisted;");
}
