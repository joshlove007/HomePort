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
