using System.Text;

namespace HomePort.Web.Hosting;

/// <summary>
/// <c>--check-text</c>: whether this image can handle text and time zones the way HomePort counts on. Without ICU, .NET
/// leaves accents as they are and says nothing, and without zone data it only knows UTC, so CI runs this in the built image.
/// </summary>
internal static class TextCheck
{
    internal static int Run(TextWriter output)
    {
        var problems = Problems().ToList();
        output.WriteLine(problems.Count == 0 ? "Text and time zones work." : string.Join(Environment.NewLine, problems));
        return problems.Count == 0 ? 0 : 1;
    }

    private static IEnumerable<string> Problems()
    {
        if ("e\u0301".Normalize(NormalizationForm.FormC) != "\u00e9" || "\u00e9".Normalize(NormalizationForm.FormD) != "e\u0301")
        {
            yield return "Accents aren't joined to their letters: ICU is missing or turned off.";
        }

        // One of today's names, and an older one browsers still send.
        foreach (var zone in (string[])["Europe/London", "Asia/Calcutta"])
        {
            if (!TimeZoneInfo.TryFindSystemTimeZoneById(zone, out _))
            {
                yield return $"The time zone {zone} is missing.";
            }
        }

        // Some calendar feeds use these.
        if (!TimeZoneInfo.TryConvertWindowsIdToIanaId("GMT Standard Time", out _))
        {
            yield return "Windows time zone names aren't known: ICU is missing or turned off.";
        }
    }
}
