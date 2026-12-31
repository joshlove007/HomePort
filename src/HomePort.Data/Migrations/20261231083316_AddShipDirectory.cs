using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace HomePort.Data.Migrations;

/// <inheritdoc />
public partial class _20261231083316_AddShipDirectory : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<bool>(
            name: "IsLocalAccount",
            table: "Users",
            type: "INTEGER",
            nullable: false,
            defaultValue: false);

        migrationBuilder.CreateTable(
            name: "ShipAccounts",
            columns: table => new
            {
                UserId = table.Column<int>(type: "INTEGER", nullable: false),
                ShipId = table.Column<Guid>(type: "TEXT", nullable: true),
                Added = table.Column<bool>(type: "INTEGER", nullable: false, defaultValue: false),
                BeforeGroupId = table.Column<int>(type: "INTEGER", nullable: true),
                BeforeDisabled = table.Column<bool>(type: "INTEGER", nullable: true),
                BeforeUsername = table.Column<string>(type: "TEXT", maxLength: 100, nullable: true),
                BeforeDisplayName = table.Column<string>(type: "TEXT", maxLength: 200, nullable: true),
                BeforeEmail = table.Column<string>(type: "TEXT", maxLength: 254, nullable: true),
                BlockedReason = table.Column<string>(type: "TEXT", maxLength: 20, nullable: true),
                LastLossAt = table.Column<DateTime>(type: "TEXT", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_ShipAccounts", x => x.UserId);
                table.ForeignKey(
                    name: "FK_ShipAccounts_Users_UserId",
                    column: x => x.UserId,
                    principalTable: "Users",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "ShipGroupMembers",
            columns: table => new
            {
                GroupId = table.Column<Guid>(type: "TEXT", nullable: false),
                MemberId = table.Column<Guid>(type: "TEXT", nullable: false),
                IsGroup = table.Column<bool>(type: "INTEGER", nullable: false, defaultValue: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_ShipGroupMembers", x => new { x.GroupId, x.MemberId });
            });

        migrationBuilder.CreateTable(
            name: "ShipGroups",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "TEXT", nullable: false),
                Name = table.Column<string>(type: "TEXT", maxLength: 320, nullable: true),
                Hidden = table.Column<bool>(type: "INTEGER", nullable: false, defaultValue: false),
                MissingSince = table.Column<DateTime>(type: "TEXT", nullable: true),
                RemovedReason = table.Column<string>(type: "TEXT", maxLength: 20, nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_ShipGroups", x => x.Id);
            });

        migrationBuilder.CreateTable(
            name: "ShipPeople",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "TEXT", nullable: false),
                Username = table.Column<string>(type: "TEXT", maxLength: 320, nullable: false),
                DisplayName = table.Column<string>(type: "TEXT", maxLength: 320, nullable: true),
                Email = table.Column<string>(type: "TEXT", maxLength: 320, nullable: true),
                Enabled = table.Column<bool>(type: "INTEGER", nullable: false, defaultValue: false),
                Locked = table.Column<bool>(type: "INTEGER", nullable: false, defaultValue: false),
                ChangedAt = table.Column<DateTime>(type: "TEXT", nullable: true),
                MissingSince = table.Column<DateTime>(type: "TEXT", nullable: true),
                RemovedReason = table.Column<string>(type: "TEXT", maxLength: 20, nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_ShipPeople", x => x.Id);
            });

        migrationBuilder.CreateIndex(
            name: "IX_ShipAccounts_ShipId",
            table: "ShipAccounts",
            column: "ShipId",
            unique: true);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "ShipAccounts");

        migrationBuilder.DropTable(
            name: "ShipGroupMembers");

        migrationBuilder.DropTable(
            name: "ShipGroups");

        migrationBuilder.DropTable(
            name: "ShipPeople");

        migrationBuilder.DropColumn(
            name: "IsLocalAccount",
            table: "Users");
    }
}
