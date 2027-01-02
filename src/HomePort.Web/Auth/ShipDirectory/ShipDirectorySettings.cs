using System.Text.Json;
using System.Text.Json.Serialization;
using HomePort.Data;

namespace HomePort.Web.Auth.ShipDirectory;

/// <summary>
/// Which SHIP group stands for which HomePort level (<c>/admin/oidc/ship/people</c>), and whether HomePort follows SHIP.
/// Read them with <see cref="ShipMode.StoredAsync"/>.
/// </summary>
internal sealed class ShipDirectorySettings : CheckedSettings
{
    public const string Section = "shipDirectory";

    /// <summary>Whether HomePort follows SHIP's people and groups. Off unless an Admin turned it on.</summary>
    public bool On { get; set; }

    /// <summary>The SHIP the links were made with. Group ids mean nothing on another one.</summary>
    public string? Issuer { get; set; }

    public List<ShipLevelLink> Links { get; set; } = [];

    /// <summary>What's stored doesn't say whether it's on: saved before HomePort could follow SHIP, or damaged since.</summary>
    [JsonIgnore]
    public bool OnUnknown => _onUnknown;

    private bool _onUnknown;

    protected override bool IsWhole(JsonElement stored)
    {
        _onUnknown = !Has(stored, nameof(On));
        // Nobody could sign in with a SHIP that has no address.
        return !On || !string.IsNullOrWhiteSpace(Issuer);
    }
}

/// <summary>One HomePort level and the SHIP group whose members get it, by the group's objectGUID and never by its name.</summary>
internal sealed class ShipLevelLink
{
    /// <summary>The HomePort group (its level).</summary>
    public int GroupId { get; set; }

    public Guid ShipGroupId { get; set; }

    /// <summary>The group's name when it was linked, only to say which one it was once SHIP stops listing it.</summary>
    public string? Name { get; set; }

    /// <summary>
    /// Every group inside it when the link was saved. SHIP leaves a group it no longer lists out of its parent too, so
    /// this is how HomePort notices one is gone.
    /// </summary>
    public List<ShipNestedGroup> Nested { get; set; } = [];
}

/// <summary>How far the copy of SHIP's feed is. Saved together with the copy, so a restored backup never has one without the other.</summary>
internal sealed class ShipDirectoryState
{
    public const string Section = "shipDirectoryState";

    /// <summary>The SHIP the copy came from. A cursor means nothing on another one.</summary>
    public string? Issuer { get; set; }

    public string? Cursor { get; set; }

    /// <summary>When the cursor was saved. It's only saved with a change or once an hour, because SHIP takes a cursor for a day.</summary>
    public DateTime? CursorAt { get; set; }

    /// <summary>When everybody was last read, not only what changed.</summary>
    public DateTime? SnapshotAt { get; set; }

    /// <summary>
    /// Losses that wait for an Admin because too many came at once. Each keeps waiting until it's approved or SHIP takes it
    /// back, so approving some never lets the rest through by itself.
    /// </summary>
    public List<ShipHeldLoss> Held { get; set; } = [];

    /// <summary>The accounts an Admin was told about because somebody in SHIP has the same user name.</summary>
    public List<int> Matches { get; set; } = [];

    /// <summary>The same accounts, each with that person. Empty when an earlier version saved this.</summary>
    public List<ShipTick> MatchedPeople { get; set; } = [];

    /// <summary>The levels an Admin has already been told about, because a group is missing from SHIP's answer.</summary>
    public List<ShipFrozenLevel> Frozen { get; set; } = [];
}

/// <summary>A HomePort level and the groups SHIP no longer lists that gave it.</summary>
internal sealed class ShipFrozenLevel
{
    public int GroupId { get; set; }

    public List<Guid> Missing { get; set; } = [];
}

/// <summary>An account that would lose access (<see cref="After"/> is null) or a better level.</summary>
internal sealed record ShipHeldLoss(int UserId, int? After);

internal sealed class ShipNestedGroup
{
    public Guid Id { get; set; }

    public string? Name { get; set; }
}
