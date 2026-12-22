using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace HomePort.Data.Migrations;

/// <inheritdoc />
public partial class _20261222043143_AddGatedAppBarAndAddresses : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropIndex(
            name: "IX_GatedApps_Host",
            table: "GatedApps");

        migrationBuilder.AddColumn<bool>(
            name: "BarOverlapsPage",
            table: "GatedApps",
            type: "INTEGER",
            nullable: false,
            defaultValue: false);

        migrationBuilder.AddColumn<int>(
            name: "BarStyle",
            table: "GatedApps",
            type: "INTEGER",
            nullable: false,
            defaultValue: 0);

        migrationBuilder.AddColumn<string>(
            name: "PathPrefix",
            table: "GatedApps",
            type: "TEXT",
            maxLength: 100,
            nullable: true);

        migrationBuilder.AddColumn<bool>(
            name: "SameOriginConfirmed",
            table: "GatedApps",
            type: "INTEGER",
            nullable: false,
            defaultValue: false);

        migrationBuilder.AddColumn<bool>(
            name: "StripPathPrefix",
            table: "GatedApps",
            type: "INTEGER",
            nullable: false,
            defaultValue: false);

        migrationBuilder.AddColumn<int>(
            name: "TabId",
            table: "GatedApps",
            type: "INTEGER",
            nullable: true);

        migrationBuilder.CreateIndex(
            name: "IX_GatedApps_Host",
            table: "GatedApps",
            column: "Host",
            unique: true,
            filter: "\"PathPrefix\" IS NULL");

        migrationBuilder.CreateIndex(
            name: "IX_GatedApps_PathPrefix",
            table: "GatedApps",
            column: "PathPrefix",
            unique: true,
            filter: "\"PathPrefix\" IS NOT NULL");

        migrationBuilder.CreateIndex(
            name: "IX_GatedApps_TabId",
            table: "GatedApps",
            column: "TabId");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropIndex(
            name: "IX_GatedApps_Host",
            table: "GatedApps");

        migrationBuilder.DropIndex(
            name: "IX_GatedApps_PathPrefix",
            table: "GatedApps");

        migrationBuilder.DropIndex(
            name: "IX_GatedApps_TabId",
            table: "GatedApps");

        migrationBuilder.DropColumn(
            name: "BarOverlapsPage",
            table: "GatedApps");

        migrationBuilder.DropColumn(
            name: "BarStyle",
            table: "GatedApps");

        migrationBuilder.DropColumn(
            name: "PathPrefix",
            table: "GatedApps");

        migrationBuilder.DropColumn(
            name: "SameOriginConfirmed",
            table: "GatedApps");

        migrationBuilder.DropColumn(
            name: "StripPathPrefix",
            table: "GatedApps");

        migrationBuilder.DropColumn(
            name: "TabId",
            table: "GatedApps");

        migrationBuilder.CreateIndex(
            name: "IX_GatedApps_Host",
            table: "GatedApps",
            column: "Host",
            unique: true);
    }
}
