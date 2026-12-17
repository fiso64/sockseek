using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Sockseek.Persistence.Migrations;

[DbContext(typeof(SockseekDbContext))]
[Migration("20261218180000_DownloadRecord")]
public sealed class DownloadRecord : Migration
{
    // One row per song or album downloaded, by its identity. Retention leaves it alone:
    // it is what tells a later request that the server already downloaded this.
    protected override void Up(MigrationBuilder migration)
        => migration.Sql("""
            CREATE TABLE download_record (
                key TEXT NOT NULL PRIMARY KEY,
                artist TEXT NOT NULL,
                name TEXT NOT NULL,
                uri TEXT NULL,
                path TEXT NOT NULL,
                username TEXT NULL,
                job_id TEXT NOT NULL,
                downloaded_at_utc INTEGER NOT NULL
            ) WITHOUT ROWID;
            """);

    protected override void Down(MigrationBuilder migration)
        => migration.Sql("DROP TABLE download_record;");
}
