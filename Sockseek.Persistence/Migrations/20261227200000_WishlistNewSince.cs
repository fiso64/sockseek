using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Sockseek.Persistence.Migrations;

// When a source was wanted for its new releases only was not kept. One that excludes more than it wants
// is taken for one, as the dialog did, and since the day it was added.
[DbContext(typeof(SockseekDbContext))]
[Migration("20261227200000_WishlistNewSince")]
public sealed class WishlistNewSince : Migration
{
    protected override void Up(MigrationBuilder migration)
        => migration.Sql("""
            ALTER TABLE wishlist_items ADD COLUMN new_since TEXT NULL;
            UPDATE wishlist_items SET new_since = date(added_at_utc / 1000, 'unixepoch', 'localtime')
            WHERE is_source <> 0 AND (new_only <> 0
                OR (SELECT sum(CASE WHEN m.excluded <> 0 THEN 1 ELSE -1 END) FROM wishlist_items m WHERE m.parent_id = wishlist_items.id) > 0);
            """);

    protected override void Down(MigrationBuilder migration)
        => migration.Sql("ALTER TABLE wishlist_items DROP COLUMN new_since;");
}
