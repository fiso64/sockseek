using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Sockseek.Persistence.Migrations;

[DbContext(typeof(SockseekDbContext))]
[Migration("20261206130000_SkipSettingsListMusicFolders")]
public sealed class SkipSettingsListMusicFolders : Migration
{
    // Skip settings had a match mode for the output directory (index, name or tag),
    // one music directory with its own mode, and two condition flags. The index is
    // now always used, scanned folders are a list with one match mode, and the
    // flags are one SkipCheck. An output directory that was scanned by name or tag
    // joins the folder list. Retained settings are JSON strings inside the
    // specification, at any depth; each one holding a skip object is rewritten.
    // Concatenation keeps the rewritten settings a string rather than nested JSON.
    protected override void Up(MigrationBuilder migration) => migration.Sql("""
        UPDATE submission_specifications AS stored
        SET specification_json = (
            WITH old(position, path, settings) AS (
                SELECT row_number() OVER (ORDER BY node.id), node.fullkey, node.value
                FROM json_tree(stored.specification_json) AS node
                WHERE node.type = 'text' AND json_valid(node.value)
                  AND json_type(node.value, '$.skip.skipMode') IS NOT NULL),
            converted(position, path, settings) AS (
                SELECT position, path, json_remove(json_set(settings,
                    '$.skip.skipMusicDirs', (
                        SELECT json_group_array(folder) FROM (
                            SELECT json_extract(settings, '$.skip.skipMusicDir') AS folder
                            UNION ALL
                            SELECT json_extract(settings, '$.output.parentDir')
                            WHERE json_extract(settings, '$.skip.skipMode') IN ('Name', 'Tag'))
                        WHERE folder IS NOT NULL),
                    '$.skip.skipMatch', CASE
                        WHEN json_extract(settings, '$.skip.skipMusicDir') IS NOT NULL
                            THEN coalesce(json_extract(settings, '$.skip.skipModeMusicDir'), 'Name')
                        WHEN json_extract(settings, '$.skip.skipMode') = 'Tag' THEN 'Tag'
                        ELSE 'Name' END,
                    '$.skip.skipCheck', CASE
                        WHEN json_extract(settings, '$.skip.skipCheckPrefCond') THEN 'Preferred'
                        WHEN json_extract(settings, '$.skip.skipCheckCond') THEN 'Required'
                        ELSE 'Off' END),
                    '$.skip.skipMode', '$.skip.skipMusicDir', '$.skip.skipModeMusicDir',
                    '$.skip.skipCheckCond', '$.skip.skipCheckPrefCond')
                FROM old),
            rewritten(position, document) AS (
                SELECT 0, stored.specification_json
                UNION ALL
                SELECT rewritten.position + 1, json_set(rewritten.document, converted.path, converted.settings || '')
                FROM rewritten JOIN converted ON converted.position = rewritten.position + 1)
            SELECT document FROM rewritten ORDER BY position DESC LIMIT 1)
        WHERE instr(specification_json, 'skipMode') > 0 AND json_valid(specification_json);
        """);

    protected override void Down(MigrationBuilder migration) { }
}
