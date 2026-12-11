using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace OmnisRouter.Store.Migrations.Sqlite.Migrations
{
    /// <inheritdoc />
    public partial class ModelSlotMapping : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "FallbackTrail",
                table: "DecisionLogEntries",
                type: "TEXT",
                maxLength: 1000,
                nullable: true);

            migrationBuilder.AddColumn<decimal>(
                name: "MappedSavingUsd",
                table: "DecisionLogEntries",
                type: "decimal(18,8)",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "RequestedModel",
                table: "DecisionLogEntries",
                type: "TEXT",
                maxLength: 200,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "Selection",
                table: "DecisionLogEntries",
                type: "TEXT",
                maxLength: 16,
                nullable: true);

            migrationBuilder.CreateTable(
                name: "ProviderModels",
                columns: table => new
                {
                    TenantId = table.Column<string>(type: "TEXT", nullable: false),
                    ProviderId = table.Column<string>(type: "TEXT", maxLength: 32, nullable: false),
                    ModelId = table.Column<string>(type: "TEXT", maxLength: 200, nullable: false),
                    InputUsdPerMTok = table.Column<decimal>(type: "decimal(18,6)", nullable: true),
                    OutputUsdPerMTok = table.Column<decimal>(type: "decimal(18,6)", nullable: true),
                    Capabilities = table.Column<int>(type: "INTEGER", nullable: true),
                    Source = table.Column<string>(type: "TEXT", maxLength: 16, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ProviderModels", x => new { x.TenantId, x.ProviderId, x.ModelId });
                });

            migrationBuilder.CreateTable(
                name: "Providers",
                columns: table => new
                {
                    TenantId = table.Column<string>(type: "TEXT", nullable: false),
                    Id = table.Column<string>(type: "TEXT", maxLength: 32, nullable: false),
                    Kind = table.Column<string>(type: "TEXT", maxLength: 32, nullable: false),
                    DisplayName = table.Column<string>(type: "TEXT", maxLength: 100, nullable: false),
                    BaseUrl = table.Column<string>(type: "TEXT", maxLength: 500, nullable: false),
                    PresetId = table.Column<string>(type: "TEXT", maxLength: 32, nullable: true),
                    Auth = table.Column<string>(type: "TEXT", maxLength: 16, nullable: false),
                    Capabilities = table.Column<int>(type: "INTEGER", nullable: false),
                    FirstByteTimeoutSeconds = table.Column<int>(type: "INTEGER", nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Providers", x => new { x.TenantId, x.Id });
                });

            migrationBuilder.CreateTable(
                name: "SlotMapEntries",
                columns: table => new
                {
                    TenantId = table.Column<string>(type: "TEXT", nullable: false),
                    Slot = table.Column<string>(type: "TEXT", maxLength: 16, nullable: false),
                    Position = table.Column<int>(type: "INTEGER", nullable: false),
                    ProviderId = table.Column<string>(type: "TEXT", maxLength: 32, nullable: false),
                    ModelId = table.Column<string>(type: "TEXT", maxLength: 200, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_SlotMapEntries", x => new { x.TenantId, x.Slot, x.Position });
                });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "ProviderModels");

            migrationBuilder.DropTable(
                name: "Providers");

            migrationBuilder.DropTable(
                name: "SlotMapEntries");

            migrationBuilder.DropColumn(
                name: "FallbackTrail",
                table: "DecisionLogEntries");

            migrationBuilder.DropColumn(
                name: "MappedSavingUsd",
                table: "DecisionLogEntries");

            migrationBuilder.DropColumn(
                name: "RequestedModel",
                table: "DecisionLogEntries");

            migrationBuilder.DropColumn(
                name: "Selection",
                table: "DecisionLogEntries");
        }
    }
}
