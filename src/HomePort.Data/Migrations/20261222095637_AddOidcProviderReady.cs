using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace HomePort.Data.Migrations;

/// <inheritdoc />
public partial class _20261222095637_AddOidcProviderReady : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<Guid>(
            name: "DirectoryObjectId",
            table: "Users",
            type: "TEXT",
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "Acr",
            table: "Sessions",
            type: "TEXT",
            maxLength: 200,
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "Amr",
            table: "Sessions",
            type: "TEXT",
            maxLength: 200,
            nullable: true);

        migrationBuilder.AddColumn<DateTime>(
            name: "AuthTime",
            table: "Sessions",
            type: "TEXT",
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "IdTokenHint",
            table: "Sessions",
            type: "TEXT",
            nullable: true);

        migrationBuilder.AddColumn<DateTime>(
            name: "ProviderCheckedAt",
            table: "Sessions",
            type: "TEXT",
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "ProviderSid",
            table: "Sessions",
            type: "TEXT",
            maxLength: 200,
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "SecondFactor",
            table: "Sessions",
            type: "TEXT",
            maxLength: 20,
            nullable: true);

        migrationBuilder.CreateIndex(
            name: "IX_Users_DirectoryObjectId",
            table: "Users",
            column: "DirectoryObjectId",
            unique: true);

        migrationBuilder.CreateIndex(
            name: "IX_Sessions_ProviderSid",
            table: "Sessions",
            column: "ProviderSid");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropIndex(
            name: "IX_Users_DirectoryObjectId",
            table: "Users");

        migrationBuilder.DropIndex(
            name: "IX_Sessions_ProviderSid",
            table: "Sessions");

        migrationBuilder.DropColumn(
            name: "DirectoryObjectId",
            table: "Users");

        migrationBuilder.DropColumn(
            name: "Acr",
            table: "Sessions");

        migrationBuilder.DropColumn(
            name: "Amr",
            table: "Sessions");

        migrationBuilder.DropColumn(
            name: "AuthTime",
            table: "Sessions");

        migrationBuilder.DropColumn(
            name: "IdTokenHint",
            table: "Sessions");

        migrationBuilder.DropColumn(
            name: "ProviderCheckedAt",
            table: "Sessions");

        migrationBuilder.DropColumn(
            name: "ProviderSid",
            table: "Sessions");

        migrationBuilder.DropColumn(
            name: "SecondFactor",
            table: "Sessions");
    }
}
