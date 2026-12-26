using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Sockseek.Persistence.Migrations;

[DbContext(typeof(SockseekDbContext))]
[Migration("20261226190000_SkipSettingsHaveNoMusicFolders")]
public sealed class SkipSettingsHaveNoMusicFolders : Migration
{
    // skip-music-dir and skip-match are gone. They are dropped from every retained skip
    // setting, at any depth. A document can hold thousands of settings, nearly always with
    // the same folders: replacing each distinct text once keeps that linear, and its quotes
    // cannot match inside a JSON string. The second update removes one setting at a time
    // from what is written differently, such as a wishlist's own options.
    protected override void Up(MigrationBuilder migration)
    {
        foreach (var (table, column) in new[]
        {
            ("submission_specifications", "specification_json"), ("wishlists", "options_json"),
            ("wishlist_items", "request_json"), ("wishlist_items", "edit_json"),
        })
            migration.Sql($"""
                UPDATE {table} AS stored SET {column} = (
                    WITH dropped(position, text) AS (
                        SELECT row_number() OVER (), text FROM (
                            SELECT DISTINCT '"skipMusicDirs":' || json_extract(node.value, '$.skipMusicDirs')
                                || ',"skipMatch":' || json_quote(json_extract(node.value, '$.skipMatch')) || ',' AS text
                            FROM json_tree(stored.{column}) AS node
                            WHERE node.key = 'skip' AND node.type = 'object'
                              AND json_type(node.value, '$.skipMusicDirs') = 'array')
                        WHERE text IS NOT NULL),
                    rewritten(position, document) AS (
                        SELECT 0, stored.{column}
                        UNION ALL
                        SELECT rewritten.position + 1, replace(rewritten.document, dropped.text, '')
                        FROM rewritten JOIN dropped ON dropped.position = rewritten.position + 1)
                    SELECT document FROM rewritten ORDER BY position DESC LIMIT 1)
                WHERE instr({column}, '"skipMusicDirs"') > 0 AND json_valid({column});

                UPDATE {table} AS stored SET {column} = (
                    WITH dropped(position, path) AS (
                        SELECT row_number() OVER (ORDER BY node.id), node.fullkey
                        FROM json_tree(stored.{column}) AS node
                        WHERE node.key IN ('skipMusicDirs', 'skipMatch') AND node.path LIKE '%.skip'),
                    rewritten(position, document) AS (
                        SELECT 0, stored.{column}
                        UNION ALL
                        SELECT rewritten.position + 1, json_remove(rewritten.document, dropped.path)
                        FROM rewritten JOIN dropped ON dropped.position = rewritten.position + 1)
                    SELECT document FROM rewritten ORDER BY position DESC LIMIT 1)
                WHERE (instr({column}, '"skipMusicDirs"') > 0 OR instr({column}, '"skipMatch"') > 0)
                  AND json_valid({column});
                """);
    }

    protected override void Down(MigrationBuilder migration) { }
}
