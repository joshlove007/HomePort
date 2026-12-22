using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace HomePort.Data.Migrations;

/// <inheritdoc />
public partial class _20261222214812_ShareRiggingPlans : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<string>(
            name: "SharedOwner",
            table: "AgentPlans",
            type: "TEXT",
            maxLength: 20,
            nullable: true);

        // Plans Rigging's tokens made before this are shared too. Should two of them already use one clientRef, only one
        // of those is shared, so the index below can be made.
        migrationBuilder.Sql("""
            UPDATE "AgentPlans" SET "SharedOwner" = 'rigging'
            WHERE "CreatedByTokenId" IN (SELECT "Id" FROM "ApiTokens" WHERE "OwnerScope" = 'rigging' AND "Kind" <> 'agent')
              AND NOT EXISTS (
                SELECT 1 FROM "AgentPlans" AS "Other"
                WHERE "Other"."ClientRef" = "AgentPlans"."ClientRef" AND "Other"."Id" < "AgentPlans"."Id"
                  AND "Other"."CreatedByTokenId" IN (SELECT "Id" FROM "ApiTokens" WHERE "OwnerScope" = 'rigging' AND "Kind" <> 'agent'));
            """);

        migrationBuilder.CreateIndex(
            name: "IX_AgentPlans_SharedOwner",
            table: "AgentPlans",
            column: "SharedOwner");

        migrationBuilder.CreateIndex(
            name: "IX_AgentPlans_SharedOwner_ClientRef",
            table: "AgentPlans",
            columns: new[] { "SharedOwner", "ClientRef" },
            unique: true,
            filter: "\"SharedOwner\" IS NOT NULL AND \"ClientRef\" IS NOT NULL");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropIndex(
            name: "IX_AgentPlans_SharedOwner",
            table: "AgentPlans");

        migrationBuilder.DropIndex(
            name: "IX_AgentPlans_SharedOwner_ClientRef",
            table: "AgentPlans");

        migrationBuilder.DropColumn(
            name: "SharedOwner",
            table: "AgentPlans");
    }
}
