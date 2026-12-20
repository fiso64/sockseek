using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Sockseek.Persistence.Migrations;

[DbContext(typeof(SockseekDbContext))]
[Migration("20261220120000_WishlistNotes")]
public sealed class WishlistNotes : Migration
{
    protected override void Up(MigrationBuilder migration)
        => migration.Sql("ALTER TABLE wishlists ADD COLUMN notes TEXT NOT NULL DEFAULT '';");

    protected override void Down(MigrationBuilder migration)
        => migration.Sql("ALTER TABLE wishlists DROP COLUMN notes;");
}
