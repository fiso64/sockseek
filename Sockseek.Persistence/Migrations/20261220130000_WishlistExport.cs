using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Sockseek.Persistence.Migrations;

[DbContext(typeof(SockseekDbContext))]
[Migration("20261220130000_WishlistExport")]
public sealed class WishlistExport : Migration
{
    protected override void Up(MigrationBuilder migration)
        => migration.Sql("ALTER TABLE wishlists ADD COLUMN export_path TEXT NULL;");

    protected override void Down(MigrationBuilder migration)
        => migration.Sql("ALTER TABLE wishlists DROP COLUMN export_path;");
}
