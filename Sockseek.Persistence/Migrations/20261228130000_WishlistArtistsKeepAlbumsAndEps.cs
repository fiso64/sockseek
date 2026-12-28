using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Sockseek.Persistence.Migrations;

[DbContext(typeof(SockseekDbContext))]
[Migration("20261228130000_WishlistArtistsKeepAlbumsAndEps")]
public sealed class WishlistArtistsKeepAlbumsAndEps : Migration
{
    // Singles became a default release type. An artist added before then had albums and EPs,
    // and keeps them. json_patch also adds the settings an item has none of.
    protected override void Up(MigrationBuilder migration) => migration.Sql("""
        UPDATE wishlist_items SET request_json = json_patch(request_json,
            '{"Job":{"DownloadSettings":{"Extraction":{"ReleaseTypes":{"Replace":["Albums","Eps"]}}}}}')
        WHERE json_valid(request_json) AND json_extract(request_json, '$.Job.Input') LIKE '%musicbrainz.org/artist/%'
          AND json_extract(request_json, '$.Job.DownloadSettings.Extraction.ReleaseTypes') IS NULL;
        """);

    protected override void Down(MigrationBuilder migration) { }
}
