using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace OmnisRouter.Store.Migrations.Npgsql.Migrations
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
                type: "character varying(32)",
                maxLength: 32,
                nullable: false,
                oldClrType: typeof(int),
                oldType: "integer");

            migrationBuilder.AlterColumn<string>(
                name: "PinnedProvider",
                table: "SessionPins",
                type: "character varying(32)",
                maxLength: 32,
                nullable: false,
                oldClrType: typeof(int),
                oldType: "integer");

            migrationBuilder.AlterColumn<string>(
                name: "Provider",
                table: "ProviderKeys",
                type: "character varying(32)",
                maxLength: 32,
                nullable: false,
                oldClrType: typeof(int),
                oldType: "integer");

            migrationBuilder.AlterColumn<string>(
                name: "ChosenProvider",
                table: "DecisionLogEntries",
                type: "character varying(32)",
                maxLength: 32,
                nullable: false,
                oldClrType: typeof(int),
                oldType: "integer");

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

            // Postgres has no automatic varchar -> integer cast, so the rollback needs an explicit USING.
            foreach (var (table, column) in new[]
                     {
                         ("DecisionLogEntries", "ChosenProvider"),
                         ("ProviderKeys", "Provider"),
                         ("SessionPins", "PinnedProvider"),
                         ("Usages", "Provider"),
                     })
            {
                migrationBuilder.Sql(
                    $"ALTER TABLE \"{table}\" ALTER COLUMN \"{column}\" TYPE integer USING \"{column}\"::integer;");
            }
        }
    }
}
