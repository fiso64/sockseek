using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Sockseek.Persistence.Migrations;

[DbContext(typeof(SockseekDbContext))]
[Migration("20261213150000_WishlistSearchOnly")]
public sealed class WishlistSearchOnly : Migration
{
    protected override void Up(MigrationBuilder migration)
        => migration.Sql("UPDATE wishlists SET on_found = 'SearchOnly' WHERE on_found = 'Collect';");

    protected override void Down(MigrationBuilder migration)
        => migration.Sql("UPDATE wishlists SET on_found = 'Collect' WHERE on_found = 'SearchOnly';");
}
