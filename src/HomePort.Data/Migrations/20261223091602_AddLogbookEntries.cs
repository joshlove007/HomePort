using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace HomePort.Data.Migrations;

/// <inheritdoc />
public partial class _20261223091602_AddLogbookEntries : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<int>(
            name: "Queued",
            table: "LogbookSources",
            type: "INTEGER",
            nullable: true);

        migrationBuilder.CreateTable(
            name: "LogbookEntries",
            columns: table => new
            {
                Id = table.Column<long>(type: "INTEGER", nullable: false)
                    .Annotation("Sqlite:Autoincrement", true),
                Source = table.Column<string>(type: "TEXT", maxLength: 60, nullable: false),
                EventId = table.Column<string>(type: "TEXT", maxLength: 32, nullable: false),
                Type = table.Column<string>(type: "TEXT", maxLength: 120, nullable: false),
                Subject = table.Column<string>(type: "TEXT", maxLength: 256, nullable: true),
                Time = table.Column<DateTime>(type: "TEXT", nullable: false),
                Received = table.Column<DateTime>(type: "TEXT", nullable: false),
                Severity = table.Column<string>(type: "TEXT", maxLength: 7, nullable: false),
                DeliveredBySource = table.Column<bool>(type: "INTEGER", nullable: false),
                Critical = table.Column<string>(type: "TEXT", maxLength: 11, nullable: true),
                Body = table.Column<byte[]>(type: "BLOB", nullable: false),
                KeyId = table.Column<string>(type: "TEXT", maxLength: 22, nullable: false),
                Signature = table.Column<string>(type: "TEXT", maxLength: 86, nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_LogbookEntries", x => x.Id);
            });

        migrationBuilder.CreateTable(
            name: "LogbookHeartbeats",
            columns: table => new
            {
                Id = table.Column<long>(type: "INTEGER", nullable: false)
                    .Annotation("Sqlite:Autoincrement", true),
                Source = table.Column<string>(type: "TEXT", maxLength: 60, nullable: false),
                EventId = table.Column<string>(type: "TEXT", maxLength: 32, nullable: false),
                Until = table.Column<DateTime>(type: "TEXT", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_LogbookHeartbeats", x => x.Id);
            });

        migrationBuilder.CreateIndex(
            name: "IX_LogbookEntries_Received",
            table: "LogbookEntries",
            column: "Received");

        migrationBuilder.CreateIndex(
            name: "IX_LogbookEntries_Source_EventId",
            table: "LogbookEntries",
            columns: new[] { "Source", "EventId" },
            unique: true);

        migrationBuilder.CreateIndex(
            name: "IX_LogbookEntries_Source_Time",
            table: "LogbookEntries",
            columns: new[] { "Source", "Time" });

        migrationBuilder.CreateIndex(
            name: "IX_LogbookHeartbeats_Source_EventId",
            table: "LogbookHeartbeats",
            columns: new[] { "Source", "EventId" },
            unique: true);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "LogbookEntries");

        migrationBuilder.DropTable(
            name: "LogbookHeartbeats");

        migrationBuilder.DropColumn(
            name: "Queued",
            table: "LogbookSources");
    }
}
