using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace HomePort.Data.Migrations;

/// <inheritdoc />
public partial class _20261222125356_AddCategoryOwnerAndPlans : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<string>(
            name: "Owner",
            table: "Categories",
            type: "TEXT",
            maxLength: 10,
            nullable: false,
            defaultValue: "homeport");

        migrationBuilder.AddColumn<string>(
            name: "OwnerRef",
            table: "Categories",
            type: "TEXT",
            maxLength: 100,
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "Reason",
            table: "AgentPlans",
            type: "TEXT",
            maxLength: 500,
            nullable: true);

        migrationBuilder.CreateIndex(
            name: "IX_Categories_Owner_OwnerRef",
            table: "Categories",
            columns: new[] { "Owner", "OwnerRef" });
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropIndex(
            name: "IX_Categories_Owner_OwnerRef",
            table: "Categories");

        migrationBuilder.DropColumn(
            name: "Owner",
            table: "Categories");

        migrationBuilder.DropColumn(
            name: "OwnerRef",
            table: "Categories");

        migrationBuilder.DropColumn(
            name: "Reason",
            table: "AgentPlans");
    }
}
