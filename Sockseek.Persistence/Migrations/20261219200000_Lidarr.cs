using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Sockseek.Persistence.Migrations;

[DbContext(typeof(SockseekDbContext))]
[Migration("20261219200000_Lidarr")]
public sealed class Lidarr : Migration
{
    // The downloads Lidarr started and has not removed yet, and when each album it wants was last searched for.
    protected override void Up(MigrationBuilder migration)
        => migration.Sql("""
            CREATE TABLE lidarr_downloads (
                id TEXT NOT NULL PRIMARY KEY,
                job_id TEXT NOT NULL,
                offer_json TEXT NOT NULL,
                directory TEXT NOT NULL
            ) WITHOUT ROWID;
            CREATE TABLE lidarr_album_checks (
                album_id INTEGER NOT NULL PRIMARY KEY,
                checked_at_utc INTEGER NOT NULL
            ) WITHOUT ROWID;
            """);

    protected override void Down(MigrationBuilder migration)
        => migration.Sql("""
            DROP TABLE lidarr_album_checks;
            DROP TABLE lidarr_downloads;
            """);
}
