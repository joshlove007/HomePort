using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace HomePort.Data.Migrations;

/// <inheritdoc />
public partial class _20261219220900_AddAlertDeliveryTargets : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<Guid>(
            name: "AlertId",
            table: "SecurityAlertDeliveries",
            type: "TEXT",
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "Target",
            table: "SecurityAlertDeliveries",
            type: "TEXT",
            maxLength: 40,
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "SessionId",
            table: "AuditLog",
            type: "TEXT",
            maxLength: 64,
            nullable: true);

        migrationBuilder.CreateIndex(
            name: "IX_SecurityAlertDeliveries_AlertId",
            table: "SecurityAlertDeliveries",
            column: "AlertId");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropIndex(
            name: "IX_SecurityAlertDeliveries_AlertId",
            table: "SecurityAlertDeliveries");

        migrationBuilder.DropColumn(
            name: "AlertId",
            table: "SecurityAlertDeliveries");

        migrationBuilder.DropColumn(
            name: "Target",
            table: "SecurityAlertDeliveries");

        migrationBuilder.DropColumn(
            name: "SessionId",
            table: "AuditLog");
    }
}
