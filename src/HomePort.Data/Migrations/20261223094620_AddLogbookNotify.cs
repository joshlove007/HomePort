using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace HomePort.Data.Migrations;

/// <inheritdoc />
public partial class _20261223094620_AddLogbookNotify : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<DateTime>(
            name: "Notified",
            table: "LogbookEntries",
            type: "TEXT",
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "Notify",
            table: "LogbookEntries",
            type: "TEXT",
            maxLength: 10,
            nullable: false,
            defaultValue: "None");

        migrationBuilder.CreateIndex(
            name: "IX_LogbookEntries_Notify",
            table: "LogbookEntries",
            column: "Notify");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropIndex(
            name: "IX_LogbookEntries_Notify",
            table: "LogbookEntries");

        migrationBuilder.DropColumn(
            name: "Notified",
            table: "LogbookEntries");

        migrationBuilder.DropColumn(
            name: "Notify",
            table: "LogbookEntries");
    }
}
