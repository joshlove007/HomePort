using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace HomePort.Data.Migrations;

/// <inheritdoc />
public partial class _20261222202346_AddPlanClientRef : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<string>(
            name: "ClientRef",
            table: "AgentPlans",
            type: "TEXT",
            maxLength: 100,
            nullable: true);

        migrationBuilder.CreateIndex(
            name: "IX_AgentPlans_CreatedByTokenId_ClientRef",
            table: "AgentPlans",
            columns: new[] { "CreatedByTokenId", "ClientRef" },
            unique: true,
            filter: "\"ClientRef\" IS NOT NULL");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropIndex(
            name: "IX_AgentPlans_CreatedByTokenId_ClientRef",
            table: "AgentPlans");

        migrationBuilder.DropColumn(
            name: "ClientRef",
            table: "AgentPlans");
    }
}
