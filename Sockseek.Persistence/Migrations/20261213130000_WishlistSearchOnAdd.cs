using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Sockseek.Persistence.Migrations;

[DbContext(typeof(SockseekDbContext))]
[Migration("20261213130000_WishlistSearchOnAdd")]
public sealed class WishlistSearchOnAdd : Migration
{
    protected override void Up(MigrationBuilder migration)
        => migration.Sql("ALTER TABLE wishlists ADD COLUMN search_on_add INTEGER NOT NULL DEFAULT 1;");

    protected override void Down(MigrationBuilder migration)
        => migration.Sql("ALTER TABLE wishlists DROP COLUMN search_on_add;");
}
