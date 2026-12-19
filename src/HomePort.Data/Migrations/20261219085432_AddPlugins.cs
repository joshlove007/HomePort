using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace HomePort.Data.Migrations;

/// <inheritdoc />
public partial class _20261219085432_AddPlugins : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "ChatMessages",
            columns: table => new
            {
                Id = table.Column<long>(type: "INTEGER", nullable: false)
                    .Annotation("Sqlite:Autoincrement", true),
                Time = table.Column<DateTime>(type: "TEXT", nullable: false),
                UserId = table.Column<int>(type: "INTEGER", nullable: true),
                Username = table.Column<string>(type: "TEXT", maxLength: 100, nullable: false),
                Text = table.Column<string>(type: "TEXT", maxLength: 2000, nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_ChatMessages", x => x.Id);
            });

        migrationBuilder.CreateTable(
            name: "HealthCheckResults",
            columns: table => new
            {
                Id = table.Column<long>(type: "INTEGER", nullable: false)
                    .Annotation("Sqlite:Autoincrement", true),
                Time = table.Column<DateTime>(type: "TEXT", nullable: false),
                Uuid = table.Column<string>(type: "TEXT", maxLength: 100, nullable: false),
                Name = table.Column<string>(type: "TEXT", maxLength: 100, nullable: false),
                Up = table.Column<bool>(type: "INTEGER", nullable: false),
                Detail = table.Column<string>(type: "TEXT", maxLength: 200, nullable: false),
                Pinged = table.Column<bool>(type: "INTEGER", nullable: false),
                DurationMs = table.Column<int>(type: "INTEGER", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_HealthCheckResults", x => x.Id);
            });

        migrationBuilder.CreateTable(
            name: "Invites",
            columns: table => new
            {
                Id = table.Column<int>(type: "INTEGER", nullable: false)
                    .Annotation("Sqlite:Autoincrement", true),
                CodeHash = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                Name = table.Column<string>(type: "TEXT", maxLength: 100, nullable: true),
                Email = table.Column<string>(type: "TEXT", maxLength: 254, nullable: true),
                GroupId = table.Column<int>(type: "INTEGER", nullable: false),
                MaxUses = table.Column<int>(type: "INTEGER", nullable: false),
                UseCount = table.Column<int>(type: "INTEGER", nullable: false),
                Created = table.Column<DateTime>(type: "TEXT", nullable: false),
                Expires = table.Column<DateTime>(type: "TEXT", nullable: true),
                CreatedByUserId = table.Column<int>(type: "INTEGER", nullable: true),
                CreatedByName = table.Column<string>(type: "TEXT", maxLength: 100, nullable: true),
                LastUsed = table.Column<DateTime>(type: "TEXT", nullable: true),
                LastUsedBy = table.Column<string>(type: "TEXT", maxLength: 100, nullable: true),
                Type = table.Column<string>(type: "TEXT", maxLength: 20, nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_Invites", x => x.Id);
            });

        migrationBuilder.CreateIndex(
            name: "IX_ChatMessages_Time",
            table: "ChatMessages",
            column: "Time");

        migrationBuilder.CreateIndex(
            name: "IX_ChatMessages_UserId",
            table: "ChatMessages",
            column: "UserId");

        migrationBuilder.CreateIndex(
            name: "IX_HealthCheckResults_Uuid_Time",
            table: "HealthCheckResults",
            columns: new[] { "Uuid", "Time" });

        migrationBuilder.CreateIndex(
            name: "IX_Invites_CodeHash",
            table: "Invites",
            column: "CodeHash",
            unique: true);

        migrationBuilder.CreateIndex(
            name: "IX_Invites_CreatedByUserId",
            table: "Invites",
            column: "CreatedByUserId");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "ChatMessages");

        migrationBuilder.DropTable(
            name: "HealthCheckResults");

        migrationBuilder.DropTable(
            name: "Invites");
    }
}
