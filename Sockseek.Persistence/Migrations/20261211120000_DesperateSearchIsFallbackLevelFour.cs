using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Sockseek.Persistence.Migrations;

[DbContext(typeof(SockseekDbContext))]
[Migration("20261211120000_DesperateSearchIsFallbackLevelFour")]
public sealed class DesperateSearchIsFallbackLevelFour : Migration
{
    // Fallback level 3 became the wildcard searches, and the desperate searches
    // moved to level 4. Retained settings are JSON strings inside the
    // specification, with quotes escaped either as \" or as \u0022.
    protected override void Up(MigrationBuilder migration)
    {
        foreach (string quote in new[] { "\\\"", "\\u0022" })
        {
            string name = quote + "fallbackLevel" + quote + ":";
            migration.Sql($"""
                UPDATE submission_specifications
                SET specification_json = replace(specification_json, '{name}3,', '{name}4,')
                WHERE instr(specification_json, '{name}3,') > 0;
                """);
        }
    }

    protected override void Down(MigrationBuilder migration) { }
}
