using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Sockseek.Persistence.Migrations;

[DbContext(typeof(SockseekDbContext))]
[Migration("20261212120000_TransferDailyRollups")]
public sealed class TransferDailyRollups : Migration
{
    // The rollups are a cache of closed UTC days, rebuilt from the transfer
    // tables by maintenance. A later migration that changes what they hold, or
    // rewrites the rows they summarize, empties them and resets the marker to 0.
    protected override void Up(MigrationBuilder migration)
        => migration.Sql("""
            CREATE TABLE transfer_rollup_state (
                id INTEGER NOT NULL PRIMARY KEY CHECK (id = 1),
                rolled_up_before_utc INTEGER NOT NULL
            );
            INSERT INTO transfer_rollup_state(id, rolled_up_before_utc) VALUES (1, 0);
            CREATE TABLE transfer_daily_peers (
                day_utc INTEGER NOT NULL,
                direction TEXT NOT NULL,
                username TEXT NOT NULL,
                bytes INTEGER NOT NULL,
                successful_files INTEGER NOT NULL,
                PRIMARY KEY (day_utc, direction, username)
            ) WITHOUT ROWID;
            CREATE TABLE transfer_daily_content (
                day_utc INTEGER NOT NULL,
                content TEXT NOT NULL,
                username TEXT NOT NULL,
                downloads INTEGER NOT NULL,
                PRIMARY KEY (day_utc, content, username)
            ) WITHOUT ROWID;
            CREATE TABLE transfer_daily_errors (
                day_utc INTEGER NOT NULL,
                reason TEXT NOT NULL,
                failures INTEGER NOT NULL,
                last_seen_utc INTEGER NOT NULL,
                PRIMARY KEY (day_utc, reason)
            ) WITHOUT ROWID;
            CREATE INDEX IX_transfer_attempts_failed_completed_at_utc
                ON transfer_attempts (completed_at_utc) WHERE state = 'Failed';
            """);

    protected override void Down(MigrationBuilder migration)
        => migration.Sql("""
            DROP INDEX IX_transfer_attempts_failed_completed_at_utc;
            DROP TABLE transfer_daily_errors;
            DROP TABLE transfer_daily_content;
            DROP TABLE transfer_daily_peers;
            DROP TABLE transfer_rollup_state;
            """);
}
