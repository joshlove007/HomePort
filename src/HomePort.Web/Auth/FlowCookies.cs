using HomePort.Web.Hosting;

namespace HomePort.Web.Auth;

/// <summary>
/// The short-lived cookies of a sign-in or link in progress. At an address on trial
/// (<see cref="Address.AddressSnapshot.IsOnTrial"/>) they have a name of their own: a browser keeps an http page from
/// replacing a cookie set over https, so one left over from an unfinished sign-in there would break the next one at the
/// old address.
/// </summary>
internal static class FlowCookies
{
    private const string TrialSuffix = "_trial";

    public static void Append(HttpContext http, string name, string value, CookieOptions options) =>
        http.Response.Cookies.Append(IsOnTrial(http) ? name + TrialSuffix : name, value, options);

    /// <summary>The value, also of a cookie from the trial once the address was confirmed; null when there is none.</summary>
    public static string? Read(HttpContext http, string name) =>
        IsOnTrial(http) ? http.Request.Cookies[name + TrialSuffix] : http.Request.Cookies[name] ?? http.Request.Cookies[name + TrialSuffix];

    /// <summary>Every value there is, also one from a trial next to another one.</summary>
    public static IEnumerable<string> ReadAll(HttpContext http, string name) =>
        new[] { http.Request.Cookies[name], http.Request.Cookies[name + TrialSuffix] }.OfType<string>().Where(value => value.Length > 0);

    /// <summary>
    /// Deletes what a trial left, once it's over, without needing to see it: the cookie's path may not be this page's.
    /// </summary>
    public static void DeleteFromTrial(HttpContext http, string name, CookieOptions options)
    {
        if (!IsOnTrial(http))
        {
            http.Response.Cookies.Delete(name + TrialSuffix, options);
        }
    }

    /// <param name="unseen">Its path isn't this page's, so the request can't show whether there's one from the trial.</param>
    public static void Delete(HttpContext http, string name, CookieOptions options, bool unseen = false)
    {
        if (!IsOnTrial(http))
        {
            http.Response.Cookies.Delete(name, options);
        }

        if (unseen || http.Request.Cookies.ContainsKey(name + TrialSuffix))
        {
            http.Response.Cookies.Delete(name + TrialSuffix, options);
        }
    }

    private static bool IsOnTrial(HttpContext http) => http.RequestServices.GetRequiredService<HomePortOptions>().Address.IsOnTrial(http);
}
