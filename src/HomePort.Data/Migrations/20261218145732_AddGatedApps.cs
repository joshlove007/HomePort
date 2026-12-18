using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace HomePort.Data.Migrations;

/// <inheritdoc />
public partial class _20261218145732_AddGatedApps : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "GatedApps",
            columns: table => new
            {
                Id = table.Column<int>(type: "INTEGER", nullable: false)
                    .Annotation("Sqlite:Autoincrement", true),
                Host = table.Column<string>(type: "TEXT", maxLength: 253, nullable: false),
                BackendUrl = table.Column<string>(type: "TEXT", maxLength: 2000, nullable: false),
                AllowLocalBackend = table.Column<bool>(type: "INTEGER", nullable: false),
                AcceptAnyCertificate = table.Column<bool>(type: "INTEGER", nullable: false),
                Mode = table.Column<string>(type: "TEXT", maxLength: 10, nullable: false),
                MinGroupId = table.Column<int>(type: "INTEGER", nullable: false),
                AllowedUserIds = table.Column<string>(type: "TEXT", nullable: false),
                AllowedGroupIds = table.Column<string>(type: "TEXT", nullable: false),
                LanCidrs = table.Column<string>(type: "TEXT", nullable: false),
                PathPrefixes = table.Column<string>(type: "TEXT", nullable: false),
                PreserveHost = table.Column<bool>(type: "INTEGER", nullable: false),
                PassPortalCookies = table.Column<bool>(type: "INTEGER", nullable: false),
                HostOnlyCookie = table.Column<bool>(type: "INTEGER", nullable: false),
                Enabled = table.Column<bool>(type: "INTEGER", nullable: false),
                Maintenance = table.Column<bool>(type: "INTEGER", nullable: false),
                MaintenanceMessage = table.Column<string>(type: "TEXT", maxLength: 500, nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_GatedApps", x => x.Id);
            });

        migrationBuilder.CreateTable(
            name: "GateHandshakeCodes",
            columns: table => new
            {
                Id = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                AppId = table.Column<int>(type: "INTEGER", nullable: false),
                SessionId = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                Expires = table.Column<DateTime>(type: "TEXT", nullable: false),
                Used = table.Column<bool>(type: "INTEGER", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_GateHandshakeCodes", x => x.Id);
            });

        migrationBuilder.CreateIndex(
            name: "IX_GatedApps_Host",
            table: "GatedApps",
            column: "Host",
            unique: true);

        migrationBuilder.CreateIndex(
            name: "IX_GateHandshakeCodes_Expires",
            table: "GateHandshakeCodes",
            column: "Expires");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "GatedApps");

        migrationBuilder.DropTable(
            name: "GateHandshakeCodes");
    }
}
