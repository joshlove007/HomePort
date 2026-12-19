using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace HomePort.Data.Migrations;

/// <inheritdoc />
public partial class _20261219020314_AddGateFraming : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<string>(
            name: "ExtraFrameAncestors",
            table: "GatedApps",
            type: "TEXT",
            nullable: false,
            defaultValue: "[]");

        migrationBuilder.AddColumn<bool>(
            name: "FixHttpRedirects",
            table: "GatedApps",
            type: "INTEGER",
            nullable: false,
            defaultValue: false);

        migrationBuilder.AddColumn<int>(
            name: "Framing",
            table: "GatedApps",
            type: "INTEGER",
            nullable: false,
            defaultValue: 0);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn(
            name: "ExtraFrameAncestors",
            table: "GatedApps");

        migrationBuilder.DropColumn(
            name: "FixHttpRedirects",
            table: "GatedApps");

        migrationBuilder.DropColumn(
            name: "Framing",
            table: "GatedApps");
    }
}
