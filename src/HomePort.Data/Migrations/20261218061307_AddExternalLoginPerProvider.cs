using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace HomePort.Data.Migrations;

/// <inheritdoc />
public partial class _20261218061307_AddExternalLoginPerProvider : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropIndex(
            name: "IX_ExternalLogins_UserId",
            table: "ExternalLogins");

        migrationBuilder.CreateIndex(
            name: "IX_ExternalLogins_UserId_Provider",
            table: "ExternalLogins",
            columns: new[] { "UserId", "Provider" },
            unique: true);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropIndex(
            name: "IX_ExternalLogins_UserId_Provider",
            table: "ExternalLogins");

        migrationBuilder.CreateIndex(
            name: "IX_ExternalLogins_UserId",
            table: "ExternalLogins",
            column: "UserId");
    }
}
