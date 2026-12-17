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
                search_on_add INTEGER NOT NULL DEFAULT 1,
                options_json TEXT NOT NULL,
                created_at_utc INTEGER NOT NULL
            ) WITHOUT ROWID;
            -- A source's songs and albums are items under it (parent_id), told apart from one read to the
            -- next by member_key. request_json can hold a whole uploaded file: it is last, so reading the
            -- other columns skips it.
            CREATE TABLE wishlist_items (
                id TEXT NOT NULL PRIMARY KEY,
                wishlist_id TEXT NOT NULL REFERENCES wishlists(id) ON DELETE CASCADE,
                parent_id TEXT NULL REFERENCES wishlist_items(id) ON DELETE CASCADE,
                member_key TEXT NULL,
                position INTEGER NOT NULL DEFAULT 0,
                is_source INTEGER NOT NULL,
                new_only INTEGER NOT NULL DEFAULT 0,
                excluded INTEGER NOT NULL DEFAULT 0,
                state TEXT NOT NULL,
                has_news INTEGER NOT NULL DEFAULT 0,
                news_seen INTEGER NOT NULL DEFAULT 0,
                added_at_utc INTEGER NOT NULL,
                last_checked_at_utc INTEGER NULL,
                found_at_utc INTEGER NULL,
                job_id TEXT NULL,
                submission_id TEXT NULL,
                result_count INTEGER NOT NULL DEFAULT 0,
                title TEXT NULL,
                request_json TEXT NOT NULL
            ) WITHOUT ROWID;
            CREATE INDEX ix_wishlist_items_wishlist ON wishlist_items(wishlist_id, added_at_utc);
            CREATE INDEX ix_wishlist_items_counts ON wishlist_items(wishlist_id, state, has_news, news_seen);
            CREATE INDEX ix_wishlist_items_news ON wishlist_items(wishlist_id) WHERE has_news <> 0 AND news_seen = 0;
            CREATE INDEX ix_wishlist_items_job ON wishlist_items(job_id) WHERE job_id IS NOT NULL;
            CREATE INDEX ix_wishlist_items_submission ON wishlist_items(submission_id) WHERE submission_id IS NOT NULL;
            CREATE UNIQUE INDEX ix_wishlist_items_member ON wishlist_items(parent_id, member_key) WHERE parent_id IS NOT NULL;
            """);

    protected override void Down(MigrationBuilder migration)
        => migration.Sql("""
            DROP TABLE wishlist_items;
            DROP TABLE wishlists;
            """);
}
