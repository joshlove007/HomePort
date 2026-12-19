using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;

namespace HomePort.Tests;

/// <summary>
/// A small, made-up Organizr install laid out like the real thing (docs/spec/data-model.md §1 and §5): web root with
/// <c>data/config/config.php</c>, the database, one uploaded tab image and one synced avatar. No real data anywhere.
/// </summary>
public sealed class OrganizrFixture : IDisposable
{
    public const string OrganizrHash = "made-up-hash-for-tests";
    public const string BindPassword = "fake-bind-password";
    public const string BcryptHash = "$2y$10$abcdefghijklmnopqrstuvABCDEFGHIJKLMNOPQRSTUVWXYZ01234";
    public const string ImportedToken = "header.fake-unexpired-session.signature";

    private readonly TempDirectory _folder = new();

    public OrganizrFixture()
    {
        Directory.CreateDirectory(Path.Combine(WebRoot, "data", "config"));
        Directory.CreateDirectory(Path.Combine(WebRoot, "data", "userTabs"));
        Directory.CreateDirectory(Path.Combine(WebRoot, "plugins", "images", "userAvatars"));
        Directory.CreateDirectory(Path.Combine(WebRoot, "db"));
        File.WriteAllBytes(Path.Combine(WebRoot, "data", "userTabs", "myapp.png"), [0x89, 0x50, 0x4E, 0x47]);
        File.WriteAllBytes(Path.Combine(WebRoot, "plugins", "images", "userAvatars", "abc123.png"), [0x89, 0x50, 0x4E, 0x47]);
        File.WriteAllText(ConfigPath, Config(Encrypt(OrganizrHash, BindPassword)));
        CreateDatabase(DatabasePath);
    }

    public string WebRoot => Path.Combine(_folder.Path, "www", "organizr");

    public string ConfigPath => Path.Combine(WebRoot, "data", "config", "config.php");

    public string DatabasePath => Path.Combine(WebRoot, "db", "organizr.db");

    /// <summary>Organizr's encryption written straight from data-model.md §3, independently of the importer's code.</summary>
    public static string Encrypt(string organizrHash, string plaintext)
    {
        var hashBytes = Encoding.UTF8.GetBytes(organizrHash);
        var key = new byte[32];
        Array.Copy(hashBytes, key, Math.Min(32, hashBytes.Length));
        var iv = hashBytes.Length >= 16
            ? hashBytes[..16]
            : [.. hashBytes, .. Encoding.ASCII.GetBytes("0123456789abcdefghijklmnopqrstuvwxyz!@#$%^&*")[..(16 - hashBytes.Length)]];
        using var aes = Aes.Create();
        aes.Key = key;
        return Convert.ToBase64String(aes.EncryptCbc(Encoding.UTF8.GetBytes(plaintext), iv, PaddingMode.PKCS7));
    }

    private static string Config(string encryptedBindPassword) => $$"""
        <?php
        return [
        	'configVersion' => '2.1.5000',
        	'examplePluginToken' => 'fake-example-plugin-token',
        	'examplePluginURL' => 'http://plugin.example.test',
        	'authBackend' => 'ldap',
        	'authBackendHost' => 'ldap://dc1.example.test, ldaps://dc2.example.test',
        	'authType' => 'both',
        	'BOOKMARK-enabled' => true,
        	'homepageOrderplexrecent' => '3',
        	'homepagePlexAuth' => '4',
        	'homepagePlexEnabled' => 'true',
        	'installedPlugins' => [
        		'0' => 'x',
        	],
        	'ldapBindPassword' => '{{encryptedBindPassword}}',
        	'myPlugin' => [
        		'url' => 'https://plugin.example.test',
        		'auth' => ['api_key' => 'fake-nested-api-key'],
        	],
        	'oidcEntraClientSecret' => 'fake-entra-secret',
        	'oidcEntraEnabled' => true,
        	'organizrAPI' => 'fakeapikey0000000000',
        	'organizrHash' => '{{OrganizrHash}}',
        	'plexToken' => 'fake-plex-server-token',
        	'rememberMeDays' => '90',
        	'sonarrToken' => 'fake-sonarr-token',
        	'sonarrURL' => 'http://sonarr.example.test',
        	'title' => 'Test Portal',
        	'unifiPassword' => 'fake-never-encrypted',
        	'unsortedTabs' => 'bottom',
        	'uuid' => '11111111-2222-3333-4444-555555555555',
        ];
        """;

