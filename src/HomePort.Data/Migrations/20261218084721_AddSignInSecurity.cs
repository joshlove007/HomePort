using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace HomePort.Data.Migrations;

/// <inheritdoc />
public partial class _20261218084721_AddSignInSecurity : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<bool>(
            name: "IdentifiersTrusted",
            table: "Users",
            type: "INTEGER",
            nullable: false,
            defaultValue: false);

        migrationBuilder.AddColumn<string>(
            name: "SecurityStamp",
            table: "Users",
            type: "TEXT",
            maxLength: 64,
            nullable: false,
            defaultValue: "");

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

        // Existing accounts need their own random stamp, and accounts whose identifiers came from the directory or an
        // import stay eligible for automatic SSO linking as before.
        migrationBuilder.Sql("UPDATE Users SET SecurityStamp = lower(hex(randomblob(16))) WHERE SecurityStamp = '';");
        migrationBuilder.Sql("UPDATE Users SET IdentifiersTrusted = 1 WHERE AuthSource IN ('ldap', 'import');");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn(
            name: "IdentifiersTrusted",
            table: "Users");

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
