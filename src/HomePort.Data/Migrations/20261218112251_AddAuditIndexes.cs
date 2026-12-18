using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace HomePort.Data.Migrations;

/// <inheritdoc />
public partial class _20261218112251_AddAuditIndexes : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateIndex(
            name: "IX_AuditLog_Action_Time",
            table: "AuditLog",
            columns: new[] { "Action", "Time" });

        migrationBuilder.CreateIndex(
            name: "IX_AuditLog_UserId_Time",
            table: "AuditLog",
            columns: new[] { "UserId", "Time" });
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropIndex(
            name: "IX_AuditLog_Action_Time",
            table: "AuditLog");

        migrationBuilder.DropIndex(
            name: "IX_AuditLog_UserId_Time",
            table: "AuditLog");
    }
}
