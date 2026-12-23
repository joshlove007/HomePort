using System.Net.Mail;
using HomePort.Data;

namespace HomePort.Web.Mail;

/// <summary>Which addresses HomePort sends to or from.</summary>
internal static class MailAddresses
{
    /// <summary>Organizr gives accounts without an email a made-up one on this domain; nothing can be delivered there.</summary>
    public const string PlaceholderDomain = "@placeholder.eml";

    /// <summary>
    /// A plain ASCII address (<c>name@example.com</c>, nothing around it) that isn't a placeholder or the reserved guest
    /// address. ASCII only: international addresses need SMTPUTF8, which HomePort doesn't speak.
    /// </summary>
    public static bool IsUsable([System.Diagnostics.CodeAnalysis.NotNullWhen(true)] string? address)
    {
        if (string.IsNullOrWhiteSpace(address) || address.Length > 254 || !address.All(c => c is > ' ' and < (char)127))
        {
            return false;
        }

        return MailAddress.TryCreate(address, out var parsed) && parsed.Address == address && parsed.DisplayName.Length == 0 &&
               parsed.Host.Contains('.', StringComparison.Ordinal) &&
               !address.EndsWith(PlaceholderDomain, StringComparison.OrdinalIgnoreCase) && !User.IsReservedEmail(address);
    }

    /// <summary>Where an account's email goes: its primary address, then its other ones; the usable ones, each once.</summary>
    public static List<string> Of(User user) =>
        [.. user.OtherEmailList().Prepend(user.Email ?? string.Empty).Where(address => IsUsable(address)).Distinct(StringComparer.OrdinalIgnoreCase)];

    /// <summary>For audit entries: <c>j***@example.com</c>.</summary>
    public static string Mask(string address)
    {
        var at = address.LastIndexOf('@');
        return at <= 0 ? "***" : $"{address[0]}***{address[at..]}";
    }
}
