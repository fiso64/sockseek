using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Sockseek.Persistence.Migrations;

[DbContext(typeof(SockseekDbContext))]
[Migration("20261218140000_FileMetadataColumns")]
public sealed class FileMetadataColumns : Migration
{
    // Peer file attribute lists only repeated the bit rate, bit depth, sample rate
    // and length columns beside them. They leave search observations, transfers,
    // job payloads and submission specifications. A directory manifest entry's
    // target becomes columns, so SQL reads its peer and size directly.
    protected override void Up(MigrationBuilder migration) => migration.Sql("""
        DROP VIEW search_results;
        ALTER TABLE search_observations DROP COLUMN attributes_json;
        CREATE VIEW search_results AS
            SELECT source.search_job_id, source_sequence AS sequence, source_revision AS revision,
                username, filename AS remote_filename, size_bytes, bit_rate, bit_depth, response_file_count,
                sample_rate, duration_seconds, extension, upload_speed, has_free_upload_slot, queue_length,
                visibility, observed_at_utc
            FROM search_observations fact JOIN search_observation_sources source ON source.id=fact.source_id;
        ALTER TABLE transfers DROP COLUMN file_attributes_json;

        UPDATE jobs SET payload_json = (
            WITH paths(position, path) AS (
                SELECT row_number() OVER (ORDER BY node.id DESC), node.fullkey
                FROM json_tree(jobs.payload_json) AS node WHERE node.key = 'Attributes'),
            rewritten(position, document) AS (
                SELECT 0, jobs.payload_json
                UNION ALL
                SELECT rewritten.position + 1, json_remove(rewritten.document, paths.path)
                FROM rewritten JOIN paths ON paths.position = rewritten.position + 1)
            SELECT document FROM rewritten ORDER BY position DESC LIMIT 1)
        WHERE instr(payload_json, '"Attributes"') > 0 AND json_valid(payload_json);

        UPDATE submission_specifications SET specification_json = (
            WITH paths(position, path) AS (
                SELECT row_number() OVER (ORDER BY node.id DESC), node.fullkey
                FROM json_tree(submission_specifications.specification_json) AS node WHERE node.key = 'attributes'),
            rewritten(position, document) AS (
                SELECT 0, submission_specifications.specification_json
                UNION ALL
                SELECT rewritten.position + 1, json_remove(rewritten.document, paths.path)
                FROM rewritten JOIN paths ON paths.position = rewritten.position + 1)
            SELECT document FROM rewritten ORDER BY position DESC LIMIT 1)
        WHERE instr(specification_json, '"attributes"') > 0 AND json_valid(specification_json);

        CREATE TABLE directory_manifest_entries_new (
            job_id TEXT NOT NULL,
            attempt_number INTEGER NOT NULL,
            ordinal INTEGER NOT NULL,
            username TEXT NOT NULL,
            filename TEXT NOT NULL,
            size_bytes INTEGER NULL,
            extension TEXT NULL,
            bit_rate INTEGER NULL,
            bit_depth INTEGER NULL,
            sample_rate INTEGER NULL,
            duration_seconds INTEGER NULL,
            relative_directory_components_json TEXT NOT NULL,
            child_job_id TEXT NULL,
            PRIMARY KEY (job_id, attempt_number, ordinal),
            FOREIGN KEY (job_id, attempt_number)
                REFERENCES directory_manifests(job_id, attempt_number)
                ON DELETE CASCADE
        );
        INSERT INTO directory_manifest_entries_new
        SELECT job_id, attempt_number, ordinal,
            target_json ->> '$.Identity.Username', target_json ->> '$.Identity.Filename',
            target_json ->> '$.Size', target_json ->> '$.Extension', target_json ->> '$.BitRate',
            target_json ->> '$.BitDepth', target_json ->> '$.SampleRate', target_json ->> '$.Length',
            relative_directory_components_json, child_job_id
        FROM directory_manifest_entries;
        DROP TABLE directory_manifest_entries;
        ALTER TABLE directory_manifest_entries_new RENAME TO directory_manifest_entries;
        """);

    protected override void Down(MigrationBuilder migration) { }
}
