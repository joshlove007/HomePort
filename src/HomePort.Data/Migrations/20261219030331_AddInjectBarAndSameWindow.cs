using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace HomePort.Data.Migrations;

/// <inheritdoc />
public partial class _20261219030331_AddInjectBarAndSameWindow : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<bool>(
            name: "SameWindow",
            table: "Tabs",
            type: "INTEGER",
            nullable: false,
            defaultValue: false);

        migrationBuilder.AddColumn<bool>(
            name: "InjectBar",
            table: "GatedApps",
            type: "INTEGER",
            nullable: false,
            defaultValue: false);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn(
            name: "SameWindow",
            table: "Tabs");

        migrationBuilder.DropColumn(
            name: "InjectBar",
            table: "GatedApps");
    }
}
