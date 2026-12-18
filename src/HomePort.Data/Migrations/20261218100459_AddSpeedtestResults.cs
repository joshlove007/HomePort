using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace HomePort.Data.Migrations;

/// <inheritdoc />
public partial class _20261218100459_AddSpeedtestResults : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "SpeedtestResults",
            columns: table => new
            {
                Id = table.Column<long>(type: "INTEGER", nullable: false)
                    .Annotation("Sqlite:Autoincrement", true),
                Time = table.Column<DateTime>(type: "TEXT", nullable: false),
                UserId = table.Column<int>(type: "INTEGER", nullable: true),
                Username = table.Column<string>(type: "TEXT", maxLength: 100, nullable: true),
                ClientNetwork = table.Column<string>(type: "TEXT", maxLength: 64, nullable: true),
                DownloadMbps = table.Column<double>(type: "REAL", nullable: false),
                UploadMbps = table.Column<double>(type: "REAL", nullable: false),
                PingMs = table.Column<double>(type: "REAL", nullable: false),
                JitterMs = table.Column<double>(type: "REAL", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_SpeedtestResults", x => x.Id);
            });

        migrationBuilder.CreateIndex(
            name: "IX_SpeedtestResults_UserId",
            table: "SpeedtestResults",
            column: "UserId");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "SpeedtestResults");
    }
}
