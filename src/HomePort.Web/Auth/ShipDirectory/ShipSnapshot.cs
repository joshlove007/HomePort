using System.Globalization;
using System.Text;
using System.Text.Json;
using HomePort.Web.Auth.Oidc;

namespace HomePort.Web.Auth.ShipDirectory;

internal sealed record ShipPerson(Guid Id, string Username, string? DisplayName, string? Email, bool Enabled, bool Locked)
{
    public DateTime? ChangedAt { get; init; }

    /// <summary>SHIP said they were deleted, or aren't shared with HomePort any more. They count as disabled, and their user name is free.</summary>
    public bool Removed { get; init; }

    /// <summary>They're <see cref="Removed"/> only because SHIP doesn't share them with HomePort any more. That can be a slip in what SHIP shares.</summary>
    public bool OutOfScope { get; init; }
}

/// <summary>A SHIP group. Helper groups that only connect others are <paramref name="Hidden"/> and have no name.</summary>
internal sealed record ShipGroup(Guid Id, string? Name, bool Hidden, IReadOnlyList<Guid> Members, IReadOnlyList<Guid> MemberGroups);

/// <summary>
/// A group that's no longer listed. <paramref name="TakenOut"/>: SHIP said it's gone and the groups it was in no longer name
/// it, so whoever had a level through it loses that. Otherwise nobody can say, and the level is frozen for them.
/// </summary>
internal sealed record ShipMissingGroup(ShipGroup Group, bool TakenOut);

/// <summary>Everyone and every group SHIP shares with HomePort, from one complete answer.</summary>
internal sealed record ShipSnapshot(IReadOnlyDictionary<Guid, ShipPerson> People, IReadOnlyDictionary<Guid, ShipGroup> Groups)
{
    /// <summary>
    /// Whether SHIP sent totals. One that doesn't is from before it refused to answer when a group in its settings can't be
    /// found: it leaves that group's people out without a word, so HomePort can't follow it.
    /// </summary>
    public bool HasTotals { get; init; }

    /// <summary>
    /// Groups HomePort knew that aren't in SHIP's answer, as they last were. Only HomePort's copy has any: one answer by
    /// itself can't say what's missing from it.
    /// </summary>
    public IReadOnlyDictionary<Guid, ShipMissingGroup> Missing { get; init; } = new Dictionary<Guid, ShipMissingGroup>();

    /// <summary>Where SHIP's next changes start.</summary>
    public string? Cursor { get; init; }
}

/// <summary>One thing SHIP lists: a person, a group, or the word that one is gone (<paramref name="Removed"/>, a <see cref="HomePort.Data.ShipReasons"/>).</summary>
internal sealed record ShipItem(Guid Id, ShipPerson? Person, ShipGroup? Group, string? Removed = null)
{
    /// <summary>Whether <see cref="Removed"/> is about a group.</summary>
    public bool IsGroup { get; init; }
}

/// <summary>What changed since a cursor, the last word on each id, and the cursor for next time.</summary>
internal sealed record ShipChanges(IReadOnlyCollection<ShipItem> Items, string Cursor);

/// <summary>
/// Puts the pages of a snapshot together. Anything that doesn't fit the contract throws the whole answer away
/// (<see cref="ShipFeedException"/>): half an answer looks exactly like people having been removed.
/// </summary>
internal sealed class ShipSnapshotBuilder
{
    /// <summary>At most this many people and groups together.</summary>
    public const int MaxItems = 25_000;

    // The longest page token, cursor and name HomePort takes.
    private const int MaxToken = 200;
    private const int MaxText = HomePort.Data.ShipPersonRow.TextLimit;

    private readonly Dictionary<Guid, ShipPerson> _people = [];
    private readonly Dictionary<Guid, ShipGroup> _groups = [];
    private readonly HashSet<string> _pages = new(StringComparer.Ordinal);
    private string? _cursor;
    private (int People, int Groups)? _totals;

    /// <summary>Whether a page is in.</summary>
    public bool Started => _cursor is not null;

    /// <summary>Adds a page and returns the token of the next one, or null after the last.</summary>
    public string? Add(JsonElement page)
    {
        if (page.ValueKind != JsonValueKind.Object || !page.TryGetProperty("items", out var items) || items.ValueKind != JsonValueKind.Array)
        {
            throw Bad("a page has no list of items");
        }

        var cursor = Token(page, "cursor") ?? throw Bad("a page has no cursor");
        if (_cursor is not null && _cursor != cursor)
        {
            throw Bad("its pages come from different moments");
        }

        _cursor = cursor;
        foreach (var item in items.EnumerateArray())
        {
            AddItem(item);
        }

        // Counted when the page was made, so only the last page's can match everything that was read. Older SHIPs send none.
        _totals = Totals(page);
        var next = Token(page, "next");
        return next is null || _pages.Add(next) ? next : throw Bad("it repeats a page");
    }

