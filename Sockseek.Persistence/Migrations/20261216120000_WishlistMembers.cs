using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Sockseek.Persistence.Migrations;

[DbContext(typeof(SockseekDbContext))]
[Migration("20261216120000_WishlistMembers")]
public sealed class WishlistMembers : Migration
{
    // The songs and albums of a playlist, file or artist are items of their own under it, so each is
    // checked, shown and excluded like any other. A source's next read lists them; what it downloaded
    // before is then found on disk.
    protected override void Up(MigrationBuilder migration)
        => migration.Sql("""
            ALTER TABLE wishlist_items ADD COLUMN parent_id TEXT NULL REFERENCES wishlist_items(id) ON DELETE CASCADE;
            ALTER TABLE wishlist_items ADD COLUMN member_key TEXT NULL;
            ALTER TABLE wishlist_items ADD COLUMN excluded INTEGER NOT NULL DEFAULT 0;
            ALTER TABLE wishlist_items ADD COLUMN position INTEGER NOT NULL DEFAULT 0;
            ALTER TABLE wishlist_items ADD COLUMN title TEXT NULL;
            ALTER TABLE wishlist_items DROP COLUMN result_job_id;
            ALTER TABLE wishlist_items DROP COLUMN missing_count;
            ALTER TABLE wishlist_items DROP COLUMN member_count;
            CREATE UNIQUE INDEX ix_wishlist_items_member ON wishlist_items(parent_id, member_key) WHERE parent_id IS NOT NULL;
            UPDATE wishlist_items SET state = 'Waiting', last_checked_at_utc = NULL WHERE is_source <> 0;
            """);

    protected override void Down(MigrationBuilder migration)
        => migration.Sql("""
            DELETE FROM wishlist_items WHERE parent_id IS NOT NULL;
            DROP INDEX ix_wishlist_items_member;
            ALTER TABLE wishlist_items DROP COLUMN title;
            ALTER TABLE wishlist_items DROP COLUMN position;
            ALTER TABLE wishlist_items DROP COLUMN excluded;
            ALTER TABLE wishlist_items ADD COLUMN result_job_id TEXT NULL;
            ALTER TABLE wishlist_items DROP COLUMN member_key;
            ALTER TABLE wishlist_items DROP COLUMN parent_id;
            ALTER TABLE wishlist_items ADD COLUMN member_count INTEGER NOT NULL DEFAULT 0;
            ALTER TABLE wishlist_items ADD COLUMN missing_count INTEGER NOT NULL DEFAULT 0;
            """);
}
