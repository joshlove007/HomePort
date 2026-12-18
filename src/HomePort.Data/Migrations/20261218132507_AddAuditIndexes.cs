using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace HomePort.Data.Migrations;

/// <inheritdoc />
public partial class _20261218132507_AddAuditIndexes : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AlterColumn<string>(
            name: "Username",
            table: "AuditLog",
            type: "TEXT",
            maxLength: 100,
            nullable: true,
            collation: "NOCASE",
            oldClrType: typeof(string),
            oldType: "TEXT",
            oldMaxLength: 100,
            oldNullable: true);

        migrationBuilder.CreateIndex(
            name: "IX_AuditLog_Action_Time",
            table: "AuditLog",
            columns: new[] { "Action", "Time" });

        migrationBuilder.CreateIndex(
            name: "IX_AuditLog_UserId_Time",
            table: "AuditLog",
            columns: new[] { "UserId", "Time" });

        migrationBuilder.CreateIndex(
            name: "IX_AuditLog_Username_Time",
            table: "AuditLog",
            columns: new[] { "Username", "Time" });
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

        migrationBuilder.DropIndex(
            name: "IX_AuditLog_Username_Time",
            table: "AuditLog");

        migrationBuilder.AlterColumn<string>(
            name: "Username",
            table: "AuditLog",
            type: "TEXT",
            maxLength: 100,
            nullable: true,
            oldClrType: typeof(string),
            oldType: "TEXT",
            oldMaxLength: 100,
            oldNullable: true,
            oldCollation: "NOCASE");
    }
}
