using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using HomePort.Data;
using Microsoft.EntityFrameworkCore;

namespace HomePort.Import;

// Which tabs, categories, bookmarks and groups the import made, so it never changes any other. (Users have their own
// record, ImportProvenanceProvider.)
public sealed partial class OrganizrImport
{
    /// <summary>
    /// The settings section with the import's record: per Organizr install (<c>uuid</c>) and kind, Organizr's id to
    /// HomePort's row id.
    /// </summary>
    public const string MadeSection = "import.organizr";

    private const string MadeCategories = "categories";
    private const string MadeTabs = "tabs";
    private const string MadeBookmarkCategories = "bookmarkCategories";
    private const string MadeBookmarks = "bookmarks";
    private const string MadeGroups = "groups";

    /// <summary>The group the import made the default, under id 0.</summary>
    private const string MadeDefaultGroup = "defaultGroup";

    private sealed class Made(Dictionary<string, Dictionary<int, int>> kinds, bool beforeRecord)
    {
        public Dictionary<string, Dictionary<int, int>> Kinds => kinds;

        public bool BeforeRecord => beforeRecord;

        public Dictionary<int, int> Of(string kind)
        {
            if (!kinds.TryGetValue(kind, out var ids))
            {
                kinds[kind] = ids = [];
            }

            return ids;
        }

        /// <summary>
        /// The HomePort row each of Organizr's rows became in an earlier import. One from before HomePort kept this record
        /// is recognised by its id and <paramref name="same"/>.
        /// </summary>
        public Dictionary<int, T> Match<T>(string kind, IEnumerable<IReadOnlyDictionary<string, object?>> source, string idColumn, IReadOnlyDictionary<int, T> rows,
            Func<int, T?> atSameId, Func<IReadOnlyDictionary<string, object?>, T, bool> same)
            where T : class
        {
            var ids = Of(kind);
            var found = new Dictionary<int, T>();
            foreach (var row in source)
            {
                if (Int(row, idColumn) is not { } id || found.ContainsKey(id))
                {
                    continue;
                }

                if (ids.TryGetValue(id, out var rowId))
                {
                    if (rows.TryGetValue(rowId, out var made))
                    {
                        found[id] = made;
                    }
                }
                else if (beforeRecord && atSameId(id) is { } there && same(row, there))
                {
                    found[id] = there;
                }
            }

            return found;
        }
    }

    private async Task<Made> ReadMadeAsync(Run run, CancellationToken cancellationToken)
    {
        var saved = await db.Settings.AsNoTracking().Where(s => s.Name == MadeSection).Select(s => s.Json).FirstOrDefaultAsync(cancellationToken);
        if (saved is not null && ParseObject(saved)[run.SourceUuid] is JsonObject install)
        {
            return new Made(install.Deserialize<Dictionary<string, Dictionary<int, int>>>() ?? [], beforeRecord: false);
        }

        var compat = await db.Settings.AsNoTracking().Where(s => s.Name == "compat").Select(s => s.Json).FirstOrDefaultAsync(cancellationToken);
        var importedBefore = (compat is not null && ParseObject(compat)["uuid"] is JsonValue uuid && uuid.ToString() == run.SourceUuid) ||
                             await db.ExternalLogins.AnyAsync(l => l.Provider == ImportProvenanceProvider && l.Issuer == run.SourceUuid, cancellationToken);
        return new Made([], importedBefore);
    }

    private async Task SaveMadeAsync(Run run, CancellationToken cancellationToken)
    {
        var row = await db.Settings.FindAsync([MadeSection], cancellationToken);
        var all = row is null ? [] : ParseObject(row.Json);
        all[run.SourceUuid] = JsonSerializer.SerializeToNode(run.Made.Kinds);
        if (row is null)
        {
            db.Settings.Add(new SettingsSection { Name = MadeSection, Json = all.ToJsonString(), Updated = run.Now });
        }
        else
        {
            row.Json = all.ToJsonString();
            row.Updated = run.Now;
        }

        await db.SaveChangesAsync(cancellationToken);
    }

    /// <summary>The first id above every one of <paramref name="taken"/> and every one <paramref name="table"/> ever used.</summary>
    private async Task<int> FirstUnusedIdAsync(string table, IEnumerable<int> taken, CancellationToken cancellationToken)
    {
        var used = await db.Database.SqlQuery<long>($"SELECT seq AS Value FROM sqlite_sequence WHERE name = {table}").ToListAsync(cancellationToken);
        var highest = used.Concat(taken.Select(id => (long)id)).DefaultIfEmpty(0).Max();
        return highest < int.MaxValue - 1_000_000
            ? (int)highest + 1
            : throw new ImportException($"An id in {table} is too high to import next to HomePort's own ({highest.ToString(CultureInfo.InvariantCulture)}). Fix it in Organizr first.");
    }

    private static string? NameIn(IReadOnlyDictionary<string, object?> row, string column) => Decode(Text(row, column));

    /// <summary>One line for all of a kind that couldn't keep their id, or were left alone.</summary>
    private static void WarnList(Run run, string before, List<string> items, string after)
    {
        if (items.Count > 0)
        {
            const int Shown = 10;
            var more = items.Count > Shown ? $" and {(items.Count - Shown).ToString(CultureInfo.InvariantCulture)} more" : string.Empty;
            run.Report.Warn($"{before}{string.Join(", ", items.Take(Shown))}{more}{after}");
        }
    }
}
