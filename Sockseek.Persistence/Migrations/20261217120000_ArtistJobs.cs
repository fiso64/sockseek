using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Sockseek.Persistence.Migrations;

[DbContext(typeof(SockseekDbContext))]
[Migration("20261217120000_ArtistJobs")]
public sealed class ArtistJobs : Migration
{
    // A job that reads an artist's releases, and the list of them, say so: job lists label them as an artist.
    protected override void Up(MigrationBuilder migration)
        => migration.Sql("ALTER TABLE jobs ADD COLUMN source_artist INTEGER NOT NULL DEFAULT 0;");

    protected override void Down(MigrationBuilder migration)
        => migration.Sql("ALTER TABLE jobs DROP COLUMN source_artist;");
}
