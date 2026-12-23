namespace HomePort.Data;

/// <summary>
/// Who manages a tab or gated app (<see cref="Tab.Owner"/>, <see cref="GatedApp.Owner"/>). People editing in HomePort
/// make <see cref="HomePort"/> items; a service integration such as Rigging (the suite's wiring service) makes and
/// keeps its own, naming them in <c>OwnerRef</c>. An API token limited to one owner (<see cref="ApiToken.OwnerScope"/>)
/// may only change that owner's items. Stored as its lower-case name.
/// </summary>
public enum ItemOwner
{
    HomePort,
    Rigging,
    External,
    Ship,
}

/// <summary>The stored and API names of <see cref="ItemOwner"/>: <c>homeport</c>, <c>rigging</c>, <c>ship</c>, <c>external</c>.</summary>
public static class ItemOwners
{
    public static string Name(ItemOwner owner) => owner switch
    {
        ItemOwner.Rigging => "rigging",
        ItemOwner.External => "external",
        ItemOwner.Ship => "ship",
        _ => "homeport",
    };

    public static ItemOwner? Parse(string? name) => name?.Trim() switch
    {
        "homeport" => ItemOwner.HomePort,
        "rigging" => ItemOwner.Rigging,
        "external" => ItemOwner.External,
        "ship" => ItemOwner.Ship,
        _ => null,
    };
}
