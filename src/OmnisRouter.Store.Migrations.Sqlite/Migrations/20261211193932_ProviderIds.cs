using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace OmnisRouter.Store.Migrations.Sqlite.Migrations
{
    /// <inheritdoc />
    public partial class ProviderIds : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AlterColumn<string>(
                name: "Provider",
                table: "Usages",
                type: "TEXT",
                maxLength: 32,
                nullable: false,
                oldClrType: typeof(int),
                oldType: "INTEGER");

            migrationBuilder.AlterColumn<string>(
                name: "PinnedProvider",
                table: "SessionPins",
                type: "TEXT",
                maxLength: 32,
                nullable: false,
                oldClrType: typeof(int),
                oldType: "INTEGER");

            migrationBuilder.AlterColumn<string>(
                name: "Provider",
                table: "ProviderKeys",
                type: "TEXT",
                maxLength: 32,
                nullable: false,
                oldClrType: typeof(int),
                oldType: "INTEGER");

            migrationBuilder.AlterColumn<string>(
                name: "ChosenProvider",
                table: "DecisionLogEntries",
                type: "TEXT",
                maxLength: 32,
                nullable: false,
                oldClrType: typeof(int),
                oldType: "INTEGER");

            foreach (var (table, column) in new[]
                     {
                         ("DecisionLogEntries", "ChosenProvider"),
                         ("ProviderKeys", "Provider"),
                         ("SessionPins", "PinnedProvider"),
                         ("Usages", "Provider"),
                     })
            {
                migrationBuilder.Sql(
                    $"UPDATE \"{table}\" SET \"{column}\" = CASE \"{column}\" " +
                    "WHEN '0' THEN 'anthropic' WHEN '1' THEN 'openai' WHEN '2' THEN 'gemini' WHEN '3' THEN 'openrouter' " +
                    $"ELSE \"{column}\" END;");
            }
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            foreach (var (table, column) in new[]
                     {
                         ("DecisionLogEntries", "ChosenProvider"),
                         ("ProviderKeys", "Provider"),
                         ("SessionPins", "PinnedProvider"),
                         ("Usages", "Provider"),
                     })
            {
                migrationBuilder.Sql(
                    $"UPDATE \"{table}\" SET \"{column}\" = CASE \"{column}\" " +
                    "WHEN 'anthropic' THEN '0' WHEN 'openai' THEN '1' WHEN 'gemini' THEN '2' WHEN 'openrouter' THEN '3' " +
                    // A rollback maps any non-built-in provider id to 0 (anthropic), so it is only safe
                    // before user-added providers exist.
                    "ELSE '0' END;");
            }

            migrationBuilder.AlterColumn<int>(
                name: "Provider",
                table: "Usages",
                type: "INTEGER",
                nullable: false,
                oldClrType: typeof(string),
                oldType: "TEXT",
                oldMaxLength: 32);

            migrationBuilder.AlterColumn<int>(
                name: "PinnedProvider",
                table: "SessionPins",
                type: "INTEGER",
                nullable: false,
                oldClrType: typeof(string),
                oldType: "TEXT",
                oldMaxLength: 32);

            migrationBuilder.AlterColumn<int>(
                name: "Provider",
                table: "ProviderKeys",
                type: "INTEGER",
                nullable: false,
                oldClrType: typeof(string),
                oldType: "TEXT",
                oldMaxLength: 32);

            migrationBuilder.AlterColumn<int>(
                name: "ChosenProvider",
                table: "DecisionLogEntries",
                type: "INTEGER",
                nullable: false,
                oldClrType: typeof(string),
                oldType: "TEXT",
                oldMaxLength: 32);
        }
    }
}
