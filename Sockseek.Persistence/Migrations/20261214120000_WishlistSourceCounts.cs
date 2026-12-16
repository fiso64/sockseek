using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Sockseek.Persistence.Migrations;

[DbContext(typeof(SockseekDbContext))]
[Migration("20261214120000_WishlistSourceCounts")]
public sealed class WishlistSourceCounts : Migration
{
    // A playlist or list file counts as the songs and albums its last read listed, not as one item.
    protected override void Up(MigrationBuilder migration)
        => migration.Sql("""
            ALTER TABLE wishlist_items ADD COLUMN member_count INTEGER NOT NULL DEFAULT 0;
            ALTER TABLE wishlist_items ADD COLUMN missing_count INTEGER NOT NULL DEFAULT 0;
            """);

    protected override void Down(MigrationBuilder migration)
        => migration.Sql("""
            ALTER TABLE wishlist_items DROP COLUMN missing_count;
            ALTER TABLE wishlist_items DROP COLUMN member_count;
            """);
}
