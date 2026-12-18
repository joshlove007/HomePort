using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

#pragma warning disable CA1814 // Prefer jagged arrays over multidimensional

namespace HomePort.Data.Migrations;

/// <inheritdoc />
public partial class _20261218044324_Initial : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "AuditLog",
            columns: table => new
            {
                Id = table.Column<long>(type: "INTEGER", nullable: false)
                    .Annotation("Sqlite:Autoincrement", true),
                Time = table.Column<DateTime>(type: "TEXT", nullable: false),
                UserId = table.Column<int>(type: "INTEGER", nullable: true),
                Username = table.Column<string>(type: "TEXT", maxLength: 100, nullable: true),
                Action = table.Column<string>(type: "TEXT", maxLength: 100, nullable: false),
                Detail = table.Column<string>(type: "TEXT", maxLength: 2000, nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_AuditLog", x => x.Id);
            });

        migrationBuilder.CreateTable(
            name: "BookmarkCategories",
            columns: table => new
            {
                Id = table.Column<int>(type: "INTEGER", nullable: false)
                    .Annotation("Sqlite:Autoincrement", true),
                CategoryId = table.Column<int>(type: "INTEGER", nullable: false),
                Name = table.Column<string>(type: "TEXT", maxLength: 50, nullable: false, collation: "NOCASE"),
                Order = table.Column<int>(type: "INTEGER", nullable: false),
                IsDefault = table.Column<bool>(type: "INTEGER", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_BookmarkCategories", x => x.Id);
            });

        migrationBuilder.CreateTable(
            name: "Bookmarks",
            columns: table => new
            {
                Id = table.Column<int>(type: "INTEGER", nullable: false)
                    .Annotation("Sqlite:Autoincrement", true),
                Name = table.Column<string>(type: "TEXT", maxLength: 50, nullable: false),
                Url = table.Column<string>(type: "TEXT", maxLength: 2000, nullable: false),
                CategoryId = table.Column<int>(type: "INTEGER", nullable: false),
                Order = table.Column<int>(type: "INTEGER", nullable: false),
                Enabled = table.Column<bool>(type: "INTEGER", nullable: false),
                GroupId = table.Column<int>(type: "INTEGER", nullable: false),
                Image = table.Column<string>(type: "TEXT", maxLength: 1000, nullable: true),
                BackgroundColor = table.Column<string>(type: "TEXT", maxLength: 50, nullable: true),
                TextColor = table.Column<string>(type: "TEXT", maxLength: 50, nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_Bookmarks", x => x.Id);
            });

        migrationBuilder.CreateTable(
            name: "Categories",
            columns: table => new
            {
                Id = table.Column<int>(type: "INTEGER", nullable: false)
                    .Annotation("Sqlite:Autoincrement", true),
                CategoryId = table.Column<int>(type: "INTEGER", nullable: false),
                Name = table.Column<string>(type: "TEXT", maxLength: 50, nullable: false, collation: "NOCASE"),
                Order = table.Column<int>(type: "INTEGER", nullable: false),
                Image = table.Column<string>(type: "TEXT", maxLength: 1000, nullable: true),
                IsDefault = table.Column<bool>(type: "INTEGER", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_Categories", x => x.Id);
            });

        migrationBuilder.CreateTable(
            name: "Groups",
            columns: table => new
            {
                Id = table.Column<int>(type: "INTEGER", nullable: false),
                Name = table.Column<string>(type: "TEXT", maxLength: 50, nullable: false, collation: "NOCASE"),
                Image = table.Column<string>(type: "TEXT", maxLength: 1000, nullable: true),
                IsDefault = table.Column<bool>(type: "INTEGER", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_Groups", x => x.Id);
            });

        migrationBuilder.CreateTable(
            name: "HomepageItems",
            columns: table => new
            {
                Id = table.Column<int>(type: "INTEGER", nullable: false)
                    .Annotation("Sqlite:Autoincrement", true),
                Type = table.Column<string>(type: "TEXT", maxLength: 50, nullable: false),
                Enabled = table.Column<bool>(type: "INTEGER", nullable: false),
                Order = table.Column<int>(type: "INTEGER", nullable: false),
                RequiredGroupId = table.Column<int>(type: "INTEGER", nullable: false),
                SettingsJson = table.Column<string>(type: "TEXT", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_HomepageItems", x => x.Id);
            });

        migrationBuilder.CreateTable(
            name: "Secrets",
            columns: table => new
            {
                Name = table.Column<string>(type: "TEXT", maxLength: 200, nullable: false),
                ProtectedValue = table.Column<string>(type: "TEXT", nullable: false),
                Updated = table.Column<DateTime>(type: "TEXT", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_Secrets", x => x.Name);
            });

        migrationBuilder.CreateTable(
            name: "Settings",
            columns: table => new
            {
                Name = table.Column<string>(type: "TEXT", maxLength: 100, nullable: false),
                Json = table.Column<string>(type: "TEXT", nullable: false),
                Updated = table.Column<DateTime>(type: "TEXT", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_Settings", x => x.Name);
            });

        migrationBuilder.CreateTable(
            name: "Tabs",
            columns: table => new
            {
                Id = table.Column<int>(type: "INTEGER", nullable: false)
                    .Annotation("Sqlite:Autoincrement", true),
                Name = table.Column<string>(type: "TEXT", maxLength: 50, nullable: false, collation: "NOCASE"),
                Url = table.Column<string>(type: "TEXT", maxLength: 2000, nullable: true),
                LocalUrl = table.Column<string>(type: "TEXT", maxLength: 2000, nullable: true),
                CategoryId = table.Column<int>(type: "INTEGER", nullable: false),
                Type = table.Column<int>(type: "INTEGER", nullable: false),
                GroupId = table.Column<int>(type: "INTEGER", nullable: false),
                GroupIdMax = table.Column<int>(type: "INTEGER", nullable: false),
                AddToAdmin = table.Column<bool>(type: "INTEGER", nullable: false),
                Enabled = table.Column<bool>(type: "INTEGER", nullable: false),
                IsDefault = table.Column<bool>(type: "INTEGER", nullable: false),
                Order = table.Column<int>(type: "INTEGER", nullable: false),
                Image = table.Column<string>(type: "TEXT", maxLength: 1000, nullable: true),
                Splash = table.Column<bool>(type: "INTEGER", nullable: false),
                Ping = table.Column<bool>(type: "INTEGER", nullable: false),
                PingUrl = table.Column<string>(type: "TEXT", maxLength: 2000, nullable: true),
                Timeout = table.Column<int>(type: "INTEGER", nullable: false),
                TimeoutMs = table.Column<int>(type: "INTEGER", nullable: false),
                Preload = table.Column<bool>(type: "INTEGER", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_Tabs", x => x.Id);
            });

        migrationBuilder.CreateTable(
            name: "Users",
            columns: table => new
            {
                Id = table.Column<int>(type: "INTEGER", nullable: false)
                    .Annotation("Sqlite:Autoincrement", true),
                Username = table.Column<string>(type: "TEXT", maxLength: 100, nullable: false, collation: "NOCASE"),
                Email = table.Column<string>(type: "TEXT", maxLength: 254, nullable: true, collation: "NOCASE"),
                PasswordHash = table.Column<string>(type: "TEXT", maxLength: 500, nullable: true),
                GroupId = table.Column<int>(type: "INTEGER", nullable: false),
                Image = table.Column<string>(type: "TEXT", maxLength: 1000, nullable: true),
                Locked = table.Column<bool>(type: "INTEGER", nullable: false),
                Disabled = table.Column<bool>(type: "INTEGER", nullable: false),
                Created = table.Column<DateTime>(type: "TEXT", nullable: false),
                LastLogin = table.Column<DateTime>(type: "TEXT", nullable: true),
                AuthSource = table.Column<string>(type: "TEXT", maxLength: 50, nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_Users", x => x.Id);
            });

        migrationBuilder.CreateTable(
            name: "ExternalLogins",
            columns: table => new
            {
                Id = table.Column<int>(type: "INTEGER", nullable: false)
                    .Annotation("Sqlite:Autoincrement", true),
                Provider = table.Column<string>(type: "TEXT", maxLength: 100, nullable: false),
                Issuer = table.Column<string>(type: "TEXT", maxLength: 500, nullable: false),
                Subject = table.Column<string>(type: "TEXT", maxLength: 200, nullable: false),
                UserId = table.Column<int>(type: "INTEGER", nullable: false),
                Linked = table.Column<DateTime>(type: "TEXT", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_ExternalLogins", x => x.Id);
                table.ForeignKey(
                    name: "FK_ExternalLogins_Users_UserId",
                    column: x => x.UserId,
                    principalTable: "Users",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "Sessions",
            columns: table => new
            {
                Id = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                UserId = table.Column<int>(type: "INTEGER", nullable: false),
                Created = table.Column<DateTime>(type: "TEXT", nullable: false),
                Expires = table.Column<DateTime>(type: "TEXT", nullable: false),
                LastSeen = table.Column<DateTime>(type: "TEXT", nullable: false),
                IpAddress = table.Column<string>(type: "TEXT", maxLength: 64, nullable: true),
                UserAgent = table.Column<string>(type: "TEXT", maxLength: 500, nullable: true),
                Revoked = table.Column<bool>(type: "INTEGER", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_Sessions", x => x.Id);
                table.ForeignKey(
                    name: "FK_Sessions_Users_UserId",
                    column: x => x.UserId,
                    principalTable: "Users",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.InsertData(
            table: "Groups",
            columns: new[] { "Id", "Image", "IsDefault", "Name" },
            values: new object[,]
            {
                { 0, null, false, "Admin" },
                { 1, null, false, "Co-Admin" },
                { 2, null, false, "Super User" },
                { 3, null, false, "Power User" },
                { 4, null, true, "User" },
                { 999, null, false, "Guest" }
            });

        migrationBuilder.CreateIndex(
            name: "IX_AuditLog_Time",
            table: "AuditLog",
            column: "Time");

        migrationBuilder.CreateIndex(
            name: "IX_BookmarkCategories_CategoryId",
            table: "BookmarkCategories",
            column: "CategoryId",
            unique: true);

        migrationBuilder.CreateIndex(
            name: "IX_BookmarkCategories_Name",
            table: "BookmarkCategories",
            column: "Name",
            unique: true);

        migrationBuilder.CreateIndex(
            name: "IX_Categories_CategoryId",
            table: "Categories",
            column: "CategoryId",
            unique: true);

        migrationBuilder.CreateIndex(
            name: "IX_Categories_Name",
            table: "Categories",
            column: "Name",
            unique: true);

        migrationBuilder.CreateIndex(
            name: "IX_ExternalLogins_Provider_Issuer_Subject",
            table: "ExternalLogins",
            columns: new[] { "Provider", "Issuer", "Subject" },
            unique: true);

        migrationBuilder.CreateIndex(
            name: "IX_ExternalLogins_UserId",
            table: "ExternalLogins",
            column: "UserId");

        migrationBuilder.CreateIndex(
            name: "IX_Groups_Name",
            table: "Groups",
            column: "Name",
            unique: true);

        migrationBuilder.CreateIndex(
            name: "IX_Sessions_UserId",
            table: "Sessions",
            column: "UserId");

        migrationBuilder.CreateIndex(
            name: "IX_Tabs_Name",
            table: "Tabs",
            column: "Name",
            unique: true);

        migrationBuilder.CreateIndex(
            name: "IX_Users_Email",
            table: "Users",
            column: "Email");

        migrationBuilder.CreateIndex(
            name: "IX_Users_Username",
            table: "Users",
            column: "Username",
            unique: true);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "AuditLog");

        migrationBuilder.DropTable(
            name: "BookmarkCategories");

        migrationBuilder.DropTable(
            name: "Bookmarks");

        migrationBuilder.DropTable(
            name: "Categories");

        migrationBuilder.DropTable(
            name: "ExternalLogins");

        migrationBuilder.DropTable(
            name: "Groups");

        migrationBuilder.DropTable(
            name: "HomepageItems");

        migrationBuilder.DropTable(
            name: "Secrets");

        migrationBuilder.DropTable(
            name: "Sessions");

        migrationBuilder.DropTable(
            name: "Settings");

        migrationBuilder.DropTable(
            name: "Tabs");

        migrationBuilder.DropTable(
            name: "Users");
    }
}
