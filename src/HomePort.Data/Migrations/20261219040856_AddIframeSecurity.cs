using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace HomePort.Data.Migrations;

/// <inheritdoc />
public partial class _20261219040856_AddIframeSecurity : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<string>(
            name: "IframeAllow",
            table: "Tabs",
            type: "TEXT",
            maxLength: 1000,
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "IframeReferrerPolicy",
            table: "Tabs",
            type: "TEXT",
            maxLength: 40,
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "IframeSandbox",
            table: "Tabs",
            type: "TEXT",
            maxLength: 1000,
            nullable: true);

        migrationBuilder.AddColumn<int>(
            name: "IframeSecurity",
            table: "Tabs",
            type: "INTEGER",
            nullable: false,
            defaultValue: 1); // Existing tabs become Recommended (the owner's decision); 0 is Compatible, so the model sets no default.
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn(
            name: "IframeAllow",
            table: "Tabs");

        migrationBuilder.DropColumn(
            name: "IframeReferrerPolicy",
            table: "Tabs");

        migrationBuilder.DropColumn(
            name: "IframeSandbox",
            table: "Tabs");

        migrationBuilder.DropColumn(
            name: "IframeSecurity",
            table: "Tabs");
    }
}
