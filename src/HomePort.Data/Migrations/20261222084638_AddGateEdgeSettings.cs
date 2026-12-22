using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace HomePort.Data.Migrations;

/// <inheritdoc />
public partial class _20261222084638_AddGateEdgeSettings : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<int>(
            name: "ActivityTimeoutSeconds",
            table: "GatedApps",
            type: "INTEGER",
            nullable: false,
            // Existing apps keep the 100 seconds the gate always used.
            defaultValue: 100);

        migrationBuilder.AddColumn<int>(
            name: "ConnectTimeoutSeconds",
            table: "GatedApps",
            type: "INTEGER",
            nullable: true);

        migrationBuilder.AddColumn<int>(
            name: "MaxRequestBodyMegabytes",
            table: "GatedApps",
            type: "INTEGER",
            nullable: true);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn(
            name: "ActivityTimeoutSeconds",
            table: "GatedApps");

        migrationBuilder.DropColumn(
            name: "ConnectTimeoutSeconds",
            table: "GatedApps");

        migrationBuilder.DropColumn(
            name: "MaxRequestBodyMegabytes",
            table: "GatedApps");
    }
}
