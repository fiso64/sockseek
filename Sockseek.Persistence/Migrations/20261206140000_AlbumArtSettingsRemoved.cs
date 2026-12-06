using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Sockseek.Persistence.Migrations;

[DbContext(typeof(SockseekDbContext))]
[Migration("20261206140000_AlbumArtSettingsRemoved")]
public sealed class AlbumArtSettingsRemoved : Migration
{
    // The album-art and album-art-only output settings were removed. Retained
    // settings are JSON strings inside the specification, at any depth; each one
    // holding either member loses it. Concatenation keeps the rewritten settings
    // a string rather than nested JSON.
    protected override void Up(MigrationBuilder migration) => migration.Sql("""
        UPDATE submission_specifications AS stored
        SET specification_json = (
            WITH old(position, path, settings) AS (
                SELECT row_number() OVER (ORDER BY node.id), node.fullkey, node.value
                FROM json_tree(stored.specification_json) AS node
                WHERE node.type = 'text' AND json_valid(node.value)
                  AND (json_type(node.value, '$.output.albumArtOption') IS NOT NULL
                    OR json_type(node.value, '$.output.albumArtOnly') IS NOT NULL)),
            rewritten(position, document) AS (
                SELECT 0, stored.specification_json
                UNION ALL
                SELECT rewritten.position + 1, json_set(rewritten.document, old.path,
                    json_remove(old.settings, '$.output.albumArtOption', '$.output.albumArtOnly') || '')
                FROM rewritten JOIN old ON old.position = rewritten.position + 1)
            SELECT document FROM rewritten ORDER BY position DESC LIMIT 1)
        WHERE instr(specification_json, 'albumArtO') > 0 AND json_valid(specification_json);
        """);

    protected override void Down(MigrationBuilder migration) { }
}