    private static void CreateDatabase(string path)
    {
        using var connection = new SqliteConnection($"Data Source={path};Pooling=False");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = $$"""
            CREATE TABLE users (id INTEGER PRIMARY KEY AUTOINCREMENT, username TEXT UNIQUE, password TEXT, email TEXT, plex_token TEXT,
                "group" TEXT, group_id INTEGER, locked INTEGER, image TEXT, register_date DATETIME, auth_service TEXT DEFAULT 'internal');
            CREATE TABLE groups (id INTEGER PRIMARY KEY, "group" TEXT UNIQUE, group_id INTEGER, image TEXT, "default" INTEGER);
            CREATE TABLE categories (id INTEGER PRIMARY KEY, "order" INTEGER, category TEXT UNIQUE, category_id INTEGER, image TEXT, "default" INTEGER);
            CREATE TABLE tabs (id INTEGER PRIMARY KEY, "order" INTEGER, category_id INTEGER, name TEXT, url TEXT, url_local TEXT, "default" INTEGER,
                enabled INTEGER, group_id INTEGER, group_id_max INTEGER DEFAULT 0, add_to_admin INTEGER DEFAULT 0, image TEXT, type INTEGER,
                splash INTEGER, ping INTEGER, ping_url TEXT, timeout INTEGER, timeout_ms INTEGER, preload INTEGER);
            CREATE TABLE tokens (id INTEGER PRIMARY KEY, token TEXT UNIQUE, user_id INTEGER, browser TEXT, ip TEXT, created DATETIME, expires DATETIME);
            CREATE TABLE "BOOKMARK-categories" (id INTEGER PRIMARY KEY, "order" INTEGER, category TEXT UNIQUE, category_id INTEGER, "default" INTEGER);
            CREATE TABLE "BOOKMARK-tabs" (id INTEGER PRIMARY KEY, "order" INTEGER, category_id INTEGER, name TEXT, url TEXT, enabled INTEGER,
                group_id INTEGER, image TEXT, background_color TEXT, text_color TEXT);

            INSERT INTO groups VALUES (1, 'Admin', 0, 'plugins/images/groups/admin.png', 0), (2, 'Co-Admin', 1, NULL, 0),
                (3, 'Super User', 2, NULL, 0), (4, 'Power User', 3, NULL, 0), (5, 'User', 4, NULL, 1), (6, 'Guest', 999, NULL, 0),
                (7, 'Family', 5, NULL, 0);
            INSERT INTO users VALUES
                (1, 'admin', '{{BcryptHash}}', 'admin@example.test', NULL, 'Admin', 0, 0, 'https://www.gravatar.com/avatar/0', '2024-01-02 03:04:05', 'internal'),
                (2, 'alice', '{{BcryptHash}}', 'alice@example.test', 'fake-user-plex-token', 'User', 4, 1,
                    'plugins/images/userAvatars/abc123.png?v=1a2b3c4d', '2024-02-03T04:05:06Z', 'google::FAKETOTPSECRET'),
                (3, 'carol', NULL, 'xxxxxxxxxx@placeholder.eml', NULL, 'Gone', 42, '0', NULL, NULL, 'oidc::entra');
            INSERT INTO categories VALUES (1, 1, 'Unsorted', 0, NULL, 0), (2, 2, 'Media &amp; Fun', 3, 'fontawesome::film', 1);
            INSERT INTO tabs (id, "order", category_id, name, url, "default", enabled, group_id, image, type) VALUES
                (1, 1, 0, 'Homepage', 'api/v2/page/homepage', 0, 1, 4, 'plugins/images/tabs/Homepage.png', 0),
                (2, 2, 3, 'Plex', 'https://plex.example.test', 1, 1, 4, 'plugins/images/tabs/plex.png', 1),
                (3, 3, 99, 'My App', 'https://app.example.test', 0, 1, 2, 'data/userTabs/myapp.png', 2),
                (4, 4, 0, 'Settings', 'api/v2/page/settings', 0, 1, 1, 'fontawesome::cog', 0),
                (5, 5, 0, 'Legacy', 'api/v2/page/something-old', 0, 1, 1, NULL, 0);
            INSERT INTO tokens VALUES (1, '{{ImportedToken}}', 2, 'Test Browser', '192.0.2.10', '2026-01-01 00:00:00', '2999-01-01 00:00:00'),
                (2, 'header.fake-expired.signature', 2, 'Old Browser', '192.0.2.11', '2000-01-01 00:00:00', '2000-01-08 00:00:00'),
                (3, 'header.fake-orphan.signature', 77, 'Ghost', '192.0.2.12', '2026-01-01 00:00:00', '2999-01-01 00:00:00');
            INSERT INTO "BOOKMARK-categories" VALUES (1, 1, 'Links', 1, 1);
            INSERT INTO "BOOKMARK-tabs" VALUES (1, 1, 1, 'Docs', 'https://docs.example.test', 1, 4, NULL, '#ffffff', '#000000');
            """;
        command.ExecuteNonQuery();
    }

    /// <summary>Changes the Organizr database, for example to simulate edits between two imports.</summary>
    public void Execute(string sql)
    {
        using var connection = new SqliteConnection($"Data Source={DatabasePath};Pooling=False");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    /// <summary>Changes config.php with a plain text replacement.</summary>
    public void EditConfig(string find, string replaceWith)
    {
        var text = File.ReadAllText(ConfigPath);
        Assert.Contains(find, text, StringComparison.Ordinal);
        File.WriteAllText(ConfigPath, text.Replace(find, replaceWith, StringComparison.Ordinal));
    }

    public void Dispose() => _folder.Dispose();
}
