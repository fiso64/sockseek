using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Sockseek.Persistence.Migrations;

[DbContext(typeof(SockseekDbContext))]
[Migration("20261224230000_WishlistMemberEdits")]
public sealed class WishlistMemberEdits : Migration
{
    protected override void Up(MigrationBuilder migration)
        => migration.Sql("ALTER TABLE wishlist_items ADD COLUMN edit_json TEXT NULL;");

    protected override void Down(MigrationBuilder migration)
        => migration.Sql("ALTER TABLE wishlist_items DROP COLUMN edit_json;");
}
