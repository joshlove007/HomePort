using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace HomePort.Data.Migrations;

/// <inheritdoc />
public partial class _20261218234202_AddUserIdentityAttributes : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<string>(
            name: "DisplayName",
            table: "Users",
            type: "TEXT",
            maxLength: 200,
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "OtherEmails",
            table: "Users",
            type: "TEXT",
            maxLength: 4000,
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "PrincipalName",
            table: "Users",
            type: "TEXT",
            maxLength: 254,
            nullable: true,
            collation: "NOCASE");

        migrationBuilder.AddColumn<bool>(
            name: "IdentifiersVouched",
            table: "ExternalLogins",
            type: "INTEGER",
            nullable: false,
            defaultValue: false);

        migrationBuilder.CreateIndex(
            name: "IX_Users_PrincipalName",
            table: "Users",
            column: "PrincipalName",
            unique: true);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropIndex(
            name: "IX_Users_PrincipalName",
            table: "Users");

        migrationBuilder.DropColumn(
            name: "DisplayName",
            table: "Users");

        migrationBuilder.DropColumn(
            name: "OtherEmails",
            table: "Users");

        migrationBuilder.DropColumn(
            name: "PrincipalName",
            table: "Users");

        migrationBuilder.DropColumn(
            name: "IdentifiersVouched",
            table: "ExternalLogins");
    }
}
