using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Sockseek.Persistence.Migrations;

[DbContext(typeof(SockseekDbContext))]
[Migration("20261218160000_DirectoryAttemptColumns")]
public sealed class DirectoryAttemptColumns : Migration
{
    // A folder job's current attempt and a folder retry's source attempt join
    // jobs to their manifests. They were read from inside the payload and the
    // retry's specification; they become columns.
    protected override void Up(MigrationBuilder migration) => migration.Sql("""
        ALTER TABLE jobs ADD COLUMN directory_attempt INTEGER NULL;
        ALTER TABLE jobs ADD COLUMN source_attempt INTEGER NULL;
        UPDATE jobs SET directory_attempt = payload_json ->> '$.Directory.AttemptNumber'
        WHERE kind IN ('Album', 'RemoteDirectory') AND json_valid(payload_json);
        UPDATE jobs SET source_attempt = (
            SELECT spec.specification_json ->> '$.command.directoryRetry.sourceAttempt'
            FROM submission_specifications spec
            WHERE spec.submission_id = jobs.submission_id AND json_valid(spec.specification_json))
        WHERE source_job_id IS NOT NULL AND parent_job_id IS NULL AND submission_id IS NOT NULL;
        """);

    protected override void Down(MigrationBuilder migration) { }
}