    /// <summary>
    /// Whether the pages fit together. SHIP makes each page from what it knows at that moment, so a change while HomePort
    /// reads can leave a member nobody listed, or a different count. Reading again settles it.
    /// </summary>
    public bool Settled =>
        CountsMatch && _groups.Values.All(group => group.Members.All(_people.ContainsKey) && group.MemberGroups.All(_groups.ContainsKey));

    private bool CountsMatch => _totals is not { } totals || totals == (_people.Count, _groups.Count);

    /// <summary>The whole answer, once the last page is in.</summary>
    public ShipSnapshot Build()
    {
        if (_people.Count == 0)
        {
            throw new ShipFeedException(ShipFeedFailure.BadAnswer,
                "SHIP shared no people at all. HomePort never treats that as an answer. In SHIP, check which groups the HomePort app may see.");
        }

        if (!CountsMatch)
        {
            throw new ShipFeedException(ShipFeedFailure.Resync, KeepsChanging);
        }

        // Members are always people in the feed. A group inside a group may be missing: the planner freezes that level.
        if (_groups.Values.FirstOrDefault(group => group.Members.Any(member => !_people.ContainsKey(member))) is { } odd)
        {
            throw Bad("a group has a member that isn't in the answer", Label("group", odd.Name, odd.Id));
        }

        return new ShipSnapshot(_people, _groups) { HasTotals = _totals is not null, Cursor = _cursor };
    }

    internal const string KeepsChanging = "SHIP's people or groups kept changing while HomePort read them. Try again in a minute.";

    private static (int, int)? Totals(JsonElement page)
    {
        if (!page.TryGetProperty("totals", out var totals) || totals.ValueKind == JsonValueKind.Null)
        {
            return null;
        }

        return totals.ValueKind == JsonValueKind.Object && Number(totals, "people") is { } people && Number(totals, "groups") is { } groups
            ? (people, groups)
            : throw Bad("its totals can't be read");
    }

