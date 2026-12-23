using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace HomePort.Data.Migrations;

/// <inheritdoc />
public partial class _20261223085725_AddSyncSkips : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "SyncSkips",
            columns: table => new
            {
                UserId = table.Column<int>(type: "INTEGER", nullable: false),
                Source = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                Field = table.Column<string>(type: "TEXT", maxLength: 32, nullable: false),
                Value = table.Column<string>(type: "TEXT", maxLength: 320, nullable: false),
                Time = table.Column<DateTime>(type: "TEXT", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_SyncSkips", x => new { x.UserId, x.Source, x.Field, x.Value });
                table.ForeignKey(
                    name: "FK_SyncSkips_Users_UserId",
                    column: x => x.UserId,
                    principalTable: "Users",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "SyncSkips");
    }
}
