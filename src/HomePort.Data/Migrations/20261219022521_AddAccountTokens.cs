using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace HomePort.Data.Migrations;

/// <inheritdoc />
public partial class _20261219022521_AddAccountTokens : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "AccountTokens",
            columns: table => new
            {
                Id = table.Column<int>(type: "INTEGER", nullable: false)
                    .Annotation("Sqlite:Autoincrement", true),
                Purpose = table.Column<string>(type: "TEXT", maxLength: 20, nullable: false),
                TokenHash = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                UserId = table.Column<int>(type: "INTEGER", nullable: true),
                Email = table.Column<string>(type: "TEXT", maxLength: 254, nullable: false),
                SecurityStamp = table.Column<string>(type: "TEXT", maxLength: 64, nullable: true),
                Username = table.Column<string>(type: "TEXT", maxLength: 100, nullable: true),
                PasswordHash = table.Column<string>(type: "TEXT", maxLength: 500, nullable: true),
                Created = table.Column<DateTime>(type: "TEXT", nullable: false),
                Expires = table.Column<DateTime>(type: "TEXT", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_AccountTokens", x => x.Id);
                table.ForeignKey(
                    name: "FK_AccountTokens_Users_UserId",
                    column: x => x.UserId,
                    principalTable: "Users",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateIndex(
            name: "IX_AccountTokens_Expires",
            table: "AccountTokens",
            column: "Expires");

        migrationBuilder.CreateIndex(
            name: "IX_AccountTokens_TokenHash",
            table: "AccountTokens",
            column: "TokenHash",
            unique: true);

        migrationBuilder.CreateIndex(
            name: "IX_AccountTokens_UserId",
            table: "AccountTokens",
            column: "UserId");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "AccountTokens");
    }
}
