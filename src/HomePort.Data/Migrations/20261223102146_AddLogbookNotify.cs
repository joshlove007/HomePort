using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace HomePort.Data.Migrations;

/// <inheritdoc />
public partial class _20261223102146_AddLogbookNotify : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<long>(
            name: "CountedIn",
            table: "LogbookEntries",
            type: "INTEGER",
            nullable: true);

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
            name: "IX_LogbookEntries_CountedIn",
            table: "LogbookEntries",
            column: "CountedIn");

        migrationBuilder.CreateIndex(
            name: "IX_LogbookEntries_Notify",
            table: "LogbookEntries",
            column: "Notify");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropIndex(
            name: "IX_LogbookEntries_CountedIn",
            table: "LogbookEntries");

        migrationBuilder.DropIndex(
            name: "IX_LogbookEntries_Notify",
            table: "LogbookEntries");

        migrationBuilder.DropColumn(
            name: "CountedIn",
            table: "LogbookEntries");

        migrationBuilder.DropColumn(
            name: "Notified",
            table: "LogbookEntries");

        migrationBuilder.DropColumn(
            name: "Notify",
            table: "LogbookEntries");
    }
}
