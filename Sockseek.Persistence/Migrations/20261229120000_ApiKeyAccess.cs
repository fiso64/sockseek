using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Sockseek.Persistence.Migrations;

[DbContext(typeof(SockseekDbContext))]
[Migration("20261229120000_ApiKeyAccess")]
public sealed class ApiKeyAccess : Migration
{
    protected override void Up(MigrationBuilder migration)
        => migration.Sql("ALTER TABLE api_keys ADD COLUMN access TEXT NOT NULL DEFAULT 'Full';");

    // An older version would give every key full access.
    protected override void Down(MigrationBuilder migration)
        => migration.Sql("DELETE FROM api_keys WHERE access <> 'Full'; ALTER TABLE api_keys DROP COLUMN access;");
}
