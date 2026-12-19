using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace HomePort.Data.Migrations;

/// <inheritdoc />
public partial class _20261219202424_AddSecurityAlerts : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "KnownDevices",
            columns: table => new
            {
                Id = table.Column<long>(type: "INTEGER", nullable: false)
                    .Annotation("Sqlite:Autoincrement", true),
                UserId = table.Column<int>(type: "INTEGER", nullable: false),
                Key = table.Column<string>(type: "TEXT", maxLength: 200, nullable: false),
                FirstSeen = table.Column<DateTime>(type: "TEXT", nullable: false),
                LastSeen = table.Column<DateTime>(type: "TEXT", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_KnownDevices", x => x.Id);
                table.ForeignKey(
                    name: "FK_KnownDevices_Users_UserId",
                    column: x => x.UserId,
                    principalTable: "Users",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "SecurityAlertDeliveries",
            columns: table => new
            {
                Id = table.Column<long>(type: "INTEGER", nullable: false)
                    .Annotation("Sqlite:Autoincrement", true),
                Time = table.Column<DateTime>(type: "TEXT", nullable: false),
                Event = table.Column<string>(type: "TEXT", maxLength: 30, nullable: false),
                Title = table.Column<string>(type: "TEXT", maxLength: 200, nullable: false),
                Channel = table.Column<string>(type: "TEXT", maxLength: 20, nullable: false),
                Delivered = table.Column<bool>(type: "INTEGER", nullable: false),
                Attempts = table.Column<int>(type: "INTEGER", nullable: false),
                Detail = table.Column<string>(type: "TEXT", maxLength: 200, nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_SecurityAlertDeliveries", x => x.Id);
            });

        migrationBuilder.CreateIndex(
            name: "IX_KnownDevices_UserId_Key",
            table: "KnownDevices",
            columns: new[] { "UserId", "Key" },
            unique: true);

        migrationBuilder.CreateIndex(
            name: "IX_SecurityAlertDeliveries_Time",
            table: "SecurityAlertDeliveries",
            column: "Time");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "KnownDevices");

        migrationBuilder.DropTable(
            name: "SecurityAlertDeliveries");
    }
}
