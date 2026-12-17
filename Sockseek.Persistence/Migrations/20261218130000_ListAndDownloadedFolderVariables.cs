using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Sockseek.Persistence.Migrations;

[DbContext(typeof(SockseekDbContext))]
[Migration("20261218130000_ListAndDownloadedFolderVariables")]
public sealed class ListAndDownloadedFolderVariables : Migration
{
    private static readonly (string Old, string New)[] Renames =
        [("default-folder", "list-folder"), ("item-folder", "downloaded-folder")];

    // Name formats and on-complete commands name these variables in retained settings,
    // wishlist options and job payloads. A variable name always follows '{', '|' or ')'
    // in a format, and none of these is escaped in JSON, so text replacement reaches
    // every depth without touching other text.
    protected override void Up(MigrationBuilder migration)
    {
        foreach (var (table, column) in new[]
            { ("submission_specifications", "specification_json"), ("wishlists", "options_json"), ("jobs", "payload_json") })
        {
            string value = column;
            foreach (var (old, renamed) in Renames)
                foreach (char before in "{|)")
                    value = $"replace({value}, '{before}{old}', '{before}{renamed}')";
            migration.Sql($"""
                UPDATE {table} SET {column} = {value}
                WHERE instr({column}, 'default-folder') > 0 OR instr({column}, 'item-folder') > 0;
                """);
        }
    }

    protected override void Down(MigrationBuilder migration) { }
}
