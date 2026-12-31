namespace HomePort.Web.Auth.ShipDirectory;

/// <summary>
/// Which SHIP group stands for which HomePort level (<c>/admin/oidc/ship/people</c>). So far this only feeds the preview:
/// nothing signs anyone in, or changes an account, because of it.
/// </summary>
internal sealed class ShipDirectorySettings
{
    public const string Section = "shipDirectory";

    /// <summary>The SHIP the links were made with. Group ids mean nothing on another one.</summary>
    public string? Issuer { get; set; }

    public List<ShipLevelLink> Links { get; set; } = [];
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

internal sealed class ShipNestedGroup
{
    public Guid Id { get; set; }

    public string? Name { get; set; }
}
