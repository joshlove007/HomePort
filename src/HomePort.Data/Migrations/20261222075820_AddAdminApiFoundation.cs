using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace HomePort.Data.Migrations;

/// <inheritdoc />
public partial class _20261222075820_AddAdminApiFoundation : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<string>(
            name: "Owner",
            table: "Tabs",
            type: "TEXT",
            maxLength: 10,
            nullable: false,
            defaultValue: "homeport");

        migrationBuilder.AddColumn<string>(
            name: "OwnerRef",
            table: "Tabs",
            type: "TEXT",
            maxLength: 100,
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "Owner",
            table: "GatedApps",
            type: "TEXT",
            maxLength: 10,
            nullable: false,
            defaultValue: "homeport");

        migrationBuilder.AddColumn<string>(
            name: "OwnerRef",
            table: "GatedApps",
            type: "TEXT",
            maxLength: 100,
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "Via",
            table: "AuditLog",
            type: "TEXT",
            maxLength: 100,
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "AgentName",
            table: "ApiTokens",
            type: "TEXT",
            maxLength: 60,
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "AllowedNetworks",
            table: "ApiTokens",
            type: "TEXT",
            maxLength: 500,
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "Kind",
            table: "ApiTokens",
            type: "TEXT",
            maxLength: 10,
            nullable: false,
            defaultValue: "script");

        migrationBuilder.AddColumn<string>(
            name: "LastUsedFrom",
            table: "ApiTokens",
            type: "TEXT",
            maxLength: 45,
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "OwnerScope",
            table: "ApiTokens",
            type: "TEXT",
            maxLength: 10,
            nullable: true);

        migrationBuilder.CreateTable(
            name: "AgentPlans",
            columns: table => new
            {
                Id = table.Column<string>(type: "TEXT", maxLength: 40, nullable: false),
                Status = table.Column<string>(type: "TEXT", maxLength: 12, nullable: false),
                Hash = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                Text = table.Column<string>(type: "TEXT", nullable: true),
                Operations = table.Column<string>(type: "TEXT", nullable: true),
                Risk = table.Column<string>(type: "TEXT", maxLength: 10, nullable: false),
                PlanOnly = table.Column<bool>(type: "INTEGER", nullable: false),
                NeedsApproval = table.Column<bool>(type: "INTEGER", nullable: false),
                CreatedByUserId = table.Column<int>(type: "INTEGER", nullable: true),
                CreatedByTokenId = table.Column<int>(type: "INTEGER", nullable: true),
                CreatedVia = table.Column<string>(type: "TEXT", maxLength: 100, nullable: true),
                Created = table.Column<DateTime>(type: "TEXT", nullable: false),
                Expires = table.Column<DateTime>(type: "TEXT", nullable: false),
                ApprovedByUserId = table.Column<int>(type: "INTEGER", nullable: true),
                Approved = table.Column<DateTime>(type: "TEXT", nullable: true),
                Applied = table.Column<DateTime>(type: "TEXT", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_AgentPlans", x => x.Id);
            });

        migrationBuilder.CreateTable(
            name: "IdempotencyKeys",
            columns: table => new
            {
                Id = table.Column<long>(type: "INTEGER", nullable: false)
                    .Annotation("Sqlite:Autoincrement", true),
                Caller = table.Column<string>(type: "TEXT", maxLength: 40, nullable: false),
                Key = table.Column<string>(type: "TEXT", maxLength: 100, nullable: false),
                RequestHash = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                Status = table.Column<int>(type: "INTEGER", nullable: true),
                Body = table.Column<string>(type: "TEXT", nullable: true),
                ContentType = table.Column<string>(type: "TEXT", maxLength: 100, nullable: true),
                Location = table.Column<string>(type: "TEXT", maxLength: 500, nullable: true),
                ETag = table.Column<string>(type: "TEXT", maxLength: 100, nullable: true),
                Created = table.Column<DateTime>(type: "TEXT", nullable: false),
                Expires = table.Column<DateTime>(type: "TEXT", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_IdempotencyKeys", x => x.Id);
            });

        migrationBuilder.CreateIndex(
            name: "IX_Tabs_Owner_OwnerRef",
            table: "Tabs",
            columns: new[] { "Owner", "OwnerRef" });

        migrationBuilder.CreateIndex(
            name: "IX_GatedApps_Owner_OwnerRef",
            table: "GatedApps",
            columns: new[] { "Owner", "OwnerRef" });

        migrationBuilder.CreateIndex(
            name: "IX_AgentPlans_CreatedByTokenId",
            table: "AgentPlans",
            column: "CreatedByTokenId");

        migrationBuilder.CreateIndex(
            name: "IX_AgentPlans_Status_Expires",
            table: "AgentPlans",
            columns: new[] { "Status", "Expires" });

        migrationBuilder.CreateIndex(
            name: "IX_IdempotencyKeys_Caller_Key",
            table: "IdempotencyKeys",
            columns: new[] { "Caller", "Key" },
            unique: true);

        migrationBuilder.CreateIndex(
            name: "IX_IdempotencyKeys_Expires",
            table: "IdempotencyKeys",
            column: "Expires");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "AgentPlans");

        migrationBuilder.DropTable(
            name: "IdempotencyKeys");

        migrationBuilder.DropIndex(
            name: "IX_Tabs_Owner_OwnerRef",
            table: "Tabs");

        migrationBuilder.DropIndex(
            name: "IX_GatedApps_Owner_OwnerRef",
            table: "GatedApps");

        migrationBuilder.DropColumn(
            name: "Owner",
            table: "Tabs");

        migrationBuilder.DropColumn(
            name: "OwnerRef",
            table: "Tabs");

        migrationBuilder.DropColumn(
            name: "Owner",
            table: "GatedApps");

        migrationBuilder.DropColumn(
            name: "OwnerRef",
            table: "GatedApps");

        migrationBuilder.DropColumn(
            name: "Via",
            table: "AuditLog");

        migrationBuilder.DropColumn(
            name: "AgentName",
            table: "ApiTokens");

        migrationBuilder.DropColumn(
            name: "AllowedNetworks",
            table: "ApiTokens");

        migrationBuilder.DropColumn(
            name: "Kind",
            table: "ApiTokens");

        migrationBuilder.DropColumn(
            name: "LastUsedFrom",
            table: "ApiTokens");

        migrationBuilder.DropColumn(
            name: "OwnerScope",
            table: "ApiTokens");
    }
}
