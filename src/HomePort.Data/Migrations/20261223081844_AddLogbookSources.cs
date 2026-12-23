using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace HomePort.Data.Migrations;

/// <inheritdoc />
public partial class _20261223081844_AddLogbookSources : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "LogbookKeys",
            columns: table => new
            {
                KeyId = table.Column<string>(type: "TEXT", maxLength: 22, nullable: false),
                SourceId = table.Column<int>(type: "INTEGER", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_LogbookKeys", x => x.KeyId);
            });

        migrationBuilder.CreateTable(
            name: "LogbookSources",
            columns: table => new
            {
                Id = table.Column<int>(type: "INTEGER", nullable: false)
                    .Annotation("Sqlite:Autoincrement", true),
                Source = table.Column<string>(type: "TEXT", maxLength: 60, nullable: false),
                Kind = table.Column<string>(type: "TEXT", maxLength: 16, nullable: false),
                Name = table.Column<string>(type: "TEXT", maxLength: 256, nullable: false),
                SourceUrl = table.Column<string>(type: "TEXT", maxLength: 256, nullable: false),
                TokenId = table.Column<int>(type: "INTEGER", nullable: true),
                State = table.Column<string>(type: "TEXT", maxLength: 10, nullable: false),
                RegisteredKey = table.Column<byte[]>(type: "BLOB", nullable: false),
                CurrentKey = table.Column<byte[]>(type: "BLOB", nullable: false),
                Generation = table.Column<int>(type: "INTEGER", nullable: false),
                Registered = table.Column<DateTime>(type: "TEXT", nullable: false),
                Approved = table.Column<DateTime>(type: "TEXT", nullable: true),
                LastHeard = table.Column<DateTime>(type: "TEXT", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_LogbookSources", x => x.Id);
                table.ForeignKey(
                    name: "FK_LogbookSources_ApiTokens_TokenId",
                    column: x => x.TokenId,
                    principalTable: "ApiTokens",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.SetNull);
            });

        migrationBuilder.CreateIndex(
            name: "IX_LogbookSources_Source",
            table: "LogbookSources",
            column: "Source");

        migrationBuilder.CreateIndex(
            name: "IX_LogbookSources_TokenId",
            table: "LogbookSources",
            column: "TokenId",
            unique: true);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "LogbookKeys");

        migrationBuilder.DropTable(
            name: "LogbookSources");
    }
}
