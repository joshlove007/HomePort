using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace HomePort.Data.Migrations;

/// <inheritdoc />
public partial class _20261218083344_AddSignInSecurity : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<string>(
            name: "SecurityStamp",
            table: "Users",
            type: "TEXT",
            maxLength: 64,
            nullable: false,
            defaultValue: "");

        // Existing accounts need their own random stamp, not the empty default.
        migrationBuilder.Sql("UPDATE Users SET SecurityStamp = lower(hex(randomblob(16))) WHERE SecurityStamp = '';");

        migrationBuilder.AddColumn<long>(
            name: "TotpLastStep",
            table: "Users",
            type: "INTEGER",
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "TotpRecoveryCodes",
            table: "Users",
            type: "TEXT",
            maxLength: 1000,
            nullable: true);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn(
            name: "SecurityStamp",
            table: "Users");

        migrationBuilder.DropColumn(
            name: "TotpLastStep",
            table: "Users");

        migrationBuilder.DropColumn(
            name: "TotpRecoveryCodes",
            table: "Users");
    }
}
