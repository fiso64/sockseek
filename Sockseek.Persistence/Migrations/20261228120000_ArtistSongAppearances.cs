using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Sockseek.Persistence.Migrations;

[DbContext(typeof(SockseekDbContext))]
[Migration("20261228120000_ArtistSongAppearances")]
public sealed class ArtistSongAppearances : Migration
{
    private const string ArtistInput = "'%musicbrainz.org/artist/%'";

    protected override void Up(MigrationBuilder migration)
    {
        // Appearances were on or off and are now none, releases or songs. json() writes the
        // document without spaces, and the quotes cannot match inside a JSON string.
        foreach (var (table, column) in new[]
        {
            ("submission_specifications", "specification_json"), ("wishlists", "options_json"), ("wishlist_items", "request_json"),
        })
            migration.Sql($"""
                UPDATE {table} SET {column} = replace(replace(replace(replace(json({column}),
                    '"appearances":true', '"appearances":"Releases"'), '"appearances":false', '"appearances":"None"'),
                    '"Appearances":true', '"Appearances":"Releases"'), '"Appearances":false', '"Appearances":"None"')
                WHERE {column} LIKE '%"appearances"%' AND json_valid({column});
                """);

        // An artist is no longer downloaded song by song: their albums, EPs and singles, with the
        // songs others released, are the same music.
        migration.Sql($$"""
            UPDATE wishlist_items SET request_json = json_remove(json_set(request_json,
                '$.Job.DownloadSettings.Extraction.Appearances', 'Songs',
                '$.Job.DownloadSettings.Extraction.ReleaseTypes', json('{"Replace":["Albums","Eps","Singles"]}')),
                '$.Job.DownloadSettings.Extraction.RequestedMode')
            WHERE json_valid(request_json) AND json_extract(request_json, '$.Job.Input') LIKE {{ArtistInput}}
              AND json_extract(request_json, '$.Job.DownloadSettings.Extraction.RequestedMode') = 'Song';

            UPDATE submission_specifications AS stored SET specification_json = (
                WITH old(position, path) AS (
                    SELECT row_number() OVER (ORDER BY node.id), node.fullkey
                    FROM json_tree(stored.specification_json) AS node
                    WHERE node.key = 'extraction' AND node.type = 'object'
                      AND json_extract(node.value, '$.requestedMode') = 'Song'),
                rewritten(position, document) AS (
                    SELECT 0, stored.specification_json
                    UNION ALL
                    SELECT rewritten.position + 1, json_set(rewritten.document, old.path || '.requestedMode', NULL,
                        old.path || '.appearances', 'Songs', old.path || '.releaseTypes', json('["Albums","Eps","Singles"]'))
                    FROM rewritten JOIN old ON old.position = rewritten.position + 1)
                SELECT document FROM rewritten ORDER BY position DESC LIMIT 1)
            WHERE json_valid(specification_json) AND json_extract(specification_json, '$.command.input') LIKE {{ArtistInput}};
            """);
    }

    protected override void Down(MigrationBuilder migration) { }
}
