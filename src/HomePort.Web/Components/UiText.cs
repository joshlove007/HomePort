using System.Text.Json;
using Microsoft.Net.Http.Headers;

namespace HomePort.Web.Components;

/// <summary>
/// The translated chrome uses small embedded dictionaries: the web project runs in invariant globalization mode,
/// without ICU. The rest of the document stays English until its own strings are translated.
/// </summary>
internal sealed class UiText
{
    private static readonly Lazy<IReadOnlyDictionary<string, string>> English = new(() => Read("en"));
    private static readonly Lazy<IReadOnlyDictionary<string, string>> French = new(() => Read("fr"));

    private UiText(string language) => Language = language;

    public string Language { get; }
    public string? LanguageAttribute => Language == "en" ? null : Language;

    /// <summary>For a name somebody chose (a tab, a person) inside translated text: its language isn't known.</summary>
    public string? NameLanguageAttribute => Language == "en" ? null : "und";

    public string this[string key] => (Language == "fr" && French.Value.TryGetValue(key, out var translated) ? translated : null)
        ?? English.Value[key];

    public static UiText ForLanguage(string? language) => new(language == "fr" ? "fr" : "en");

    public static UiText For(HttpRequest request)
    {
        if (StringWithQualityHeaderValue.TryParseList(request.Headers.AcceptLanguage.OfType<string>().ToArray(), out var choices))
        {
            foreach (var choice in choices.OrderByDescending(choice => choice.Quality ?? 1))
            {
                if (choice.Quality <= 0)
                {
                    continue;
                }
                var language = choice.Value.ToString();
                if (language.Equals("en", StringComparison.OrdinalIgnoreCase) || language.StartsWith("en-", StringComparison.OrdinalIgnoreCase))
                {
                    return ForLanguage("en");
                }
                if (language.Equals("fr", StringComparison.OrdinalIgnoreCase) || language.StartsWith("fr-", StringComparison.OrdinalIgnoreCase))
                {
                    return ForLanguage("fr");
                }
                if (language == "*")
                {
                    break;
                }
            }
        }
        return ForLanguage("en");
    }

    private static Dictionary<string, string> Read(string language)
    {
        using var stream = typeof(UiText).Assembly.GetManifestResourceStream($"UiText-{language}.json")
            ?? throw new InvalidOperationException($"Missing UI text: {language}");
        return JsonSerializer.Deserialize<Dictionary<string, string>>(stream)
            ?? throw new InvalidOperationException($"Empty UI text: {language}");
    }
}