    private static int? Number(JsonElement item, string name) =>
        item.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number) ? number : null;

    private void AddItem(JsonElement json)
    {
        var item = Read(json);
        if (item.Removed is not null)
        {
            throw NotAnItem();
        }

        if (_people.ContainsKey(item.Id) || _groups.ContainsKey(item.Id))
        {
            throw Bad("it lists the same id twice", Label(json));
        }

        if (_people.Count + _groups.Count >= MaxItems)
        {
            throw Bad($"it has more than {MaxItems} people and groups");
        }

        if (item.Person is { } person)
        {
            _people.Add(item.Id, person);
        }
        else
        {
            _groups.Add(item.Id, item.Group!);
        }
    }

    /// <summary>One item of a snapshot or of the changes, checked. What's wrong with it comes with its name.</summary>
    internal static ShipItem Read(JsonElement item)
    {
        try
        {
            return Checked(item);
        }
        catch (ShipFeedException exception) when (exception.Why is not null && Label(item) is not null)
        {
            throw Bad(exception.Why, Label(item));
        }
        catch (InvalidOperationException)
        {
            // Half a character (a lone surrogate).
            throw Bad("it has text that can't be read", Label(item));
        }
    }

    private static ShipItem Checked(JsonElement item)
    {
        if (item.ValueKind != JsonValueKind.Object)
        {
            throw NotAnItem();
        }

        var id = Id(OidcHttp.StringOf(item, "id"));
        var type = OidcHttp.StringOf(item, "type");
        if (type is not ("user" or "group"))
        {
            throw NotAnItem();
        }

        if (Flag(item, "deleted", false))
        {
            // Whatever the reason, they're gone. Only the words differ.
            var reason = Text(item, "reason") == HomePort.Data.ShipReasons.OutOfScope ? HomePort.Data.ShipReasons.OutOfScope : HomePort.Data.ShipReasons.Deleted;
            return new ShipItem(id, null, null, reason) { IsGroup = type == "group" };
        }

        if (type == "user")
        {
            var username = Text(item, "username");
            if (string.IsNullOrWhiteSpace(username))
            {
                throw Bad("a person has no user name");
            }

            return new ShipItem(id, new ShipPerson(id, username.Trim(), Text(item, "displayName"), Text(item, "email"), Flag(item, "enabled", null), Flag(item, "locked", false))
            {
                ChangedAt = Time(Text(item, "changedAt")),
            }, null);
        }

        var hidden = Flag(item, "hidden", false);
        var name = Text(item, "name");
        if (!hidden && string.IsNullOrWhiteSpace(name))
        {
            throw Bad("a group has no name");
        }

        var (members, memberGroups) = (Ids(item, "members"), Ids(item, "memberGroups"));
        return members.Intersect(memberGroups).Any()
            ? throw Bad("a group has the same member as a person and as a group")
            : new ShipItem(id, null, new ShipGroup(id, name, hidden, members, memberGroups));
    }

    private static ShipFeedException NotAnItem() => Bad("it has an item that isn't a person or a group");

    // Only shown, so one that can't be read is left out.
    private static DateTime? Time(string? text) =>
        DateTimeOffset.TryParse(text, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal, out var at) ? at.UtcDateTime : null;

    private static List<Guid> Ids(JsonElement item, string name)
    {
        if (!item.TryGetProperty(name, out var list) || list.ValueKind != JsonValueKind.Array)
        {
            throw Bad($"a group has no {name}");
        }

        return [.. list.EnumerateArray().Select(value => Id(value.ValueKind == JsonValueKind.String ? value.GetString() : null)).Distinct()];
    }

    private static Guid Id(string? text) =>
        Guid.TryParseExact(text, "D", out var id) && id != Guid.Empty ? id : throw Bad("an id isn't an objectGUID");

    // Missing or null is null; anything that isn't text, or is too long, isn't the contract.
    private static string? Text(JsonElement item, string name)
    {
        if (!item.TryGetProperty(name, out var value) || value.ValueKind == JsonValueKind.Null)
        {
            return null;
        }

        return value.ValueKind == JsonValueKind.String && value.GetString() is { Length: <= MaxText } text ? text : throw Bad($"a {name} can't be read");
    }

    internal static string? Token(JsonElement page, string name) =>
        Text(page, name) switch
        {
            null => null,
            { Length: > 0 and <= MaxToken } token => token,
            _ => throw Bad($"a {name} can't be read"),
        };

    private static bool Flag(JsonElement item, string name, bool? missing)
    {
        if (!item.TryGetProperty(name, out var value))
        {
            return missing ?? throw Bad($"a person has no \"{name}\"");
        }

        return value.ValueKind is JsonValueKind.True or JsonValueKind.False ? value.GetBoolean() : throw Bad($"a \"{name}\" can't be read");
    }

    internal static ShipFeedException Bad(string why) =>
        new(ShipFeedFailure.BadAnswer, $"SHIP's answer can't be used: {why}. HomePort threw it away. Update SHIP and HomePort, then try again.") { Why = why };

    private static ShipFeedException Bad(string why, string? label) => label is null ? Bad(why)
        : new(ShipFeedFailure.BadAnswer, $"SHIP's answer can't be used: {why}. It's about {label}. HomePort threw the answer away, so nobody's access changes. Look at it in SHIP. If nothing is wrong there, update SHIP and HomePort.");

    // Which one an item is, for a message: 'the group "Family" (id)'. Null when it says nothing usable.
    private static string? Label(JsonElement item)
    {
        if (item.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        var type = Shown(item, "type");
        return Label(type, Shown(item, type == "group" ? "name" : "username"), Guid.TryParseExact(Shown(item, "id"), "D", out var id) ? id : null);
    }

    /// <summary>A person or group in words: its name without anything that could change how the text looks, and its id.</summary>
    internal static string? Label(string? type, string? name, Guid? id)
    {
        var clean = name is null ? string.Empty
            : string.Concat(name.EnumerateRunes().Where(r => r != Rune.ReplacementChar && Rune.GetUnicodeCategory(r) is not (UnicodeCategory.Control or UnicodeCategory.Format or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator)).Take(MaxLabel)).Trim();
        var kind = type switch { "group" => "the group", "user" => "the person", _ => "the item" };
        return (clean.Length, id) switch
        {
            (0, null) => null,
            (0, _) => $"{kind} with id {id}",
            (_, null) => $"{kind} \"{clean}\"",
            _ => $"{kind} \"{clean}\" ({id})",
        };
    }

    /// <summary>The first item of a page that was cut off, or null when what's there doesn't say.</summary>
    internal static string? LabelOfFirst(ReadOnlySpan<byte> start)
    {
        string? type = null, name = null, username = null;
        Guid? id = null;
        var reader = new Utf8JsonReader(start, isFinalBlock: false, state: default);
        try
        {
            // {"items":[{ is depth 2 inside, so an item's own fields are at depth 3.
            while (reader.Read())
            {
                if (reader.TokenType == JsonTokenType.EndObject && reader.CurrentDepth == 2)
                {
                    break;
                }

                if (reader.TokenType != JsonTokenType.PropertyName || reader.CurrentDepth != 3)
                {
                    continue;
                }

                var field = reader.GetString();
                if (!reader.Read())
                {
                    break;
                }

                if (reader.TokenType == JsonTokenType.String && field is "type" or "name" or "username" or "id")
                {
                    var text = reader.TokenType == JsonTokenType.String ? reader.GetString() : null;
                    (type, name, username) = (field == "type" ? text : type, field == "name" ? text : name, field == "username" ? text : username);
                    id = field == "id" && Guid.TryParseExact(text, "D", out var known) ? known : id;
                }
            }
        }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException)
        {
            // Whatever was read before that is still worth showing.
        }

        return Label(type, name ?? username, id);
    }

    private const int MaxLabel = 100;

    private static string? Shown(JsonElement item, string name)
    {
        try
        {
            return item.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
        }
        catch (InvalidOperationException)
        {
            return null;
        }
    }
}
