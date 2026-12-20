using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace HomePort.Data.Migrations;

/// <inheritdoc />
public partial class _20261220003310_AddAnnouncements : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "Announcements",
            columns: table => new
            {
                Id = table.Column<int>(type: "INTEGER", nullable: false)
                    .Annotation("Sqlite:Autoincrement", true),
                Title = table.Column<string>(type: "TEXT", maxLength: 120, nullable: false),
                Text = table.Column<string>(type: "TEXT", maxLength: 2000, nullable: false),
                Severity = table.Column<string>(type: "TEXT", maxLength: 10, nullable: false),
                Starts = table.Column<DateTime>(type: "TEXT", nullable: true),
                Ends = table.Column<DateTime>(type: "TEXT", nullable: true),
                GroupIds = table.Column<string>(type: "TEXT", nullable: false),
                Public = table.Column<bool>(type: "INTEGER", nullable: false),
                Dismissible = table.Column<bool>(type: "INTEGER", nullable: false),
                Created = table.Column<DateTime>(type: "TEXT", nullable: false),
                Updated = table.Column<DateTime>(type: "TEXT", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_Announcements", x => x.Id);
            });

        migrationBuilder.CreateTable(
            name: "AnnouncementDismissals",
            columns: table => new
            {
                AnnouncementId = table.Column<int>(type: "INTEGER", nullable: false),
                UserId = table.Column<int>(type: "INTEGER", nullable: false),
                Time = table.Column<DateTime>(type: "TEXT", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_AnnouncementDismissals", x => new { x.AnnouncementId, x.UserId });
                table.ForeignKey(
                    name: "FK_AnnouncementDismissals_Announcements_AnnouncementId",
                    column: x => x.AnnouncementId,
                    principalTable: "Announcements",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
                table.ForeignKey(
                    name: "FK_AnnouncementDismissals_Users_UserId",
                    column: x => x.UserId,
                    principalTable: "Users",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateIndex(
            name: "IX_AnnouncementDismissals_UserId",
            table: "AnnouncementDismissals",
            column: "UserId");

        migrationBuilder.CreateIndex(
            name: "IX_Announcements_Ends",
            table: "Announcements",
            column: "Ends");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "AnnouncementDismissals");

        migrationBuilder.DropTable(
            name: "Announcements");
    }
}
