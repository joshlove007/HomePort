using System.Globalization;

namespace HomePort.Web.Components;

/// <summary>
/// A number from a page's address (<c>?person=12</c>). Take such a parameter as text and read it here: anybody can change
/// an address, and Blazor answers 500 when an <c>int?</c> parameter gets anything that isn't a number.
/// </summary>
internal static class QueryNumber
{
    /// <summary>The number, digits only, or null for anything else.</summary>
    public static int? Read(string? text) =>
        int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var number) ? number : null;
}
