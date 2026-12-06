using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Sockseek.Persistence.Migrations;

[DbContext(typeof(SockseekDbContext))]
[Migration("20261206120000_DesperateSearchIsFallbackLevelThree")]
public sealed class DesperateSearchIsFallbackLevelThree : Migration
{
    // Search settings had a separate desperateSearch flag that meant fallback
    // level 3; it is now written as the level. Retained settings are JSON strings
    // inside the specification, serialized with the flag directly before the
    // level, and their quotes are escaped either as \" or as \u0022.
    protected override void Up(MigrationBuilder migration)
    {
        foreach (string quote in new[] { "\\\"", "\\u0022" })
        {
            string Name(string name) => quote + name + quote + ":";
            string update = "specification_json";
            for (int level = 0; level <= 3; level++)
                update = $"replace({update}, '{Name("desperateSearch")}true,{Name("fallbackLevel")}{level}', '{Name("fallbackLevel")}3')";
            update = $"replace({update}, '{Name("desperateSearch")}false,', '')";
            migration.Sql($"""
                UPDATE submission_specifications SET specification_json = {update}
                WHERE instr(specification_json, '{Name("desperateSearch")}') > 0;
                """);
        }
    }

    protected override void Down(MigrationBuilder migration) { }
}
