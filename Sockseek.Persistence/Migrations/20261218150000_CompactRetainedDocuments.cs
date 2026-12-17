using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Sockseek.Persistence.Migrations;

[DbContext(typeof(SockseekDbContext))]
[Migration("20261218150000_CompactRetainedDocuments")]
public sealed class CompactRetainedDocuments : Migration
{
    // Retained settings were JSON strings inside the specification. Each becomes
    // the nested object it encoded, so later migrations can address settings by
    // path like any other part of the document. A song's last attempted file is
    // dropped where it is the resolved file, which records it already.
    protected override void Up(MigrationBuilder migration) => migration.Sql("""
        UPDATE submission_specifications AS stored
        SET specification_json = (
            WITH old(position, path, settings) AS (
                SELECT row_number() OVER (ORDER BY node.id), node.fullkey, node.value
                FROM json_tree(stored.specification_json) AS node
                WHERE node.type = 'text'
                  AND node.key IN ('effectiveSettingsJson', 'json', 'plannedEffectiveSettingsJson')
                  AND json_valid(node.value) AND json_type(node.value) = 'object'),
            rewritten(position, document) AS (
                SELECT 0, stored.specification_json
                UNION ALL
                SELECT rewritten.position + 1, json_set(rewritten.document, old.path, json(old.settings))
                FROM rewritten JOIN old ON old.position = rewritten.position + 1)
            SELECT document FROM rewritten ORDER BY position DESC LIMIT 1)
        WHERE json_valid(specification_json);

        UPDATE jobs SET payload_json = json_set(payload_json, '$.LastAttemptedCandidate', NULL)
        WHERE kind = 'Song' AND json_valid(payload_json)
          AND json_type(payload_json, '$.LastAttemptedCandidate') = 'object'
          AND payload_json ->> '$.LastAttemptedCandidate.Username' IS payload_json ->> '$.ResolvedTarget.Username'
          AND payload_json ->> '$.LastAttemptedCandidate.Filename' IS payload_json ->> '$.ResolvedTarget.Filename';
        """);

    protected override void Down(MigrationBuilder migration) { }
}
