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
        // Path-mode apps share HomePort's own host, which the old unique Host index can't hold, and can't exist without
        // their prefix: give their tabs back the app's own address (as removing an app address does, whatever the port
        // HomePort's address has) and remove them.
        const string rest = """substr(lower("Tabs"."Url"), instr(lower("Tabs"."Url"), '://') + 3)""";
        const string beforeQuery = $"substr({rest} || '?', 1, instr({rest} || '?', '?') - 1)";
        // Host and path only (no query or fragment), with a slash added so there's always a path to take.
        const string hostAndPath = $"(substr({beforeQuery} || '#', 1, instr({beforeQuery} || '#', '#') - 1) || '/')";
        const string path = $"substr({hostAndPath}, instr({hostAndPath}, '/'))";
        // The tab's host is the app's, and its path is under the app's prefix at a whole segment (AppAddresses.PointsAt).
        const string pointsAtApp = $"""
            "GatedApps"."TabId" = "Tabs"."Id" AND "GatedApps"."PathPrefix" IS NOT NULL
              AND (lower("Tabs"."Url") LIKE '%://' || lower("GatedApps"."Host") || '/%' OR lower("Tabs"."Url") LIKE '%://' || lower("GatedApps"."Host") || ':%')
              AND substr({path}, 1, length("GatedApps"."PathPrefix")) = lower("GatedApps"."PathPrefix")
              AND substr({path}, length("GatedApps"."PathPrefix") + 1, 1) IN ('', '/')
            """;
        migrationBuilder.Sql($"""
            UPDATE "Tabs" SET "Url" = (SELECT "BackendUrl" FROM "GatedApps" WHERE {pointsAtApp})
            WHERE EXISTS (SELECT 1 FROM "GatedApps" WHERE {pointsAtApp});
            """);
        migrationBuilder.Sql("""DELETE FROM "GateHandshakeCodes" WHERE "AppId" IN (SELECT "Id" FROM "GatedApps" WHERE "PathPrefix" IS NOT NULL);""");
        migrationBuilder.Sql("""DELETE FROM "GatedApps" WHERE "PathPrefix" IS NOT NULL;""");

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
