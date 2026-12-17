using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Sockseek.Persistence.Migrations;

[DbContext(typeof(SockseekDbContext))]
[Migration("20261218120000_UploadedAlbumFolders")]
public sealed class UploadedAlbumFolders : Migration
{
    // Uploaded folders now count a disc folder as part of its album: the daily
    // summaries are rebuilt from the transfers, which retention keeps as long.
    protected override void Up(MigrationBuilder migration)
        => migration.Sql("UPDATE transfer_rollup_state SET rolled_up_before_utc = 0 WHERE id = 1;");

    protected override void Down(MigrationBuilder migration)
        => migration.Sql("UPDATE transfer_rollup_state SET rolled_up_before_utc = 0 WHERE id = 1;");
}
