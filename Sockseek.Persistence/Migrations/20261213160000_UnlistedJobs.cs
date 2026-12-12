using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Sockseek.Persistence.Migrations;

[DbContext(typeof(SockseekDbContext))]
[Migration("20261213160000_UnlistedJobs")]
public sealed class UnlistedJobs : Migration
{
    // The results a search-only wishlist already holds leave the search history with the new runs.
    // Jobs store their IDs in upper case, wishlist items in lower case.
    protected override void Up(MigrationBuilder migration)
        => migration.Sql("""
            ALTER TABLE jobs ADD COLUMN unlisted INTEGER NOT NULL DEFAULT 0;
            UPDATE jobs SET unlisted = 1 WHERE kind = 'Search' AND submission_id IN (
                SELECT upper(item.submission_id) FROM wishlist_items item
                JOIN wishlists wishlist ON wishlist.id = item.wishlist_id
                WHERE wishlist.on_found = 'SearchOnly' AND item.submission_id IS NOT NULL);
            """);

    protected override void Down(MigrationBuilder migration)
        => migration.Sql("ALTER TABLE jobs DROP COLUMN unlisted;");
}
