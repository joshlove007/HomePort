using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace HomePort.Data.Migrations;

/// <inheritdoc />
public partial class _20261223102518_AddLogbookRotation : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<byte[]>(
            name: "PreviousKey",
            table: "LogbookSources",
            type: "BLOB",
            nullable: true);

        migrationBuilder.AddColumn<DateTime>(
            name: "PreviousKeyRetires",
            table: "LogbookSources",
            type: "TEXT",
            nullable: true);

        migrationBuilder.AddColumn<byte[]>(
            name: "RotationHash",
            table: "LogbookSources",
            type: "BLOB",
            nullable: true);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn(
            name: "PreviousKey",
            table: "LogbookSources");

        migrationBuilder.DropColumn(
            name: "PreviousKeyRetires",
            table: "LogbookSources");

        migrationBuilder.DropColumn(
            name: "RotationHash",
            table: "LogbookSources");
    }
}
