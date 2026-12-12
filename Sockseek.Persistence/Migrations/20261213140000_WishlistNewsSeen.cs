using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Sockseek.Persistence.Migrations;

[DbContext(typeof(SockseekDbContext))]
[Migration("20261213140000_WishlistNewsSeen")]
public sealed class WishlistNewsSeen : Migration
{
    // Until now, opening a wishlist cleared has_news: what is still marked was not seen.
    protected override void Up(MigrationBuilder migration)
        => migration.Sql("ALTER TABLE wishlist_items ADD COLUMN news_seen INTEGER NOT NULL DEFAULT 0;");

    protected override void Down(MigrationBuilder migration)
        => migration.Sql("ALTER TABLE wishlist_items DROP COLUMN news_seen;");
}
