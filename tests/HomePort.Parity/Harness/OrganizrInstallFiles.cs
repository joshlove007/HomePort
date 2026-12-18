using System.Globalization;
using System.Text;
using Microsoft.Data.Sqlite;

namespace HomePort.Parity;

/// <summary>
/// The files that turn a fresh Organizr container into an installed one, written from docs/spec/data-model.md (§2 config
/// format, §5 tables). The spec doesn't document the setup wizard's request, so the harness installs this way and adds
/// everything else through the API.
/// </summary>
public static class OrganizrInstallFiles
{
    public const string WebRoot = "/config/www/organizr";
    public const string ConfigFolder = WebRoot + "/data/config/";
    public const string ConfigPath = ConfigFolder + "config.php";
    public const string DatabaseFolder = WebRoot + "/db/";
    public const string DatabaseName = "parity.db";

    /// <summary><c>config.php</c>: <c>configVersion</c> first, then the keys sorted, strings in single quotes.</summary>
    public static string ConfigPhp(FakeInstall install, string version)
    {
        var settings = new SortedDictionary<string, string>(StringComparer.Ordinal)
        {
            ["dbLocation"] = DatabaseFolder,
            ["dbName"] = DatabaseName,
            ["driver"] = "sqlite3",
            ["license"] = "personal",
            ["organizrAPI"] = install.ApiKey,
            ["organizrHash"] = install.OrganizrHash,
            ["uuid"] = install.Uuid,
        };

        var text = new StringBuilder("<?php\nreturn [\n");
        text.Append(CultureInfo.InvariantCulture, $"\t'configVersion' => {PhpString(version)},\n");
        foreach (var (key, value) in settings)
        {
            text.Append(CultureInfo.InvariantCulture, $"\t{PhpString(key)} => {PhpString(value)},\n");
        }

        return text.Append("];\n").ToString();
    }

    /// <summary>A single-quoted PHP string: only <c>\</c> and <c>'</c> are escaped.</summary>
    public static string PhpString(string value) => "'" + value.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("'", "\\'", StringComparison.Ordinal) + "'";

    /// <summary>The tables with what a fresh install holds: the built-in groups, "Unsorted" and the internal tabs. No users.</summary>
    public static void CreateDatabase(string path)
    {
        var connectionString = new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString();
        using var connection = new SqliteConnection(connectionString);
        connection.Open();
        Execute(connection, """
            CREATE TABLE users (id INTEGER PRIMARY KEY AUTOINCREMENT, username TEXT UNIQUE, password TEXT, email TEXT,
                plex_token TEXT, "group" TEXT, group_id INTEGER, locked INTEGER, image TEXT, register_date DATETIME,
                auth_service TEXT DEFAULT 'internal');
            CREATE TABLE groups (id INTEGER PRIMARY KEY AUTOINCREMENT, "group" TEXT UNIQUE, group_id INTEGER, image TEXT,
                "default" INTEGER);
            CREATE TABLE categories (id INTEGER PRIMARY KEY AUTOINCREMENT, "order" INTEGER, category TEXT UNIQUE,
                category_id INTEGER, image TEXT, "default" INTEGER);
            CREATE TABLE tabs (id INTEGER PRIMARY KEY AUTOINCREMENT, "order" INTEGER, category_id INTEGER, name TEXT, url TEXT,
                url_local TEXT, "default" INTEGER, enabled INTEGER, group_id INTEGER, group_id_max INTEGER DEFAULT 0,
                add_to_admin INTEGER DEFAULT 0, image TEXT, type INTEGER, splash INTEGER, ping INTEGER, ping_url TEXT,
                timeout INTEGER, timeout_ms INTEGER, preload INTEGER);
            CREATE TABLE tokens (id INTEGER PRIMARY KEY AUTOINCREMENT, token TEXT UNIQUE, user_id INTEGER, browser TEXT, ip TEXT,
                created DATETIME, expires DATETIME);
            CREATE TABLE options (id INTEGER PRIMARY KEY AUTOINCREMENT, name TEXT UNIQUE, value TEXT);
            """);

        foreach (var group in FakeInstall.BuiltInGroups)
        {
            Execute(connection, """INSERT INTO groups ("group", group_id, image, "default") VALUES ($name, $level, $image, $default)""",
                ("$name", group.Name), ("$level", group.GroupId), ("$image", group.Image), ("$default", group.IsDefault ? 1 : 0));
        }

        var unsorted = FakeInstall.Unsorted;
        Execute(connection, """INSERT INTO categories ("order", category, category_id, image, "default") VALUES ($order, $name, $id, $image, 1)""",
            ("$order", unsorted.Order), ("$name", unsorted.Name), ("$id", unsorted.CategoryId), ("$image", unsorted.Image));

        foreach (var tab in FakeInstall.BuiltInTabs)
        {
            Execute(connection, """
                INSERT INTO tabs ("order", category_id, name, url, "default", enabled, group_id, group_id_max, add_to_admin, image,
                    type, splash, ping, timeout, timeout_ms, preload)
                VALUES ($order, $category, $name, $url, 0, $enabled, $group, 0, 0, $image, $type, 0, 0, 0, 0, 0)
                """,
                ("$order", tab.Order), ("$category", tab.CategoryId), ("$name", tab.Name), ("$url", tab.Url),
                ("$enabled", tab.Enabled ? 1 : 0), ("$group", tab.GroupId), ("$image", tab.Image), ("$type", (int)tab.Type));
        }
    }

    private static void Execute(SqliteConnection connection, string sql, params (string Name, object Value)[] parameters)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        foreach (var (name, value) in parameters)
        {
            command.Parameters.AddWithValue(name, value);
        }

        command.ExecuteNonQuery();
    }
}
