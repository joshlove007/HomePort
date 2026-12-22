using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace HomePort.Data.Migrations;

/// <inheritdoc />
public partial class _20261222204412_AddPlanClientRefAndIdentityHeaders : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        // Existing apps keep today's behaviour: they go on telling the app who's signed in.
        migrationBuilder.AddColumn<bool>(
            name: "SendIdentityHeaders",
            table: "GatedApps",
            type: "INTEGER",
            nullable: false,
            defaultValue: true);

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
            name: "SendIdentityHeaders",
            table: "GatedApps");

        migrationBuilder.DropColumn(
            name: "ClientRef",
            table: "AgentPlans");
    }
}
