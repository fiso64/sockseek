using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Sockseek.Persistence.Migrations;

[DbContext(typeof(SockseekDbContext))]
[Migration("20261221130000_WishlistInputTypeNames")]
public sealed class WishlistInputTypeNames : Migration
{
    // Input types are stored under the names the API uses. Conditions no longer skip jobs.
    protected override void Up(MigrationBuilder migration)
        => migration.Sql("""
            UPDATE wishlist_items SET request_json = replace(request_json, '"InputType":"soulseek-link"', '"InputType":"SoulseekLink"')
            WHERE instr(request_json, '"InputType":"soulseek-link"') > 0;
            UPDATE jobs SET skip_reason = 'Manual' WHERE skip_reason = 'Filtered';
            """);

    protected override void Down(MigrationBuilder migration)
        => migration.Sql("""
            UPDATE wishlist_items SET request_json = replace(request_json, '"InputType":"SoulseekLink"', '"InputType":"soulseek-link"');
            """);
}
