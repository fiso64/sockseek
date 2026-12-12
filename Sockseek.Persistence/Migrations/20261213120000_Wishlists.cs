using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Sockseek.Persistence.Migrations;

[DbContext(typeof(SockseekDbContext))]
[Migration("20261213120000_Wishlists")]
public sealed class Wishlists : Migration
{
    // options_json and request_json hold API contracts (submission options and
    // a job draft). A contract change that alters their shape migrates these
    // columns too, as it does for retained submissions.
    protected override void Up(MigrationBuilder migration)
        => migration.Sql("""
            CREATE TABLE wishlists (
                id TEXT NOT NULL PRIMARY KEY,
                name TEXT NOT NULL,
                on_found TEXT NOT NULL,
                automatic INTEGER NOT NULL,
                options_json TEXT NOT NULL,
                created_at_utc INTEGER NOT NULL
            ) WITHOUT ROWID;
            CREATE TABLE wishlist_items (
                id TEXT NOT NULL PRIMARY KEY,
                wishlist_id TEXT NOT NULL REFERENCES wishlists(id) ON DELETE CASCADE,
                request_json TEXT NOT NULL,
                is_source INTEGER NOT NULL,
                state TEXT NOT NULL,
                has_news INTEGER NOT NULL DEFAULT 0,
                added_at_utc INTEGER NOT NULL,
                last_checked_at_utc INTEGER NULL,
                found_at_utc INTEGER NULL,
                job_id TEXT NULL,
                submission_id TEXT NULL,
                result_job_id TEXT NULL,
                result_count INTEGER NOT NULL DEFAULT 0
            ) WITHOUT ROWID;
            CREATE INDEX ix_wishlist_items_wishlist ON wishlist_items(wishlist_id, added_at_utc);
            """);

    protected override void Down(MigrationBuilder migration)
        => migration.Sql("""
            DROP TABLE wishlist_items;
            DROP TABLE wishlists;
            """);
}
