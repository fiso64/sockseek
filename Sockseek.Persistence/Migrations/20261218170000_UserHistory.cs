using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Sockseek.Persistence.Migrations;

[DbContext(typeof(SockseekDbContext))]
[Migration("20261218170000_UserHistory")]
public sealed class UserHistory : Migration
{
    // Usernames are Soulseek identities, compared exactly.
    protected override void Up(MigrationBuilder migration)
        => migration.Sql("""
            CREATE TABLE user_history (
                username TEXT NOT NULL PRIMARY KEY,
                opened_at_utc INTEGER NOT NULL
            ) WITHOUT ROWID;
            CREATE INDEX ix_user_history_opened ON user_history(opened_at_utc);
            """);

    protected override void Down(MigrationBuilder migration)
        => migration.Sql("DROP TABLE user_history;");
}
