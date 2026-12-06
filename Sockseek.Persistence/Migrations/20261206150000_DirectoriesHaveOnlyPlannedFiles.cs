using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Sockseek.Persistence.Migrations;

[DbContext(typeof(SockseekDbContext))]
[Migration("20261206150000_DirectoriesHaveOnlyPlannedFiles")]
public sealed class DirectoriesHaveOnlyPlannedFiles : Migration
{
    // Album art downloaded after an album was appended to its directory as
    // supplemental files. That option is gone, so a directory lists only the files
    // of its accepted plan; the appended entries and their id list are dropped.
    protected override void Up(MigrationBuilder migration) => migration.Sql("""
        DELETE FROM directory_manifest_entries
        WHERE ordinal >= (
            SELECT manifest.entry_count FROM directory_manifests manifest
            WHERE manifest.job_id = directory_manifest_entries.job_id
              AND manifest.attempt_number = directory_manifest_entries.attempt_number);
        ALTER TABLE directory_manifests DROP COLUMN supplemental_job_ids_json;
        """);

    protected override void Down(MigrationBuilder migration) { }
}
